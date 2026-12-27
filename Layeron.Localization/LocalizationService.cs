using System.Globalization;

namespace Layeron.Localization;

/// <summary>
/// Loads optional language catalogs from plain JSON files (or other sources), resolves the active
/// language with culture-parent and default-language fallback, and formats strings. English is the
/// default: every call site passes its key, English template, and formatting values inline, so no
/// default language file is needed and missing translations fall back to the inline English text.
/// </summary>
public sealed class LocalizationService
{
    public const string DefaultCultureCode = "en";

    private readonly Lock _gate = new();
    private readonly List<ILocalizationSource> _sources;
    private readonly Action<string>? _warn;
    private readonly string _defaultCultureName;
    private Dictionary<string, CatalogData> _catalogs = new(StringComparer.OrdinalIgnoreCase);
    private string _currentCultureName;

    public LocalizationService()
    {
        var options = new LocalizationOptions();
        _warn = null;
        _sources = [];
        _defaultCultureName = DefaultCultureCode;
        _currentCultureName = _defaultCultureName;
        ReloadSources();
    }

    public LocalizationService(LocalizationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _warn = options.Warn;
        _sources = [.. options.Sources];
        _defaultCultureName = CultureNames.TryNormalize(options.DefaultCulture, out var normalizedDefault)
            ? normalizedDefault
            : DefaultCultureCode;
        _currentCultureName = _defaultCultureName;
        ReloadSources();
    }

    public event EventHandler<LanguageChangedEventArgs>? LanguageChanged;

    public string DefaultCultureName => _defaultCultureName;

    public string CurrentCultureName
    {
        get
        {
            lock (_gate)
                return _currentCultureName;
        }
    }

    public CultureInfo CurrentCulture
    {
        get
        {
            var name = CurrentCultureName;
            try
            {
                return CultureInfo.GetCultureInfo(name);
            }
            catch (Exception ex) when (ex is CultureNotFoundException or ArgumentException)
            {
                return CultureInfo.InvariantCulture;
            }
        }
    }

    /// <summary>Languages currently available, default language first.</summary>
    public IReadOnlyList<LanguageInfo> AvailableLanguages
    {
        get
        {
            lock (_gate)
            {
                return _catalogs.Values
                    .OrderByDescending(catalog => string.Equals(catalog.CultureName, _defaultCultureName, StringComparison.OrdinalIgnoreCase))
                    .ThenBy(catalog => catalog.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(catalog => catalog.CultureName, StringComparer.OrdinalIgnoreCase)
                    .Select(catalog => new LanguageInfo(catalog.CultureName, catalog.DisplayName, catalog.SourceName))
                    .ToArray();
            }
        }
    }

    /// <summary>
    /// Selects a language by culture name. Missing regional catalogs fall back to their parent
    /// culture and then to the default language. Returns false when the request had to fall back
    /// because no matching catalog existed.
    /// </summary>
    public bool SetLanguage(string? cultureName)
    {
        string target;
        bool found;
        string previous;

        lock (_gate)
        {
            previous = _currentCultureName;
            found = TryResolveLocked(cultureName, out target);
            if (!found)
                target = _defaultCultureName;
            _currentCultureName = target;
        }

        if (!string.Equals(previous, target, StringComparison.OrdinalIgnoreCase))
            LanguageChanged?.Invoke(this, new LanguageChangedEventArgs(previous, target));

        return found;
    }

    /// <summary>Re-reads all language sources; useful after installing a language file at runtime.</summary>
    public void ReloadSources()
    {
        var catalogs = new Dictionary<string, CatalogData>(StringComparer.OrdinalIgnoreCase);

        foreach (var source in _sources)
        {
            IReadOnlyList<LocalizationCatalog> loaded;
            try
            {
                loaded = source.Load() ?? [];
            }
            catch (Exception ex)
            {
                _warn?.Invoke($"Localization source '{source.Name}' failed: {ex.Message}");
                continue;
            }

            foreach (var catalog in loaded)
            {
                if (catalog is null)
                    continue;

                if (!CultureNames.TryNormalize(catalog.CultureName, out var culture))
                {
                    _warn?.Invoke(
                        $"Localization source '{source.Name}' provided an invalid culture '{catalog.CultureName}'.");
                    continue;
                }

                if (!catalogs.TryGetValue(culture, out var merged))
                {
                    merged = new CatalogData(culture);
                    catalogs[culture] = merged;
                }

                var sourceName = string.IsNullOrWhiteSpace(catalog.SourceName) ? source.Name : catalog.SourceName;
                merged.SourceName = sourceName;
                if (!string.IsNullOrWhiteSpace(catalog.DisplayName))
                    merged.DisplayName = catalog.DisplayName.Trim();

                if (catalog.Strings is not null)
                {
                    foreach (var pair in catalog.Strings)
                    {
                        if (string.IsNullOrEmpty(pair.Key) || pair.Value is null)
                            continue;
                        merged.Strings[pair.Key] = pair.Value;
                    }
                }
            }
        }

        // The default language always exists, using the inline source templates. A language file
        // for the default culture may still provide a display name or override individual keys.
        if (!catalogs.TryGetValue(_defaultCultureName, out var defaultCatalog))
        {
            defaultCatalog = new CatalogData(_defaultCultureName)
            {
                DisplayName = CultureNames.DefaultDisplayName(_defaultCultureName),
                SourceName = "built-in",
            };
            catalogs[_defaultCultureName] = defaultCatalog;
        }

        foreach (var catalog in catalogs.Values)
        {
            if (string.IsNullOrWhiteSpace(catalog.DisplayName))
                catalog.DisplayName = CultureNames.DefaultDisplayName(catalog.CultureName);
            if (string.IsNullOrWhiteSpace(catalog.SourceName))
                catalog.SourceName = "built-in";
        }

        string previous;
        string target;
        lock (_gate)
        {
            previous = _currentCultureName;
            _catalogs = catalogs;
            if (!TryResolveLocked(_currentCultureName, out target))
                target = _defaultCultureName;
            _currentCultureName = target;
        }

        if (!string.Equals(previous, target, StringComparison.OrdinalIgnoreCase))
            LanguageChanged?.Invoke(this, new LanguageChangedEventArgs(previous, target));
    }

    /// <summary>Whether a translation exists for the key in the active language or its fallbacks.</summary>
    public bool TryGet(string key, out string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        lock (_gate)
            return TryLookupLocked(key, out value!);
    }

    /// <summary>
    /// Translates and formats a key using the inline English template and values as fallback. A
    /// malformed translation safely falls back to the English template instead of throwing.
    /// </summary>
    public string T(string key, string englishTemplate, params object?[] values)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(englishTemplate);

        string? translation;
        lock (_gate)
            translation = TryLookupLocked(key, out var value) ? value : null;

        if (values is null || values.Length == 0)
            return translation ?? englishTemplate;

        var culture = CurrentCulture;
        if (translation is not null)
        {
            try
            {
                return string.Format(culture, translation, values);
            }
            catch (FormatException ex)
            {
                _warn?.Invoke(
                    $"Translation for key '{key}' has an invalid format string; using the inline English template ({ex.Message}).");
            }
        }

        try
        {
            return string.Format(culture, englishTemplate, values);
        }
        catch (FormatException ex)
        {
            _warn?.Invoke($"English template for key '{key}' has an invalid format string: {ex.Message}");
            return englishTemplate;
        }
    }

    private bool TryResolveLocked(string? requested, out string resolved)
    {
        resolved = string.Empty;
        if (!CultureNames.TryNormalize(requested, out var normalized))
            return false;

        foreach (var candidate in CultureNames.ParentChain(normalized))
        {
            foreach (var available in _catalogs.Keys)
            {
                if (string.Equals(available, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    resolved = available;
                    return true;
                }
            }
        }

        return false;
    }

    private bool TryLookupLocked(string key, out string value)
    {
        foreach (var candidate in CultureNames.ParentChain(_currentCultureName))
        {
            if (_catalogs.TryGetValue(candidate, out var catalog) &&
                catalog.Strings.TryGetValue(key, out value!))
            {
                return true;
            }
        }

        foreach (var candidate in CultureNames.ParentChain(_defaultCultureName))
        {
            if (string.Equals(candidate, _currentCultureName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (_catalogs.TryGetValue(candidate, out var catalog) &&
                catalog.Strings.TryGetValue(key, out value!))
            {
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private sealed class CatalogData(string cultureName)
    {
        public string CultureName { get; } = cultureName;

        public string DisplayName { get; set; } = string.Empty;

        public string SourceName { get; set; } = string.Empty;

        public Dictionary<string, string> Strings { get; } = new(StringComparer.Ordinal);
    }
}
