using System;
using System.Numerics;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using Layeron.Plugin.Abstractions;

namespace Layeron.Plugins.Model3D;

/// <summary>
/// The document tab: a bare 3D viewport over the models held by <see cref="Mask3DModelManager"/>.
/// <para>
/// It deliberately owns no creation UI. The tool panel is where a user picks a mask, chooses a
/// rebuild method and manages the resulting models; this tab stays a primary view that can be left
/// open while the panel changes. The two communicate only through the shared manager, so neither
/// holds a reference to the other and closing one does not disturb the other.
/// </para>
/// <para>
/// The model is produced by <see cref="Mask3DGeometry"/> (pure CPU array work) and drawn by Aura3D
/// through the OpenGL context Avalonia already hosts, so there is no bespoke rasteriser and no second
/// windowing stack. Clicking a mask surface moves the shared crosshair to the voxel under the cursor,
/// which is the link between the 3D view and the slice views.
/// </para>
/// <para>
/// Two view controls float over the render: a toggle for the crosshair mark and a backdrop colour
/// picker. The mark itself is a cached scene node owned by <see cref="Mask3DViewport"/>, so moving the
/// crosshair in a slice view moves the 3D marker too.
/// </para>
/// </summary>
public sealed partial class Mask3DView : UserControl, IDisposable
{
    private readonly Mask3DModelManager? _models;
    private readonly IVolumeService? _volumes;
    private readonly Mask3DViewport? _viewport;
    private readonly Control? _emptyHint;
    private readonly ToggleButton? _crosshairToggle;
    private readonly Border? _backgroundSwatch;
    private readonly TextBox? _hexColorBox;
    private readonly TextBlock? _hexColorError;

    private Color _backgroundColor = Color.FromRgb(28, 30, 34);
    private bool _disposed;

    /// <summary>
    /// Design-time / runtime-XAML constructor.
    /// <para>
    /// A XAML resource with an <c>x:Class</c> must expose a public parameterless constructor, otherwise
    /// the runtime loader cannot reach it at all (AVLN3001). It builds the visual tree and nothing else:
    /// the host always creates this view through the manager overload below, so no engine thread is
    /// started and no model subscription is wired here.
    /// </para>
    /// </summary>
    public Mask3DView()
    {
        InitializeComponent();
    }

    internal Mask3DView(Mask3DModelManager models, IPluginServices services)
    {
        _models = models;
        _volumes = services.Volumes;

        InitializeComponent();

        _viewport = this.FindControl<Mask3DViewport>("Viewport");
        _emptyHint = this.FindControl<Control>("EmptyHint");
        _crosshairToggle = this.FindControl<ToggleButton>("CrosshairToggle");
        _backgroundSwatch = this.FindControl<Border>("BackgroundSwatch");
        _hexColorBox = this.FindControl<TextBox>("HexColorBox");
        _hexColorError = this.FindControl<TextBlock>("HexColorError");

        if (_viewport is { } viewport)
        {
            viewport.SurfacePicked += OnSurfacePicked;
            _backgroundColor = viewport.BackgroundColor;
        }

        if (_crosshairToggle is { } toggle)
            toggle.Click += OnCrosshairToggleClick;

        ApplyBackground(_backgroundColor);

        if (_volumes is { } volumes)
        {
            volumes.CrosshairChanged += OnCrosshairChanged;
            volumes.Replaced += OnVolumeReplaced;
        }

        // The tab may be created before or after models exist (layout restore, or the panel already
        // generated something); the same sync covers both, and Loaded covers the scene being ready.
        _models.Changed += OnModelsChanged;
        Loaded += OnLoaded;
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        Sync();
        SyncCrosshair();
    }

    private void OnModelsChanged()
    {
        // Mutations happen on the UI thread, but a restored layout can deliver the event while the
        // view is still being attached; posting keeps the viewport update on the dispatcher.
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                Sync();
        });
    }

    private void Sync()
    {
        if (_models is not { } models)
            return;

        _viewport?.ShowModels(models.Models);

        if (_emptyHint is { } hint)
            hint.IsVisible = models.Models.Count == 0;
    }

    /// <summary>
    /// A click on a model surface is a request to inspect that point. Every model in the scene shares
    /// the volume's world frame, including imports, so the picked world point maps to the containing
    /// voxel directly; <see cref="Mask3DScene.VoxelAt"/> clamps coordinates outside the volume.
    /// </summary>
    private void OnSurfacePicked(Mask3DModel model, Vector3 world)
    {
        if (_disposed || !model.CanLocateVoxel)
            return;

        if (_volumes is not { } volumes || volumes.Current is not { } volume)
            return;

        var (x, y, z) = Mask3DScene.VoxelAt(world, volume.X, volume.Y, volume.Z);
        volumes.SetCrosshair(x, y, z);
    }

    /// <summary>
    /// Mirrors the shared crosshair into the scene marker. The volume service raises this from the
    /// slice views and from this view's own picking, so both stay on the same voxel without extra
    /// plumbing.
    /// </summary>
    private void OnCrosshairChanged()
    {
        if (_disposed)
            return;

        if (Dispatcher.UIThread.CheckAccess())
            SyncCrosshair();
        else
            Dispatcher.UIThread.Post(SyncCrosshair);
    }

    /// <summary>A new volume replaces the old one's dimensions and usually resets the crosshair.</summary>
    private void OnVolumeReplaced(long version) => OnCrosshairChanged();

    private void SyncCrosshair()
    {
        if (_disposed || _viewport is not { } viewport)
            return;

        if (_volumes is not { } volumes || volumes.Current is null)
        {
            viewport.ClearCrosshair();
            return;
        }

        viewport.SetCrosshair(volumes.CurrentX, volumes.CurrentY, volumes.CurrentZ);
    }

    private void OnCrosshairToggleClick(object? sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton toggle)
            _viewport?.SetCrosshairVisible(toggle.IsChecked == true);
    }

    private void OnBackgroundPresetClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string text } && Color.TryParse(text, out var color))
            ApplyBackground(color);
    }

    private void OnHexApplyClick(object? sender, RoutedEventArgs e) => ApplyHexColor();

    private void OnHexColorTextChanged(object? sender, TextChangedEventArgs e) => ShowHexError(false);

    private void OnHexColorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;
        ApplyHexColor();
    }

    /// <summary>
    /// Reads the hex field and applies it. Input may omit the leading '#', and three-digit shorthand
    /// is accepted along with the usual six digits; anything else keeps the previous colour.
    /// </summary>
    private void ApplyHexColor()
    {
        if (_hexColorBox is not { } box)
            return;

        var text = box.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            ShowHexError(true);
            return;
        }

        if (text[0] != '#')
            text = "#" + text;

        if (!Color.TryParse(text, out var color))
        {
            ShowHexError(true);
            return;
        }

        ShowHexError(false);
        ApplyBackground(color);
    }

    private void ShowHexError(bool visible)
    {
        if (_hexColorError is { } error)
            error.IsVisible = visible;
    }

    /// <summary>
    /// Applies a backdrop colour to the viewport and keeps the chip and the hex field in step,
    /// whether the change came from a preset or from typed input.
    /// </summary>
    private void ApplyBackground(Color color)
    {
        // The renderer treats the backdrop as an opaque clear colour; forcing alpha avoids showing a
        // transparent sample (or black) through the render surface.
        color = Color.FromArgb(255, color.R, color.G, color.B);

        _backgroundColor = color;
        _viewport?.SetBackgroundColor(color);

        if (_backgroundSwatch is { } swatch)
            swatch.Background = new SolidColorBrush(color);

        if (_hexColorBox is { } box)
            box.Text = $"#{color.R:X2}{color.G:X2}{color.B:X2}";

        ShowHexError(false);
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }

    /// <summary>
    /// Called by the host when the tab closes or the plugin unloads. The manager outlives the tab, so
    /// there is nothing to cancel here - only the subscription to detach.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        if (_models is { } models)
            models.Changed -= OnModelsChanged;

        if (_volumes is { } volumes)
        {
            volumes.CrosshairChanged -= OnCrosshairChanged;
            volumes.Replaced -= OnVolumeReplaced;
        }

        if (_crosshairToggle is { } toggle)
            toggle.Click -= OnCrosshairToggleClick;

        if (_viewport is { } viewport)
        {
            viewport.SurfacePicked -= OnSurfacePicked;

            // The manager's nodes outlive this tab. Handing them back before the control is detached
            // is what lets the next opening adopt them instead of throwing "node already belongs to
            // a scene", and stops the closed scene from rooting them.
            viewport.ReleaseSceneNodes();
        }

        Loaded -= OnLoaded;
    }
}
