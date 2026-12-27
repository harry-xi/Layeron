namespace Layeron.Contracts;

/// <summary>
/// Persisted user overrides for the <c>app.keybindings</c> settings section. Values use the portable
/// text forms understood by the host; an absent id means "use the registered default" and an empty
/// list means "explicitly unbound". The host preserves unknown ids so plugin overrides survive unload.
/// </summary>
public sealed class KeybindingSettings
{
    /// <summary>Command id -> overriding portable key sequences (e.g. <c>Primary+O</c>).</summary>
    public Dictionary<string, List<string>> Commands { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Interaction action id -> overriding portable gesture strings (e.g. <c>Shift+Wheel</c>).</summary>
    public Dictionary<string, List<string>> Interactions { get; set; } = new(StringComparer.Ordinal);
}
