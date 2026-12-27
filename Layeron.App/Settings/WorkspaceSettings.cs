namespace Layeron.App.Settings;

/// <summary>
/// Persisted workspace layout for the <c>app.workspace</c> settings section. Layouts are stored as
/// strings (MewDock JSON and the toolbar group/band codec) so unknown future fields stay untouched
/// in the settings document.
/// </summary>
public sealed class WorkspaceSettings
{
    private List<string> _hiddenToolBarGroups = [];
    private List<LayoutPresetSettings> _layoutPresets = [];

    /// <summary>MewDock layout JSON written by <c>DockingManager.SaveLayout</c>.</summary>
    public string DockLayout { get; set; } = string.Empty;

    /// <summary>Toolbar band/group order encoded by <see cref="ToolBarLayoutCodec"/>.</summary>
    public string ToolBarLayout { get; set; } = string.Empty;

    /// <summary>Toolbar group ids hidden from the toolbar through View &gt; Toolbars.</summary>
    public List<string> HiddenToolBarGroups
    {
        get => _hiddenToolBarGroups;
        set => _hiddenToolBarGroups = value ?? [];
    }

    /// <summary>User-created named workspace layout presets.</summary>
    public List<LayoutPresetSettings> LayoutPresets
    {
        get => _layoutPresets;
        set => _layoutPresets = value ?? [];
    }

    /// <summary>Name of the preset most recently applied or saved, or empty when customized.</summary>
    public string ActiveLayoutPreset { get; set; } = string.Empty;
}

/// <summary>One named snapshot of the dock layout, toolbar layout and toolbar visibility.</summary>
public sealed class LayoutPresetSettings
{
    private List<string> _hiddenToolBarGroups = [];

    public string Name { get; set; } = string.Empty;

    public string DockLayout { get; set; } = string.Empty;

    public string ToolBarLayout { get; set; } = string.Empty;

    public List<string> HiddenToolBarGroups
    {
        get => _hiddenToolBarGroups;
        set => _hiddenToolBarGroups = value ?? [];
    }
}
