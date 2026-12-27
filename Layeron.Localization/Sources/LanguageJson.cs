using System.Text.Json;

namespace Layeron.Localization.Sources;

internal static class LanguageJson
{
    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    public static LocalizationCatalog? Parse(
        string json,
        string? fallbackCulture,
        string? fallbackDisplayName,
        string sourceName,
        Action<string>? warn)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, ReadOptions);
        }
        catch (JsonException ex)
        {
            warn?.Invoke($"Language file from '{sourceName}' is not valid JSON: {ex.Message}");
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                warn?.Invoke($"Language file from '{sourceName}' must contain a JSON object.");
                return null;
            }

            var hasStringsSection = root.TryGetProperty("strings", out var nested) &&
                                    nested.ValueKind == JsonValueKind.Object;
            var stringsElement = hasStringsSection ? nested : root;

            var culture = ReadString(root, "culture")
                ?? ReadString(root, "locale")
                ?? fallbackCulture;
            if (string.IsNullOrWhiteSpace(culture))
            {
                warn?.Invoke($"Language file from '{sourceName}' does not declare a culture.");
                return null;
            }

            var displayName = ReadString(root, "displayName") ?? fallbackDisplayName;
            var strings = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var property in stringsElement.EnumerateObject())
            {
                if (!hasStringsSection &&
                    property.Name is "culture" or "locale" or "displayName" or "$schema" or "strings")
                {
                    continue;
                }

                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    warn?.Invoke(
                        $"Ignoring non-string value for localization key '{property.Name}' in '{sourceName}'.");
                    continue;
                }

                strings[property.Name] = property.Value.GetString() ?? string.Empty;
            }

            return new LocalizationCatalog(culture.Trim(), displayName?.Trim(), strings, sourceName);
        }
    }

    private static string? ReadString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            return null;

        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }
}
