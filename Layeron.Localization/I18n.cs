namespace Layeron.Localization;

/// <summary>
/// Convenience facade used by UI code and plugins. Every call provides a stable key, the inline
/// English template, and optional formatting values. English works with no language file; other
/// languages come from plain JSON language files loaded into <see cref="LocalizationService"/>.
/// </summary>
public static class I18n
{
    private static LocalizationService _current = new();

    public static LocalizationService Current => Volatile.Read(ref _current);

    public static void Use(LocalizationService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        Volatile.Write(ref _current, service);
    }

    public static string T(string key, string englishTemplate, params object?[] values) =>
        Current.T(key, englishTemplate, values);

    public static bool TryGet(string key, out string value) => Current.TryGet(key, out value);
}
