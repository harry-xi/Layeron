using System.Text.Json;

namespace Layeron.App.Settings;

/// <summary>
/// Encodes the toolbar layout as a JSON array of bands, each holding group ids left to right.
/// Parsing is tolerant: unknown ids are ignored, duplicates collapse to the first occurrence and
/// groups missing from the saved layout (for example newly added groups) are appended so they
/// remain reachable after an upgrade.
/// </summary>
public static class ToolBarLayoutCodec
{
    public static string Serialize(IReadOnlyList<IReadOnlyList<string>> bands)
    {
        ArgumentNullException.ThrowIfNull(bands);
        var payload = new List<string[]>(bands.Count);
        foreach (var band in bands)
            payload.Add([.. band]);
        return JsonSerializer.Serialize(payload);
    }

    public static IReadOnlyList<IReadOnlyList<string>>? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        try
        {
            var parsed = JsonSerializer.Deserialize<List<List<string>>>(text);
            if (parsed is null)
                return null;

            var bands = new List<IReadOnlyList<string>>(parsed.Count);
            foreach (var band in parsed)
                bands.Add(band ?? []);
            return bands;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static IReadOnlyList<IReadOnlyList<string>> Normalize(
        IReadOnlyList<IReadOnlyList<string>>? saved,
        IReadOnlyList<IReadOnlyList<string>> defaults)
    {
        ArgumentNullException.ThrowIfNull(defaults);

        var known = new HashSet<string>(StringComparer.Ordinal);
        var defaultOrder = new List<string>();
        foreach (var band in defaults)
        {
            foreach (var id in band)
            {
                if (known.Add(id))
                    defaultOrder.Add(id);
            }
        }

        if (saved is null || saved.Count == 0)
            return Clone(defaults);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<IReadOnlyList<string>>();
        foreach (var band in saved)
        {
            var ids = new List<string>();
            foreach (var id in band)
            {
                if (!known.Contains(id) || !seen.Add(id))
                    continue;
                ids.Add(id);
            }

            if (ids.Count > 0)
                result.Add(ids);
        }

        if (result.Count == 0)
            return Clone(defaults);

        var missing = new List<string>();
        foreach (var id in defaultOrder)
        {
            if (!seen.Contains(id))
                missing.Add(id);
        }

        if (missing.Count > 0)
        {
            var last = new List<string>(result[^1]);
            last.AddRange(missing);
            result[^1] = last;
        }

        return result;
    }

    private static IReadOnlyList<IReadOnlyList<string>> Clone(IReadOnlyList<IReadOnlyList<string>> bands)
    {
        var clone = new List<IReadOnlyList<string>>(bands.Count);
        foreach (var band in bands)
            clone.Add([.. band]);
        return clone;
    }
}
