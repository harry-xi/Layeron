namespace Layeron.App.Settings;

/// <summary>
/// Operations the layout manager window uses to read and mutate the named workspace presets
/// owned by the main window. Every mutation persists through the <c>app.workspace</c> section and
/// returns a localized error message on failure, or null on success.
/// </summary>
public interface ILayoutPresetHost
{
    IReadOnlyList<LayoutPresetSettings> GetLayoutPresets();

    string? ActiveLayoutPresetName { get; }

    string? ApplyLayoutPreset(string name);

    string? SaveCurrentLayoutAsPreset(string name);

    string? UpdateLayoutPreset(string name);

    string? RenameLayoutPreset(string oldName, string newName);

    string? DeleteLayoutPreset(string name);
}
