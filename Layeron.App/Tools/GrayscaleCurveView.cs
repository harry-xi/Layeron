using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Layeron.App.Controls;
using Layeron.App.ViewModels;
using Layeron.Big3DArray;
using Layeron.Contracts;
using Layeron.Localization;
using Layeron.Plugin;

namespace Layeron.App.Tools;

/// <summary>
/// Content of the grayscale curve dock tool window. Only the curve plot and its three essential
/// controls are shown; the plot background is the active volume's gray-level distribution, and
/// edits are applied to the shared slice state immediately.
/// </summary>
public sealed class GrayscaleCurveView : UserControl
{
    private readonly SliceViewerState _state;
    private readonly IVolumeService _volumeService;
    private readonly IPluginLog? _log;
    private readonly CurveEditorModel _model;
    private readonly GrayscaleCurveEditor _editor;
    private readonly Grid _controls = new() { Spacing = CurveEditorLayoutPanel.Gap };
    private readonly CurveEditorLayoutPanel _layout;
    private readonly ToggleButton _enabledToggle;
    private CancellationTokenSource? _histogramCts;
    private bool _suppressToggle;
    private bool _applyingStateCurve;
    private bool _disposed;

    public GrayscaleCurveView(SliceViewerState state, IVolumeService volumeService, IPluginLog? log = null)
    {
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _volumeService = volumeService ?? throw new ArgumentNullException(nameof(volumeService));
        _log = log;

        _model = new CurveEditorModel(_state.Curve);
        _editor = new GrayscaleCurveEditor(_model)
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top,
        };
        _editor.WithTheme((theme, editor) =>
        {
            var palette = theme.Palette;
            editor.CurveColor = palette.WindowText;
            editor.PlotBackground = palette.ControlBackground;
            editor.PlotBorder = palette.ControlBorder;
            editor.GridColor = palette.ControlBorder.Lerp(palette.ControlBackground, 0.35);
            editor.HistogramColor = palette.Accent.WithAlpha(64);
            editor.AxisTextColor = palette.WindowText.Lerp(palette.ControlBackground, 0.25);
        });

        _enabledToggle = ToggleButton(
            I18n.T("curve.enabled", "Enable"),
            I18n.T("curve.enabled.tooltip", "Enable or disable the display mapping curve for slice views"));
        _enabledToggle.IsChecked = _state.CurveMode;
        _enabledToggle.CheckedChanged += OnCurveEnabledChanged;

        var linearButton = TextButton(
            I18n.T("curve.linear", "Linear"),
            I18n.T("curve.linear.tooltip", "Set the curve to the linear identity mapping"));
        linearButton.Click += () => _model.Load(DisplayCurve.Linear);

        var resetButton = TextButton(
            I18n.T("curve.default", "Default"),
            I18n.T("curve.default.tooltip", "Restore the default S-shaped mapping curve"));
        resetButton.Click += () => _model.Load(DisplayCurve.Default);

        foreach (var button in new FrameworkElement[] { _enabledToggle, linearButton, resetButton })
        {
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.VerticalAlignment = VerticalAlignment.Stretch;
            _controls.Add(button);
        }

        _layout = new CurveEditorLayoutPanel(_controls, _editor);
        _model.Changed += OnModelCurveChanged;
        _state.Changed += OnStateChanged;
        _volumeService.VolumeChanged += OnVolumeChanged;

        StartHistogram();
        Content = _layout;
    }

    public CurveEditorModel Model => _model;

    public GrayscaleCurveEditor Editor => _editor;

    private static ToggleButton ToggleButton(string text, string toolTip)
    {
        var button = new ToggleButton().Content(text);
        button.Padding = new Thickness(8, 2, 8, 2);
        button.MinHeight = 24;
        button.MinWidth = 44;
        return button.ToolTip(toolTip);
    }

    private static Button TextButton(string text, string toolTip)
    {
        var button = new Button().Content(text);
        button.Padding = new Thickness(8, 2, 8, 2);
        button.MinHeight = 24;
        button.MinWidth = 44;
        return button.ToolTip(toolTip);
    }

    private void OnCurveEnabledChanged(bool enabled)
    {
        if (_suppressToggle || _disposed)
            return;

        _state.SetCurveMode(enabled);
    }

    private void OnModelCurveChanged(object? sender, EventArgs e)
    {
        if (_disposed || _applyingStateCurve)
            return;

        if (!ReferenceEquals(_state.Curve, _model.Curve))
            _state.SetCurve(_model.Curve);
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (_disposed)
            return;

        var enabled = _state.CurveMode;
        if (_enabledToggle.IsChecked != enabled)
        {
            _suppressToggle = true;
            try
            {
                _enabledToggle.IsChecked = enabled;
            }
            finally
            {
                _suppressToggle = false;
            }
        }

        if (ReferenceEquals(_state.Curve, _model.Curve))
            return;

        _applyingStateCurve = true;
        try
        {
            _model.Load(_state.Curve);
        }
        finally
        {
            _applyingStateCurve = false;
        }
    }

    private void OnVolumeChanged(object? sender, EventArgs e) => StartHistogram();

    private void StartHistogram()
    {
        if (_disposed)
            return;

        _histogramCts?.Cancel();
        _histogramCts?.Dispose();
        _histogramCts = null;
        _editor.SetHistogram(null);

        var volume = _volumeService.Volume;
        if (volume is null)
            return;

        var cts = new CancellationTokenSource();
        _histogramCts = cts;
        _ = ComputeHistogramAsync(volume, cts);
    }

    private async Task ComputeHistogramAsync(ReadonlyBig3DArray volume, CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            var bins = await Task.Run(() => VolumeHistogram.Compute(volume, token), token);
            PostToUi(() =>
            {
                if (_disposed || token.IsCancellationRequested || !ReferenceEquals(_histogramCts, cts))
                    return;
                if (!ReferenceEquals(_volumeService.Volume, volume))
                    return;

                _editor.SetHistogram(bins);
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                _log?.Warn($"Failed to compute gray-level histogram: {ex.Message}");
        }
    }

    private void PostToUi(Action action)
    {
        if (_disposed)
            return;

        var dispatcher = Application.IsRunning ? Application.Current.Dispatcher : null;
        if (dispatcher is null || dispatcher.IsOnUIThread)
        {
            action();
            return;
        }

        dispatcher.BeginInvoke(action);
    }

    protected override void OnDispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _histogramCts?.Cancel();
        _histogramCts?.Dispose();
        _histogramCts = null;
        _model.Changed -= OnModelCurveChanged;
        _state.Changed -= OnStateChanged;
        _volumeService.VolumeChanged -= OnVolumeChanged;
        _enabledToggle.CheckedChanged -= OnCurveEnabledChanged;
        _editor.SetHistogram(null);
        _layout.Dispose();
        base.OnDispose();
    }
}
