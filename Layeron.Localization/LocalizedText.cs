namespace Layeron.Localization;

/// <summary>
/// Describes localized text passed through a compile-time annotation. Because C# attribute
/// arguments cannot be tuples or custom structs, an attribute accepts either a plain literal string
/// or a one-dimensional two-element string array <c>{ key, english }</c>.
/// </summary>
public static class LocalizedText
{
    public static bool TryParse(object? value, out string key, out string english)
    {
        key = string.Empty;
        english = string.Empty;
        if (value is not string[] { Length: 2 } pair)
            return false;

        if (string.IsNullOrWhiteSpace(pair[0]) || string.IsNullOrWhiteSpace(pair[1]))
            return false;

        key = pair[0].Trim();
        english = pair[1].Trim();
        return true;
    }
}
