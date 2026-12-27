using Layeron.App.ViewModels;
using Layeron.Contracts;

namespace Layeron.App.Settings;

/// <summary>
/// Keeps the persisted view options section and the live <see cref="SliceViewerState"/> in sync.
/// Toolbar toggles, the curve tool window and the generated settings page all change the same
/// options; every change is written back to the section so it survives a restart.
/// </summary>
public sealed class ViewSettingsBinder : IDisposable
{
    private readonly ISettingsSection<ViewSettings> _section;
    private readonly SliceViewerState _state;
    private bool _applying;
    private bool _disposed;

    public ViewSettingsBinder(ISettingsSection<ViewSettings> section, SliceViewerState state)
    {
        _section = section ?? throw new ArgumentNullException(nameof(section));
        _state = state ?? throw new ArgumentNullException(nameof(state));

        ApplyToState();
        _section.Changed += OnSectionChanged;
        _state.Changed += OnStateChanged;
    }

    private void OnSectionChanged(object? sender, EventArgs e)
    {
        if (_disposed)
            return;

        ApplyToState();
    }

    private void ApplyToState()
    {
        if (_disposed || _applying)
            return;

        _applying = true;
        try
        {
            var value = _section.Value;
            _state.SetPhysicalMode(value.PhysicalScaleEnabled);
            _state.SetCurveMode(value.MappingCurveEnabled);
        }
        finally
        {
            _applying = false;
        }
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (_disposed || _applying)
            return;

        var physical = _state.PhysicalMode;
        var curve = _state.CurveMode;
        var value = _section.Value;
        if (value.PhysicalScaleEnabled == physical && value.MappingCurveEnabled == curve)
            return;

        _section.Update(settings =>
        {
            settings.PhysicalScaleEnabled = physical;
            settings.MappingCurveEnabled = curve;
        });
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _section.Changed -= OnSectionChanged;
        _state.Changed -= OnStateChanged;
    }
}
