namespace Layeron.Localization;

/// <summary>
/// A source of localization catalogs. Sources are independent of the application binary: the host
/// combines plain JSON language files from multiple folders and any custom source.
/// </summary>
public interface ILocalizationSource
{
    /// <summary>Stable, human-readable source name used in diagnostics and language metadata.</summary>
    string Name { get; }

    /// <summary>Loads the catalogs provided by this source. Called once during service construction.</summary>
    IReadOnlyList<LocalizationCatalog> Load();
}

/// <summary>One language catalog: a culture name, optional display name, and flat key/value strings.</summary>
public sealed record LocalizationCatalog(
    string CultureName,
    string? DisplayName,
    IReadOnlyDictionary<string, string> Strings,
    string SourceName = "");

/// <summary>One discovered language available for selection.</summary>
public sealed record LanguageInfo(string CultureName, string DisplayName, string SourceName);

/// <summary>Event payload raised when the active language changes at runtime.</summary>
public sealed class LanguageChangedEventArgs(string previousCultureName, string currentCultureName) : EventArgs
{
    public string PreviousCultureName { get; } = previousCultureName;

    public string CurrentCultureName { get; } = currentCultureName;
}
