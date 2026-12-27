using System.Text;
using Layeron.Localization.Sources;

namespace Layeron.Localization;

/// <summary>
/// Loads language catalogs from <c>*.json</c> files in a directory. A file normally contains
/// <c>{ "culture": "fr", "displayName": "Français", "strings": { "key": "value" } }</c>; the
/// culture falls back to the file name (or parent folder name for flat maps).
/// </summary>
public sealed class JsonLanguageFileSource : ILocalizationSource
{
    private readonly string _directory;
    private readonly bool _recursive;
    private readonly Action<string>? _warn;

    public JsonLanguageFileSource(string directory, bool recursive = false, Action<string>? warn = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        _recursive = recursive;
        _warn = warn;
    }

    public string Name => $"json-files:{_directory}";

    public IReadOnlyList<LocalizationCatalog> Load()
    {
        if (!Directory.Exists(_directory))
            return [];

        List<LocalizationCatalog> catalogs = [];
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(
                _directory,
                "*.json",
                _recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _warn?.Invoke($"Could not enumerate language files in '{_directory}': {ex.Message}");
            return catalogs;
        }

        foreach (var file in files.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var text = File.ReadAllText(file, Encoding.UTF8);
                var sourceName = $"{file}";
                var catalog = LanguageJson.Parse(
                    text,
                    FallbackCulture(file),
                    fallbackDisplayName: null,
                    sourceName,
                    _warn);
                if (catalog is not null)
                    catalogs.Add(catalog);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                _warn?.Invoke($"Could not read language file '{file}': {ex.Message}");
            }
        }

        return catalogs;
    }

    private static string? FallbackCulture(string file)
    {
        var stem = Path.GetFileNameWithoutExtension(file);
        if (CultureNames.TryNormalize(stem, out _))
            return stem;

        var parent = Directory.GetParent(file);
        if (parent is not null && CultureNames.TryNormalize(parent.Name, out _))
            return parent.Name;

        return null;
    }
}
