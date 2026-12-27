using System.Globalization;

namespace Layeron.Localization;

internal static class CultureNames
{
    public static bool TryNormalize(string? name, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(name))
            return false;

        var trimmed = name.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 64)
            return false;

        foreach (var ch in trimmed)
        {
            if (!(char.IsLetterOrDigit(ch) || ch == '-'))
                return false;
        }

        try
        {
            var culture = CultureInfo.GetCultureInfo(trimmed);
            if (string.IsNullOrEmpty(culture.Name))
                return false;

            normalized = culture.Name;
            return true;
        }
        catch (CultureNotFoundException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static string DefaultDisplayName(string cultureName)
    {
        try
        {
            var culture = CultureInfo.GetCultureInfo(cultureName);
            return !string.IsNullOrWhiteSpace(culture.NativeName)
                ? culture.NativeName
                : !string.IsNullOrWhiteSpace(culture.DisplayName)
                    ? culture.DisplayName
                    : cultureName;
        }
        catch (Exception ex) when (ex is CultureNotFoundException or ArgumentException)
        {
            return cultureName;
        }
    }

    public static IEnumerable<string> ParentChain(string cultureName)
    {
        string? current = cultureName;
        var guard = 0;
        while (!string.IsNullOrEmpty(current) && guard++ < 16)
        {
            yield return current;
            try
            {
                var parent = CultureInfo.GetCultureInfo(current).Parent;
                if (parent.Name.Length == 0 || string.Equals(parent.Name, current, StringComparison.OrdinalIgnoreCase))
                    yield break;
                current = parent.Name;
            }
            catch (Exception ex) when (ex is CultureNotFoundException or ArgumentException)
            {
                yield break;
            }
        }
    }
}
