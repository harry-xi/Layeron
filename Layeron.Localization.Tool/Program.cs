using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Layeron.Localization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Layeron.Localization.Tool;

internal enum Severity
{
    Warning,
    Error,
}

internal sealed record Diagnostic(Severity Severity, string Code, string Message, string? File = null, int Line = 0, int Column = 0);

internal sealed record SourceSite(string File, int Line, int Column, int ValueCount);

internal sealed class StringEntry(string key, string english, SourceSite site)
{
    public string Key { get; } = key;

    public string English { get; } = english;

    public List<SourceSite> Sites { get; } = [site];

    public HashSet<int> PlaceholderIndices { get; set; } = [];
}

internal static class Program
{
    private static int Main(string[] args)
    {
        var options = Options.Parse(args);
        if (options.ShowHelp)
        {
            PrintHelp();
            return 0;
        }

        var root = Path.GetFullPath(options.Root);
        var diagnostics = new List<Diagnostic>();
        var entries = new Dictionary<string, StringEntry>(StringComparer.Ordinal);
        var scannedFiles = 0;

        foreach (var sourceDir in options.SourceDirectories)
        {
            var fullDir = Path.IsPathRooted(sourceDir) ? sourceDir : Path.Combine(root, sourceDir);
            if (!Directory.Exists(fullDir))
            {
                diagnostics.Add(new Diagnostic(Severity.Error, "LYN000", $"Source directory '{fullDir}' does not exist."));
                continue;
            }

            foreach (var file in EnumerateSourceFiles(fullDir))
            {
                scannedFiles++;
                ParseSourceFile(file, root, entries, diagnostics);
            }
        }

        foreach (var entry in entries.Values)
        {
            if (!TryParseFormat(entry.English, out var indices, out var error))
            {
                var site = entry.Sites[0];
                diagnostics.Add(new Diagnostic(
                    Severity.Error,
                    "LYN004",
                    $"Key '{entry.Key}' has an invalid English format string: {error}",
                    site.File,
                    site.Line,
                    site.Column));
            }
            else
            {
                entry.PlaceholderIndices = indices;
            }
        }

        if (options.TemplatePath is not null)
        {
            WriteTemplate(options, root, entries, diagnostics);
        }

        foreach (var checkPath in options.CheckPaths)
        {
            CheckTranslation(checkPath, root, entries, diagnostics);
        }

        foreach (var diagnostic in diagnostics.OrderBy(d => d.File, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Line))
        {
            var location = diagnostic.File is null
                ? string.Empty
                : diagnostic.Line > 0
                    ? $"{MakeRelative(root, diagnostic.File)}({diagnostic.Line},{diagnostic.Column}): "
                    : $"{MakeRelative(root, diagnostic.File)}: ";
            Console.Error.WriteLine($"{location}{diagnostic.Severity.ToString().ToLowerInvariant()} {diagnostic.Code}: {diagnostic.Message}");
        }

        var occurrences = entries.Values.Sum(entry => entry.Sites.Count);
        var reused = occurrences - entries.Count;
        Console.WriteLine(
            $"Scanned {scannedFiles} files; extracted {entries.Count} unique keys from {occurrences} definitions " +
            $"({reused} reused); {diagnostics.Count(d => d.Severity == Severity.Error)} errors, " +
            $"{diagnostics.Count(d => d.Severity == Severity.Warning)} warnings.");

        // Missing translations are warnings only and never fail validation; fallback is intentional.
        return diagnostics.Any(d => d.Severity == Severity.Error) ? 1 : 0;
    }

    private static void ParseSourceFile(
        string file,
        string root,
        Dictionary<string, StringEntry> entries,
        List<Diagnostic> diagnostics)
    {
        string text;
        try
        {
            text = File.ReadAllText(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(new Diagnostic(Severity.Error, "LYN000", $"Could not read source file: {ex.Message}", file));
            return;
        }

        var tree = CSharpSyntaxTree.ParseText(
            text,
            new CSharpParseOptions(LanguageVersion.Preview),
            path: file);
        var rootNode = tree.GetRoot();
        var relative = MakeRelative(root, file);

        foreach (var invocation in rootNode.DescendantNodes().OfType<InvocationExpressionSyntax>())
            ExtractInvocation(invocation, relative, file, entries, diagnostics);

        foreach (var attribute in rootNode.DescendantNodes().OfType<AttributeSyntax>())
            ExtractAttribute(attribute, relative, file, entries, diagnostics);
    }

    private static void ExtractInvocation(
        InvocationExpressionSyntax invocation,
        string relative,
        string file,
        Dictionary<string, StringEntry> entries,
        List<Diagnostic> diagnostics)
    {
        if (invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
            return;

        var methodName = memberAccess.Name.Identifier.ValueText;
        if (methodName != "T")
            return;

        var receiver = memberAccess.Expression.ToString();
        var supported = receiver is "I18n" or "I18n.Current" ||
                        receiver.EndsWith("localizer", StringComparison.OrdinalIgnoreCase) ||
                        receiver.EndsWith("Localizer", StringComparison.OrdinalIgnoreCase);
        if (!supported)
            return;

        var args = invocation.ArgumentList.Arguments;
        var lineSpan = invocation.GetLocation().GetLineSpan();
        var line = lineSpan.StartLinePosition.Line + 1;
        var column = lineSpan.StartLinePosition.Character + 1;
        if (args.Count < 2)
        {
            diagnostics.Add(new Diagnostic(
                Severity.Error,
                "LYN001",
                $"{receiver}.T must be called with (key, englishTemplate, values...).",
                relative,
                line,
                column));
            return;
        }

        if (!TryGetConstantString(args[0].Expression, out var key) ||
            !TryGetConstantString(args[1].Expression, out var english))
        {
            diagnostics.Add(new Diagnostic(
                Severity.Error,
                "LYN001",
                $"Localization key and English template must be compile-time string constants.",
                relative,
                line,
                column));
            return;
        }

        var valueCount = args.Count - 2;
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(english))
        {
            diagnostics.Add(new Diagnostic(
                Severity.Error,
                "LYN001",
                "Localization key and English template cannot be empty.",
                relative,
                line,
                column));
            return;
        }

        var site = new SourceSite(file, line, column, valueCount);
        AddEntry(key, english, site, relative, entries, diagnostics);

        if (TryParseFormat(english, out var indices, out var formatError))
        {
            var missing = indices.Where(index => index >= valueCount).OrderBy(index => index).ToArray();
            if (missing.Length > 0)
            {
                diagnostics.Add(new Diagnostic(
                    Severity.Error,
                    "LYN003",
                    $"English template for '{key}' uses placeholder(s) {string.Join(", ", missing.Select(i => "{" + i + "}"))} " +
                    $"but the call provides {valueCount} value(s).",
                    relative,
                    line,
                    column));
            }
        }
        else
        {
            diagnostics.Add(new Diagnostic(
                Severity.Error,
                "LYN004",
                $"English template for '{key}' is not a valid composite format string: {formatError}",
                relative,
                line,
                column));
        }
    }

    private static void ExtractAttribute(
        AttributeSyntax attribute,
        string relative,
        string file,
        Dictionary<string, StringEntry> entries,
        List<Diagnostic> diagnostics)
    {
        var name = attribute.Name.ToString();
        var simpleName = name[(name.LastIndexOf('.') + 1)..];
        if (simpleName.EndsWith("Attribute", StringComparison.Ordinal))
            simpleName = simpleName[..^"Attribute".Length];
        if (simpleName is not ("SettingsPage" or "Setting" or "SettingOption"))
            return;

        var lineSpan = attribute.GetLocation().GetLineSpan();
        var line = lineSpan.StartLinePosition.Line + 1;
        var column = lineSpan.StartLinePosition.Character + 1;
        var arguments = attribute.ArgumentList?.Arguments ?? default;

        if (simpleName == "SettingOption")
        {
            // params string[]: either [ "key", "English" ] or [ new[] { "key", "English" } ]; a single
            // literal string is allowed for plugin-authored enums and is not localized.
            if (arguments.Count >= 2 &&
                TryGetConstantString(arguments[0].Expression, out var optionKey) &&
                TryGetConstantString(arguments[1].Expression, out var optionEnglish))
            {
                AddEntry(optionKey, optionEnglish, new SourceSite(file, line, column, 0), relative, entries, diagnostics);
            }
            else if (arguments.Count == 1 &&
                     TryGetAttributeValue(arguments[0].Expression, out var optionValue) &&
                     LocalizedText.TryParse(optionValue, out var arrayKey, out var arrayEnglish))
            {
                AddEntry(arrayKey, arrayEnglish, new SourceSite(file, line, column, 0), relative, entries, diagnostics);
            }

            return;
        }

        foreach (var argument in arguments)
        {
            if (argument.NameEquals is null)
                continue;

            var propertyName = argument.NameEquals.Name.Identifier.ValueText;
            if (propertyName is not ("Title" or "Description" or "Category" or "Group" or "Unit" or "Placeholder"))
                continue;

            if (!TryGetAttributeValue(argument.Expression, out var value))
                continue;

            // Plain literals are allowed for plugin metadata; a { key, english } array is localized.
            if (LocalizedText.TryParse(value, out var key, out var english))
                AddEntry(key, english, new SourceSite(file, line, column, 0), relative, entries, diagnostics);
        }
    }

    private static bool TryGetAttributeValue(ExpressionSyntax expression, out object? value)
    {
        switch (expression)
        {
            case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression):
                value = literal.Token.ValueText;
                return true;
            case ParenthesizedExpressionSyntax parenthesized:
                return TryGetAttributeValue(parenthesized.Expression, out value);
            case CollectionExpressionSyntax collection:
                return TryGetStringArray(collection.Elements, out value);
            case ArrayCreationExpressionSyntax array when array.Initializer is not null:
                return TryGetStringArray(array.Initializer.Expressions, out value);
            case ImplicitArrayCreationExpressionSyntax implicitArray:
                return TryGetStringArray(implicitArray.Initializer.Expressions, out value);
            default:
                value = null;
                return false;
        }
    }

    private static bool TryGetStringArray(SeparatedSyntaxList<ExpressionSyntax> elements, out object? value)
    {
        var strings = new string[elements.Count];
        for (var i = 0; i < elements.Count; i++)
        {
            if (!TryGetConstantString(elements[i], out strings[i]))
            {
                value = null;
                return false;
            }
        }

        value = strings;
        return true;
    }

    private static bool TryGetStringArray(SeparatedSyntaxList<CollectionElementSyntax> elements, out object? value)
    {
        var strings = new string[elements.Count];
        for (var i = 0; i < elements.Count; i++)
        {
            if (elements[i] is not ExpressionElementSyntax element ||
                !TryGetConstantString(element.Expression, out strings[i]))
            {
                value = null;
                return false;
            }
        }

        value = strings;
        return true;
    }

    private static void AddEntry(
        string key,
        string english,
        SourceSite site,
        string relative,
        Dictionary<string, StringEntry> entries,
        List<Diagnostic> diagnostics)
    {
        key = key.Trim();
        if (!entries.TryGetValue(key, out var existing))
        {
            entries[key] = new StringEntry(key, english, site);
            return;
        }

        if (!string.Equals(existing.English, english, StringComparison.Ordinal))
        {
            diagnostics.Add(new Diagnostic(
                Severity.Error,
                "LYN002",
                $"Key '{key}' is defined with conflicting English text. First: \"{existing.English}\"; here: \"{english}\".",
                relative,
                site.Line,
                site.Column));
            return;
        }

        existing.Sites.Add(site);
    }

    private static void WriteTemplate(
        Options options,
        string root,
        Dictionary<string, StringEntry> entries,
        List<Diagnostic> diagnostics)
    {
        var templatePath = Path.GetFullPath(options.TemplatePath!, root);
        var culture = options.Culture ?? Path.GetFileNameWithoutExtension(templatePath);
        var strings = new JsonObject();
        foreach (var entry in entries.Values.OrderBy(e => e.Key, StringComparer.Ordinal))
            strings[entry.Key] = entry.English;

        var document = new JsonObject
        {
            ["culture"] = culture,
            ["displayName"] = culture,
            ["strings"] = strings,
        };

        try
        {
            var directory = Path.GetDirectoryName(templatePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            var json = document.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
            File.WriteAllText(templatePath, json + Environment.NewLine, new UTF8Encoding(false));
            Console.WriteLine($"Wrote template with {entries.Count} keys to {MakeRelative(root, templatePath)}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(new Diagnostic(Severity.Error, "LYN000", $"Could not write template: {ex.Message}", templatePath));
        }
    }

    private static void CheckTranslation(
        string checkPath,
        string root,
        Dictionary<string, StringEntry> entries,
        List<Diagnostic> diagnostics)
    {
        var fullPath = Path.IsPathRooted(checkPath) ? checkPath : Path.Combine(root, checkPath);
        if (!File.Exists(fullPath))
        {
            diagnostics.Add(new Diagnostic(Severity.Error, "LYN000", $"Translation file '{fullPath}' does not exist.", fullPath));
            return;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(File.ReadAllText(fullPath), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            diagnostics.Add(new Diagnostic(Severity.Error, "LYN000", $"Could not read translation file: {ex.Message}", fullPath));
            return;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("strings", out var strings) ||
                strings.ValueKind != JsonValueKind.Object)
            {
                diagnostics.Add(new Diagnostic(Severity.Error, "LYN000", "Translation file must contain a 'strings' object.", fullPath));
                return;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in strings.EnumerateObject())
            {
                var key = property.Name;
                seen.Add(key);
                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    diagnostics.Add(new Diagnostic(Severity.Error, "LYN005", $"Translation for '{key}' must be a string.", fullPath));
                    continue;
                }

                if (!entries.TryGetValue(key, out var entry))
                {
                    diagnostics.Add(new Diagnostic(Severity.Error, "LYN005", $"Translation key '{key}' does not exist in source.", fullPath));
                    continue;
                }

                var translation = property.Value.GetString() ?? string.Empty;
                if (!TryParseFormat(translation, out var indices, out var formatError))
                {
                    diagnostics.Add(new Diagnostic(
                        Severity.Error,
                        "LYN006",
                        $"Translation for '{key}' is not a valid composite format string: {formatError}",
                        fullPath));
                    continue;
                }

                var unknown = indices.Where(index => !entry.PlaceholderIndices.Contains(index)).OrderBy(i => i).ToArray();
                if (unknown.Length > 0)
                {
                    diagnostics.Add(new Diagnostic(
                        Severity.Error,
                        "LYN006",
                        $"Translation for '{key}' uses placeholder(s) {string.Join(", ", unknown.Select(i => "{" + i + "}"))} " +
                        $"not present in the English template \"{entry.English}\".",
                        fullPath));
                }
            }

            var missing = entries.Keys.Where(key => !seen.Contains(key)).OrderBy(key => key, StringComparer.Ordinal).ToArray();
            if (missing.Length > 0)
            {
                var preview = string.Join(", ", missing.Take(5));
                var suffix = missing.Length > 5 ? $", ... (+{missing.Length - 5} more)" : string.Empty;
                diagnostics.Add(new Diagnostic(
                    Severity.Warning,
                    "LYN007",
                    $"{missing.Length} source key(s) are missing from this translation: {preview}{suffix}",
                    fullPath));
            }
        }
    }

    private static bool TryGetConstantString(ExpressionSyntax expression, out string value)
    {
        switch (expression)
        {
            case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression):
                value = literal.Token.ValueText;
                return true;
            case ParenthesizedExpressionSyntax parenthesized:
                return TryGetConstantString(parenthesized.Expression, out value);
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression):
                if (TryGetConstantString(binary.Left, out var left) &&
                    TryGetConstantString(binary.Right, out var right))
                {
                    value = left + right;
                    return true;
                }
                break;
        }

        value = string.Empty;
        return false;
    }

    private static bool TryParseFormat(string format, out HashSet<int> indices, out string error)
    {
        indices = [];
        error = string.Empty;
        var i = 0;
        while (i < format.Length)
        {
            var c = format[i];
            if (c == '{')
            {
                if (i + 1 < format.Length && format[i + 1] == '{')
                {
                    i += 2;
                    continue;
                }

                i++;
                var digitStart = i;
                while (i < format.Length && char.IsDigit(format[i]))
                    i++;
                if (i == digitStart)
                {
                    error = "missing placeholder index";
                    return false;
                }

                if (!int.TryParse(format.AsSpan(digitStart, i - digitStart), out var index))
                {
                    error = "placeholder index is too large";
                    return false;
                }

                if (i < format.Length && format[i] == ',')
                {
                    i++;
                    if (i < format.Length && format[i] == '-')
                        i++;
                    var alignStart = i;
                    while (i < format.Length && char.IsDigit(format[i]))
                        i++;
                    if (i == alignStart)
                    {
                        error = "missing alignment width";
                        return false;
                    }
                }

                if (i < format.Length && format[i] == ':')
                {
                    i++;
                    while (i < format.Length && format[i] != '}')
                    {
                        if (format[i] == '{')
                        {
                            error = "unescaped '{' inside format specifier";
                            return false;
                        }
                        i++;
                    }
                }

                if (i >= format.Length || format[i] != '}')
                {
                    error = "unclosed placeholder";
                    return false;
                }

                indices.Add(index);
                i++;
            }
            else if (c == '}')
            {
                if (i + 1 < format.Length && format[i + 1] == '}')
                {
                    i += 2;
                    continue;
                }

                error = "unmatched '}'";
                return false;
            }
            else
            {
                i++;
            }
        }

        return true;
    }

    private static IEnumerable<string> EnumerateSourceFiles(string directory)
    {
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            string[] files;
            string[] children;
            try
            {
                files = Directory.GetFiles(current, "*.cs");
                children = Directory.GetDirectories(current);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
                yield return file;

            foreach (var child in children.OrderByDescending(path => path, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(child);
                if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                pending.Push(child);
            }
        }
    }

    private static string MakeRelative(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative.StartsWith("..", StringComparison.Ordinal) ? path : relative;
    }

    private static void PrintHelp()
    {
        Console.WriteLine(
            """
            Layeron.Localization.Tool - design-time extraction and validation for inline localization definitions.

            Usage:
              Layeron.Localization.Tool [--root <dir>] [--sources <dir> ...] [--template <file> [--culture <code>]]
                                        [--check <translation.json> ...]

            --sources defaults to Layeron.App;Layeron.Contracts;Layeron.Contracts.UI;Layeron.Core;Layeron.Localization
            --template writes a JSON file with every extracted key mapped to its English source template.
            --check validates a language JSON file's keys and format placeholders against source definitions.
                    Missing translation keys are reported as warnings and fall back to inline English at runtime.
            """);
    }

    private sealed class Options
    {
        public string Root { get; private set; } = Directory.GetCurrentDirectory();

        public List<string> SourceDirectories { get; } = [];

        public string? TemplatePath { get; private set; }

        public string? Culture { get; private set; }

        public List<string> CheckPaths { get; } = [];

        public bool ShowHelp { get; private set; }

        public static Options Parse(string[] args)
        {
            var options = new Options();
            for (var i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--root" when i + 1 < args.Length:
                        options.Root = args[++i];
                        break;
                    case "--sources" when i + 1 < args.Length:
                        options.SourceDirectories.AddRange(args[++i].Split(
                            [';', ','],
                            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                        break;
                    case "--template" when i + 1 < args.Length:
                        options.TemplatePath = args[++i];
                        break;
                    case "--culture" when i + 1 < args.Length:
                        options.Culture = args[++i];
                        break;
                    case "--check" when i + 1 < args.Length:
                        options.CheckPaths.Add(args[++i]);
                        break;
                    case "--help" or "-h" or "/?":
                        options.ShowHelp = true;
                        break;
                }
            }

            if (options.SourceDirectories.Count == 0)
            {
                options.SourceDirectories.AddRange(
                [
                    "Layeron.App",
                    "Layeron.Contracts",
                    "Layeron.Contracts.UI",
                    "Layeron.Core",
                    "Layeron.Localization",
                ]);
            }

            return options;
        }
    }
}
