namespace Layeron.Localization;

/// <summary>Configuration for <see cref="LocalizationService"/>.</summary>
public sealed class LocalizationOptions
{
    /// <summary>Culture used when the active language is unavailable and for missing-key fallback.</summary>
    public string DefaultCulture { get; set; } = LocalizationService.DefaultCultureCode;

    /// <summary>Ordered sources; later sources override keys from earlier sources of the same culture.</summary>
    public IList<ILocalizationSource> Sources { get; } = [];

    /// <summary>Receives diagnostics for unreadable files, malformed catalogs, or failing sources.</summary>
    public Action<string>? Warn { get; set; }
}
