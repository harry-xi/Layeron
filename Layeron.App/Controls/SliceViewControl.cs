using System.Numerics;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Rendering;
using Aprillz.MewUI.Text;
using Layeron.App.Input;
using Layeron.App.Settings;
using Layeron.App.Tools.Editing;
using Layeron.App.ViewModels;
using Layeron.Big3DArray;
using Layeron.Contracts;
using Layeron.Contracts.UI;
using Layeron.Localization;
using Layeron.Plugin;

namespace Layeron.App.Controls;

/// <summary>
/// One orthogonal slice view wired to real volume data: 16-bit gray with a piecewise mapping
/// curve, physical vs pixel-equal rendering, shared crosshair, and pan/zoom/page interactions.
/// </summary>
public sealed class SliceViewControl : FrameworkElement
{
    private readonly SliceViewerState _state;
    private readonly SliceOrientation _orientation;
    private readonly InputBindingService _inputBindings;
    private readonly WindowInputStateTracker? _inputState;
    private readonly ISettingsSection<ViewSettings>? _viewSettings;
    private readonly IMaskService? _masks;
    private readonly SliceToolHost? _toolHost;
    private readonly IPluginLog? _log;
    private bool _toolDragActive;
    private MouseButton _toolDragButton;
    private int _lastBitmapVersion;
    private int _lastVisualVersion;
    private readonly Dictionary<long, (IMask Mask, Big3DBitMap Bitmap)> _maskBitmaps = [];
    private readonly Dictionary<long, IMask> _pendingMaskLoads = [];
    private IReadOnlyList<IMask> _masksSnapshot = Array.Empty<IMask>();
    private readonly ulong[] _maskBlockWords = new ulong[Big3DBitMap.BlockWordCount];
    private bool _disposed;

    private const int DefaultMaskColorArgb = unchecked((int)0x66FF0000);

    private int _bitmapWidth;
    private int _bitmapHeight;

    private const int TileEdge = 512;

    private sealed class ImageTile
    {
        public required int X0 { get; init; }
        public required int Y0 { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public WriteableBitmap? Bitmap { get; set; }
        public IImage? Image { get; set; }
    }

    private readonly record struct PlaneRect(int X0, int Y0, int X1, int Y1);

    private readonly List<ImageTile> _tiles = [];
    private uint[]? _framePixels;
    private uint[]? _localContentPixels;
    private PlaneRect? _pendingContentDirtyRect;
    private bool _contentRefreshPending;
    private long _contentGeneration;

    private readonly SliceViewViewport _viewport = new();
    private Point _mousePosition;
    private string? _dragActionId;
    private MouseButton? _dragButton;
    private ModifierKeys _currentModifiers;
    private bool _pointerInside;
    private Point _lastPanPoint;
    private double _scaleX = 1.0;
    private double _scaleY = 1.0;
    private Rect _imageRect;
    private ReadonlyBig3DArray? _renderedVolume;
    private int _renderedSlice = -1;
    private bool _renderedCurveMode;
    private DisplayCurve? _renderedCurve;
    private uint[]? _basePixels;
    private byte[]? _byteSliceScratch;
    private ushort[]? _ushortSliceScratch;
    private ReadonlyBig3DArray? _baseVolume;
    private int _baseSlice = -1;
    private bool _baseCurveMode;
    private DisplayCurve? _baseCurve;
    private uint[]? _maskedPixels;
    private bool _maskedPixelsDirty = true;
    private byte[]? _intensityLut;
    private double _intensityLutMax;
    private bool _intensityLutCurveMode;
    private DisplayCurve? _intensityLutCurve;
    private CancellationTokenSource? _contentRefreshCts;
    private bool _lastPhysicalMode;
    private ReadonlyBig3DArray? _lastVolume;
    private VolumeMetadata? _lastMetadata;
    private string? _describeCacheText;
    private string? _describeNoVolumeCache;
    private LocalizationService? _describeCacheLocalization;
    private ReadonlyBig3DArray? _describeCacheVolume;
    private int _describeCacheSlice;
    private int _describeCacheDimension;
    private double _describeCacheZoom;

    public SliceViewControl(
        SliceViewerState state,
        SliceOrientation orientation,
        InputBindingService inputBindings,
        WindowInputStateTracker? inputState = null,
        ISettingsSection<ViewSettings>? viewSettings = null,
        IMaskService? masks = null,
        SliceToolHost? toolHost = null,
        IPluginLog? log = null)
    {
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _orientation = orientation;
        _inputBindings = inputBindings ?? throw new ArgumentNullException(nameof(inputBindings));
        _inputState = inputState;
        _viewSettings = viewSettings;
        _masks = masks;
        _toolHost = toolHost;
        _log = log;
        Focusable = true;
        _lastPhysicalMode = _state.PhysicalMode;
        _lastVolume = _state.Volume;
        _lastMetadata = _state.Metadata;

        _state.Changed += OnStateChanged;
        _inputBindings.Changed += OnBindingsChanged;
        if (_inputState is not null)
            _inputState.Changed += OnInputStateChanged;
        if (_viewSettings is not null)
            _viewSettings.Changed += OnViewSettingsChanged;
        if (_masks is not null)
        {
            _masks.Changed += OnMasksChanged;
            _masks.ContentChanged += OnMaskContentChanged;
            SyncMasks();
        }
        if (_toolHost is not null)
        {
            _toolHost.VisualChanged += OnToolVisualChanged;
            _toolHost.ActiveToolChanged += OnToolChanged;
            _toolHost.OptionsChanged += OnToolOptionsChanged;
            var slice = _state.HasVolume ? _state.PlaneSlice(_orientation) : 0;
            _lastBitmapVersion = _toolHost.GetBitmapVersion(_orientation, slice);
            _lastVisualVersion = _toolHost.GetVisualVersion(_orientation, slice);
            UpdateCursor();
        }
    }

    public event Action<string>? InfoChanged;

    public SliceOrientation Orientation => _orientation;

    /// <summary>Whether the pointer is currently over this view; used to route key-press interactions.</summary>
    public bool IsPointerInside => _pointerInside;

    /// <summary>
    /// Handles a keyboard interaction (e.g. PageUp / PageDown) for this view. Returns true when the
    /// key matched an action this view implements so the window can consume the event.
    /// </summary>
    public bool TryHandleKeyDown(KeyEventArgs e)
    {
        if (_toolHost is { HasActiveTool: true })
        {
            if (e.Key == Key.Escape)
            {
                _toolHost.HandleKey(SliceToolKey.Escape);
                return true;
            }
            if (e.Key == Key.Enter)
            {
                _toolHost.HandleKey(SliceToolKey.Enter);
                return true;
            }
        }

        if (!_inputBindings.TryMatchKeyPress(SliceInput.Context, e.Key, e.Modifiers, out var match))
            return false;

        if (string.Equals(match.ActionId, SliceInput.PreviousSlice, StringComparison.Ordinal))
        {
            _state.MoveSlice(_orientation, -1);
            return true;
        }

        if (string.Equals(match.ActionId, SliceInput.NextSlice, StringComparison.Ordinal))
        {
            _state.MoveSlice(_orientation, 1);
            return true;
        }

        return false;
    }

    public string Describe()
    {
        var localization = I18n.Current;
        var metadata = _state.Metadata;
        var volume = _state.Volume;
        if (metadata is null || volume is null)
        {
            if (_describeNoVolumeCache is not null &&
                ReferenceEquals(_describeCacheLocalization, localization))
            {
                return _describeNoVolumeCache;
            }
            var noVolume = I18n.T(
                "slice.view.noVolume",
                "{0} | no volume",
                SliceViewerState.OrientationName(_orientation));
            _describeNoVolumeCache = noVolume;
            _describeCacheLocalization = localization;
            return noVolume;
        }

        var slice = _state.PlaneSlice(_orientation);
        var dimension = _state.DimensionOf(_orientation);
        var zoom = _viewport.Zoom;
        if (_describeCacheText is not null &&
            ReferenceEquals(_describeCacheLocalization, localization) &&
            ReferenceEquals(_describeCacheVolume, volume) &&
            _describeCacheSlice == slice &&
            _describeCacheDimension == dimension &&
            _describeCacheZoom == zoom)
        {
            return _describeCacheText;
        }

        var tabName = _orientation switch
        {
            SliceOrientation.Axial => I18n.T("slice.tab.axial", "Axial"),
            SliceOrientation.Coronal => I18n.T("slice.tab.coronal", "Coronal"),
            _ => I18n.T("slice.tab.sagittal", "Sagittal"),
        };
        var text = I18n.T(
            "slice.view.status",
            "{0} {1}/{2} · {3:0.00}x",
            tabName,
            slice + 1,
            dimension,
            zoom);
        _describeCacheText = text;
        _describeCacheLocalization = localization;
        _describeCacheVolume = volume;
        _describeCacheSlice = slice;
        _describeCacheDimension = dimension;
        _describeCacheZoom = zoom;
        return text;
    }

    public void ResetView()
    {
        _viewport.Reset();
        InvalidateVisual();
        InfoChanged?.Invoke(Describe());
    }

    /// <summary>Rebuilds the bitmap and repaints once the control has been attached to a window.</summary>
    public void RefreshView()
    {
        if (BitmapNeedsRebuild())
            RebuildBitmap();
        InvalidateVisual();
        InfoChanged?.Invoke(Describe());
    }

    protected override void OnRender(IGraphicsContext context)
    {
        base.OnRender(context);

        var bounds = Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;

        context.Save();
        try
        {
            // Keep every overlay (including a zoomed/panned image) inside the view region.
            context.SetClip(bounds);
            context.FillRectangle(
                new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height),
                Color.FromRgb(24, 24, 28));

            if (_state.HasVolume && _state.Volume is not null && _state.Metadata is not null)
            {
                var planeWidth = _state.PlaneWidth(_orientation);
                var planeHeight = _state.PlaneHeight(_orientation);
                if (planeWidth > 0 && planeHeight > 0)
                {
                    EnsureBitmap();

                    double spacingX = _state.PhysicalMode ? _state.PlaneSpacingX(_orientation) : 1.0;
                    double spacingY = _state.PhysicalMode ? _state.PlaneSpacingY(_orientation) : 1.0;
                    if (spacingX <= 0) spacingX = 1.0;
                    if (spacingY <= 0) spacingY = 1.0;

                    double physicalW = planeWidth * spacingX;
                    double physicalH = planeHeight * spacingY;
                    // Auto-fit fills the viewport as much as the aspect ratio allows (contain, no
                    // viewport margin): the limiting axis touches the view bounds, so Zoom 1.0 is
                    // the filled-to-window default.
                    double fit = Math.Min(bounds.Width / physicalW, bounds.Height / physicalH);
                    var zoom = _viewport.Zoom;
                    var pan = _viewport.Pan;
                    double screenW = physicalW * fit * zoom;
                    double screenH = physicalH * fit * zoom;

                    _scaleX = screenW / planeWidth;
                    _scaleY = screenH / planeHeight;

                    double x = (bounds.Width - screenW) * 0.5 + pan.X;
                    double y = (bounds.Height - screenH) * 0.5 + pan.Y;
                    _imageRect = new Rect(x, y, screenW, screenH);

                    var drawRect = new Rect(
                        bounds.X + _imageRect.X,
                        bounds.Y + _imageRect.Y,
                        _imageRect.Width,
                        _imageRect.Height);

                    if (_tiles.Count > 0)
                    {
                        // Pixel-exact option: nearest-neighbor sampling avoids blending neighboring
                        // source voxels when the slice is scaled or shown in physical spacing mode.
                        var smooth = _viewSettings?.Value.SmoothInterpolation ?? true;
                        var previousQuality = context.ImageScaleQuality;
                        context.ImageScaleQuality = smooth ? ImageScaleQuality.Normal : ImageScaleQuality.Fast;
                        foreach (var tile in _tiles)
                        {
                            if (tile.Image is not null)
                            {
                                var tileRect = new Rect(
                                    drawRect.X + tile.X0 * _scaleX,
                                    drawRect.Y + tile.Y0 * _scaleY,
                                    tile.Width * _scaleX,
                                    tile.Height * _scaleY);
                                context.DrawImage(tile.Image, tileRect);
                            }
                        }
                        context.ImageScaleQuality = previousQuality;
                    }

                    context.DrawRectangle(drawRect, Color.FromArgb(140, 255, 255, 255), 1);

                    double crossX = bounds.X + _imageRect.X + (_state.PlaneCrosshairX(_orientation) + 0.5) * _scaleX;
                    double crossY = bounds.Y + _imageRect.Y + (_state.PlaneCrosshairY(_orientation) + 0.5) * _scaleY;
                    var crossColor = Color.FromArgb(230, 255, 220, 80);
                    if (crossX >= drawRect.X && crossX <= drawRect.Right)
                        context.DrawLine(new Point(crossX, drawRect.Y), new Point(crossX, drawRect.Bottom), crossColor, 1);
                    if (crossY >= drawRect.Y && crossY <= drawRect.Bottom)
                        context.DrawLine(new Point(drawRect.X, crossY), new Point(drawRect.Right, crossY), crossColor, 1);

                    DrawToolOverlay(context, bounds);
                    DrawBrushRangePreview(context, bounds);
                }
            }

            // Inner highlight edge; each view carries its own color so the three planes stay distinguishable.
            if (bounds.Width > 2 && bounds.Height > 2)
            {
                var highlight = new Rect(bounds.X + 1, bounds.Y + 1, bounds.Width - 2, bounds.Height - 2);
                var outline = _orientation switch
                {
                    SliceOrientation.Axial => Color.FromRgb(86, 156, 255),
                    SliceOrientation.Coronal => Color.FromRgb(255, 167, 38),
                    _ => Color.FromRgb(102, 187, 106),
                };
                context.DrawRectangle(highlight, outline, 2);
            }
        }
        finally
        {
            context.Restore();
        }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (e.Handled)
            return;

        _currentModifiers = e.Modifiers;
        var action = ResolveAction(InteractionTrigger.Wheel);
        if (string.Equals(action, SliceInput.Zoom, StringComparison.Ordinal))
        {
            double factor = Math.Exp(e.Delta.Y * 0.15);
            var pos = e.GetPosition(this);
            _viewport.ZoomAt(factor, pos, RenderSize.Width, RenderSize.Height);
            e.Handled = true;
        }
        else if (string.Equals(action, SliceInput.Step, StringComparison.Ordinal))
        {
            int delta = e.Delta.Y > 0 ? -1 : 1;
            _state.MoveSlice(_orientation, delta);
            e.Handled = true;
        }
        else
        {
            return;
        }

        InvalidateVisual();
        InfoChanged?.Invoke(Describe());
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Handled)
            return;

        _currentModifiers = e.Modifiers;
        _mousePosition = e.GetPosition(this);
        _pointerInside = true;
        Focus();

        var trigger = e.Button switch
        {
            MouseButton.Left => InteractionTrigger.LeftButton,
            MouseButton.Right => InteractionTrigger.RightButton,
            MouseButton.Middle => InteractionTrigger.MiddleButton,
            _ => (InteractionTrigger?)null,
        };

        if (trigger is null)
            return;

        var action = ResolveAction(trigger.Value);
        if (action is null && e.Button == MouseButton.Left && _toolHost is { HasActiveTool: true })
            action = SliceInput.Pan;

        // An active tool owns the left button unless the pan modifier is held; right click is used
        // by the magnetic lasso while it has a pending chain, otherwise it remains crosshair.
        var panHeld = _inputState?.HeldKeys.Contains(Key.Space) == true;
        if (_toolHost is { HasActiveTool: true } && e.Button == MouseButton.Left && !panHeld &&
            ScreenToPlane(_mousePosition, out var toolU, out var toolV))
        {
            _toolDragActive = true;
            _toolDragButton = e.Button;
            if (FindVisualRoot() is Window toolWindow)
                toolWindow.CaptureMouse(this, OnMouseCaptureLost);
            _toolHost.HandlePointer(
                _orientation,
                SlicePointerPhase.Press,
                toolU,
                toolV,
                SliceToolHost.ModifiersOf(e.Modifiers),
                e.ClickCount);
            e.Handled = true;
            InvalidateVisual();
            return;
        }

        if (_toolHost is { HasActiveTool: true, WantsSecondaryPress: true } && e.Button == MouseButton.Right &&
            ScreenToPlane(_mousePosition, out var secondaryU, out var secondaryV))
        {
            _toolHost.HandlePointer(
                _orientation,
                SlicePointerPhase.SecondaryPress,
                secondaryU,
                secondaryV,
                SliceToolHost.ModifiersOf(e.Modifiers),
                e.ClickCount);
            e.Handled = true;
            InvalidateVisual();
            return;
        }

        if (action is null)
            return;

        if (string.Equals(action, SliceInput.Crosshair, StringComparison.Ordinal))
        {
            if (ScreenToPlane(_mousePosition, out float u, out float v))
            {
                _state.SetPlaneCrosshair(_orientation, (int)Math.Round(u), (int)Math.Round(v));
                InfoChanged?.Invoke(Describe());
            }

            e.Handled = true;
            InvalidateVisual();
            return;
        }

        if (!string.Equals(action, SliceInput.Pan, StringComparison.Ordinal))
            return;

        // Pointer capture is exclusive for the whole drag so the resolved pan action stays locked
        // until release.
        _dragActionId = action;
        _dragButton = e.Button;
        _lastPanPoint = _mousePosition;

        if (FindVisualRoot() is Window window)
            window.CaptureMouse(this, OnMouseCaptureLost);

        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _currentModifiers = e.Modifiers;
        _mousePosition = e.GetPosition(this);
        _pointerInside = true;
        UpdateCursor();

        if (_toolDragActive && _toolHost is not null)
        {
            if (ScreenToPlaneClamped(_mousePosition, out var u, out var v))
            {
                _toolHost.HandlePointer(
                    _orientation,
                    SlicePointerPhase.Move,
                    u,
                    v,
                    SliceToolHost.ModifiersOf(e.Modifiers),
                    0);
            }
            // Direct mask tools already scheduled an async content refresh; avoid painting the
            // stale slice once here and again when the refreshed tiles arrive.
            if (!_contentRefreshPending)
                InvalidateVisual();
            return;
        }

        var needsInvalidate = false;
        if (string.Equals(_dragActionId, SliceInput.Pan, StringComparison.Ordinal))
        {
            var pos = _mousePosition;
            if (pos.X != _lastPanPoint.X || pos.Y != _lastPanPoint.Y)
            {
                _viewport.PanBy(pos.X - _lastPanPoint.X, pos.Y - _lastPanPoint.Y);
                _lastPanPoint = pos;
                needsInvalidate = true;
            }
        }
        else if (_toolHost is { HasActiveTool: true } && _dragActionId is null)
        {
            if (ScreenToPlane(_mousePosition, out var hoverU, out var hoverV))
            {
                _toolHost.HandlePointer(
                    _orientation,
                    SlicePointerPhase.Hover,
                    hoverU,
                    hoverV,
                    SliceToolHost.ModifiersOf(e.Modifiers),
                    0);
            }
            // Active tools render pointer-dependent feedback (disc radius ring, hover overlays), so
            // keep repainting while a tool is active even when the router did not emit a host event.
            needsInvalidate = true;
        }

        if (needsInvalidate)
            InvalidateVisual();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        _currentModifiers = e.Modifiers;

        if (_toolDragActive && _toolDragButton == e.Button && _toolHost is not null)
        {
            if (ScreenToPlaneClamped(_mousePosition, out var u, out var v))
            {
                _toolHost.HandlePointer(
                    _orientation,
                    SlicePointerPhase.Release,
                    u,
                    v,
                    SliceToolHost.ModifiersOf(e.Modifiers),
                    e.ClickCount);
            }
            _toolDragActive = false;
        }

        if (_dragButton is { } dragButton && e.Button == dragButton)
            EndDrag();

        if (IsMouseCaptured && FindVisualRoot() is Window window)
            window.ReleaseMouseCapture();

        InvalidateVisual();
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        _pointerInside = true;
        _currentModifiers = e.Modifiers;
        _mousePosition = e.GetPosition(this);
        UpdateCursor();
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _pointerInside = false;
        UpdateCursor();
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && _inputBindings.IsHoldKeyUsed(SliceInput.Context, e.Key))
            e.Handled = true;
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (_inputBindings.IsHoldKeyUsed(SliceInput.Context, e.Key))
            e.Handled = true;
    }

    private void OnMouseCaptureLost()
    {
        if (_toolDragActive)
        {
            _toolDragActive = false;
            _toolHost?.HandleKey(SliceToolKey.Escape);
        }
        EndDrag();
        InvalidateVisual();
    }

    private void EndDrag()
    {
        if (_dragActionId is null && _dragButton is null)
            return;

        _dragActionId = null;
        _dragButton = null;
    }

    private string? ResolveAction(InteractionTrigger trigger)
    {
        var heldKeys = _inputState?.HeldKeys ?? Array.Empty<Key>();
        return _inputBindings.TryMatchInteraction(
            SliceInput.Context,
            trigger,
            _currentModifiers,
            heldKeys,
            out var match)
            ? match.ActionId
            : null;
    }

    private void OnBindingsChanged() => InvalidateVisual();

    private void OnInputStateChanged()
    {
        if (_inputState is not null)
            _currentModifiers = _inputState.Modifiers;
        InvalidateVisual();
    }

    private void OnViewSettingsChanged(object? sender, EventArgs e) => InvalidateVisual();

    protected override void OnDispose()
    {
        _disposed = true;
        _state.Changed -= OnStateChanged;
        _inputBindings.Changed -= OnBindingsChanged;
        if (_inputState is not null)
            _inputState.Changed -= OnInputStateChanged;
        if (_viewSettings is not null)
            _viewSettings.Changed -= OnViewSettingsChanged;
        if (_masks is not null)
        {
            _masks.Changed -= OnMasksChanged;
            _masks.ContentChanged -= OnMaskContentChanged;
        }
        if (_toolHost is not null)
        {
            _toolHost.VisualChanged -= OnToolVisualChanged;
            _toolHost.ActiveToolChanged -= OnToolChanged;
            _toolHost.OptionsChanged -= OnToolOptionsChanged;
        }
        _maskBitmaps.Clear();
        _pendingMaskLoads.Clear();
        _masksSnapshot = Array.Empty<IMask>();
        _describeCacheText = null;
        _describeNoVolumeCache = null;
        _basePixels = null;
        _byteSliceScratch = null;
        _ushortSliceScratch = null;
        _baseVolume = null;
        _maskedPixels = null;
        _intensityLut = null;
        _intensityLutCurve = null;
        _contentRefreshCts?.Cancel();
        _contentRefreshCts?.Dispose();
        _contentRefreshCts = null;

        _dragActionId = null;
        _dragButton = null;

        base.OnDispose();
        DisposeTiles();
        _framePixels = null;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (!_state.HasVolume)
            return;

        // Window, dock-layout and splitter resizes all reach here. While the view has not been
        // zoomed past the fit limit it follows the available area as a fitted (contain) view;
        // a zoomed-in view keeps its zoom and pan.
        if (_viewport.TryAutoFit())
            InfoChanged?.Invoke(Describe());
        UpdateCursor();
        InvalidateVisual();
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        var volumeChanged =
            !ReferenceEquals(_lastVolume, _state.Volume) ||
            !Equals(_lastMetadata, _state.Metadata);
        var physicalModeChanged = _lastPhysicalMode != _state.PhysicalMode;
        _lastVolume = _state.Volume;
        _lastMetadata = _state.Metadata;
        _lastPhysicalMode = _state.PhysicalMode;

        if (_state.HasVolume)
        {
            if (volumeChanged)
            {
                // A newly loaded volume is shown fitted regardless of how the previous one was zoomed.
                _viewport.Reset();
            }
            else if (physicalModeChanged)
            {
                // Switching between physical and pixel-equal rendering changes the fit aspect ratio.
                // Keep a zoomed-in inspection view; otherwise re-fit so the image stays complete.
                _viewport.TryAutoFit();
            }
        }

        if (BitmapNeedsRebuild())
            RebuildBitmap();
        UpdateCursor();
        InvalidateVisual();
        InfoChanged?.Invoke(Describe());
    }

    private bool BitmapNeedsRebuild()
    {
        if (_state.Volume is null || _state.Metadata is null)
            return true;
        if (_tiles.Count == 0 ||
            _bitmapWidth != _state.PlaneWidth(_orientation) ||
            _bitmapHeight != _state.PlaneHeight(_orientation))
        {
            return true;
        }

        return !ReferenceEquals(_renderedVolume, _state.Volume) ||
               _renderedSlice != _state.PlaneSlice(_orientation) ||
               _renderedCurveMode != _state.CurveMode ||
               !ReferenceEquals(_renderedCurve, _state.Curve);
    }

    private bool ScreenToPlane(Point screenPos, out float u, out float v)
    {
        u = 0;
        v = 0;
        if (_imageRect.Width <= 0 || _imageRect.Height <= 0 || _scaleX <= 1e-6 || _scaleY <= 1e-6)
            return false;

        // Pixel centers sit at integer plane coordinates, so remove the half-pixel offset used when
        // drawing the crosshair.
        double fu = (screenPos.X - _imageRect.X) / _scaleX - 0.5;
        double fv = (screenPos.Y - _imageRect.Y) / _scaleY - 0.5;
        var width = _state.PlaneWidth(_orientation);
        var height = _state.PlaneHeight(_orientation);
        if (fu < -0.5 || fv < -0.5 || fu > width - 0.5 || fv > height - 0.5)
            return false;

        u = (float)fu;
        v = (float)fv;
        return true;
    }

    private bool ScreenToPlaneClamped(Point screenPos, out float u, out float v)
    {
        u = 0;
        v = 0;
        if (_imageRect.Width <= 0 || _imageRect.Height <= 0 || _scaleX <= 1e-6 || _scaleY <= 1e-6)
            return false;
        var width = _state.PlaneWidth(_orientation);
        var height = _state.PlaneHeight(_orientation);
        double fu = (screenPos.X - _imageRect.X) / _scaleX - 0.5;
        double fv = (screenPos.Y - _imageRect.Y) / _scaleY - 0.5;
        u = (float)Math.Clamp(fu, -0.5, width - 0.5);
        v = (float)Math.Clamp(fv, -0.5, height - 0.5);
        return true;
    }

    private void OnToolVisualChanged(object? sender, EventArgs e) => PostToUi(() =>
    {
        if (_toolHost is null)
        {
            InvalidateVisual();
            return;
        }

        var slice = _state.HasVolume ? _state.PlaneSlice(_orientation) : 0;
        var bitmapVersion = _toolHost.GetBitmapVersion(_orientation, slice);
        var visualVersion = _toolHost.GetVisualVersion(_orientation, slice);
        if (bitmapVersion != _lastBitmapVersion)
        {
            _lastVisualVersion = visualVersion;
            RebuildAndPaint();
        }
        else if (visualVersion != _lastVisualVersion)
        {
            _lastVisualVersion = visualVersion;
            InvalidateVisual();
        }
    });

    private void OnToolChanged(object? sender, EventArgs e)
    {
        UpdateCursor();
        InvalidateVisual();
    }

    /// <summary>
    /// Disc tools draw their own pixel-accurate range ring, so over the image the OS pointer is
    /// hidden and replaced by that ring instead of showing both.
    /// </summary>
    private void UpdateCursor()
    {
        if (_toolHost is null || !_toolHost.HasActiveTool)
        {
            Cursor = null;
            return;
        }

        if (_toolHost.ActiveTool?.Descriptor.Cursor == SliceCursor.Disc &&
            _pointerInside &&
            ScreenToPlane(_mousePosition, out _, out _))
        {
            Cursor = CursorType.None;
            return;
        }

        Cursor = CursorType.Cross;
    }

    private void OnToolOptionsChanged(object? sender, EventArgs e) => PostToUi(InvalidateVisual);

    private void DrawBrushRangePreview(IGraphicsContext context, Rect bounds)
    {
        if (_toolHost?.ActiveTool?.Descriptor is not { Cursor: SliceCursor.Disc, CursorRadiusOption: { } radiusOption } ||
            !_pointerInside ||
            !ScreenToPlane(_mousePosition, out _, out _))
        {
            return;
        }

        var radius = _toolHost.GetNumber(radiusOption);
        if (radius <= 0 || _scaleX <= 0 || _scaleY <= 0)
            return;

        var centerX = bounds.X + _mousePosition.X;
        var centerY = bounds.Y + _mousePosition.Y;
        var rx = radius * _scaleX;
        var ry = radius * _scaleY;
        var rect = new Rect(centerX - rx, centerY - ry, rx * 2, ry * 2);
        context.FillEllipse(rect, Color.FromArgb(24, 255, 255, 255));
        context.DrawEllipse(rect, Color.FromArgb(225, 255, 255, 255), 1.5);
    }

    private void DrawToolOverlay(IGraphicsContext context, Rect bounds)
    {
        if (_toolHost is null || _state.Volume is null || _imageRect.Width <= 0)
            return;

        var slice = _state.PlaneSlice(_orientation);
        Point ToScreen(SlicePoint point) => new(
            bounds.X + _imageRect.X + (point.U + 0.5) * _scaleX,
            bounds.Y + _imageRect.Y + (point.V + 0.5) * _scaleY);

        var overlay = _toolHost.GetOverlay(_orientation, slice);
        if (overlay is not null)
        {
            if (overlay.Path is { Count: > 1 } path)
            {
                for (var i = 1; i < path.Count; i++)
                    context.DrawLine(ToScreen(path[i - 1]), ToScreen(path[i]), Color.FromArgb(235, 235, 235, 235), 1.5);
            }
            if (overlay.Points is { Count: > 0 } points)
            {
                foreach (var point in points)
                {
                    var p = ToScreen(point);
                    context.FillRectangle(new Rect(p.X - 3, p.Y - 3, 6, 6), Color.FromArgb(240, 235, 235, 235));
                }
            }
        }

        foreach (var marker in _toolHost.GetSeedMarkers(_orientation, slice))
        {
            var p = ToScreen(marker.Point);
            var color = Color.FromArgb(255, 255, 214, 64);
            context.DrawLine(new Point(p.X - 6, p.Y), new Point(p.X + 6, p.Y), color, 2);
            context.DrawLine(new Point(p.X, p.Y - 6), new Point(p.X, p.Y + 6), color, 2);

            var label = marker.Number.ToString();
            var layout = GetMarkerLabelLayout(context, label);
            var width = layout.MeasuredSize.Width;
            var height = layout.MeasuredSize.Height;
            var box = new Rect(p.X + 7, p.Y - height - 4, width + 4, height + 1);
            context.FillRectangle(box, Color.FromArgb(175, 0, 0, 0));
            var options = new TextDrawOptions(color, Owner: this);
            context.Text.Draw(layout, new Point(box.X + 2, box.Y), in options);
        }
    }

    private ITextLayout GetMarkerLabelLayout(IGraphicsContext context, string text)
    {
        var request = new TextLayoutRequest
        {
            Text = text.AsMemory(),
            Dpi = GetDpi(),
            Paragraph = new TextParagraphStyle
            {
                Wrapping = TextWrapping.NoWrap,
                Alignment = TextAlignment.Left,
            },
            DefaultStyle = new TextRunStyle(ThemeManager.DefaultMetrics.FontFamily, 10),
        };
        return GetGraphicsFactory().TextEngine.GetOrCreateLayout(
            request,
            TextLayoutCachePolicy.Owner,
            this);
    }

    private void EnsureBitmap()
    {
        if (_state.Volume is null || _state.Metadata is null)
            return;

        var width = _state.PlaneWidth(_orientation);
        var height = _state.PlaneHeight(_orientation);
        if (width <= 0 || height <= 0)
            return;

        if (_tiles.Count > 0 && _bitmapWidth == width && _bitmapHeight == height)
            return;

        DisposeTiles();
        for (var y0 = 0; y0 < height; y0 += TileEdge)
        for (var x0 = 0; x0 < width; x0 += TileEdge)
        {
            var tileWidth = Math.Min(TileEdge, width - x0);
            var tileHeight = Math.Min(TileEdge, height - y0);
            var tileBitmap = new WriteableBitmap(tileWidth, tileHeight, clear: false, hasAlpha: false);
            var tileImage = GetGraphicsFactory().CreateImageView(tileBitmap);
            _tiles.Add(new ImageTile
            {
                X0 = x0,
                Y0 = y0,
                Width = tileWidth,
                Height = tileHeight,
                Bitmap = tileBitmap,
                Image = tileImage,
            });
        }

        _bitmapWidth = width;
        _bitmapHeight = height;
        _basePixels = null;
        _byteSliceScratch = null;
        _ushortSliceScratch = null;
        _baseVolume = null;
        _maskedPixels = null;
        _framePixels = null;
        _maskedPixelsDirty = true;
        _pendingContentDirtyRect = null;
        if (BitmapNeedsRebuild())
            RebuildBitmap();
    }

    private void DisposeTiles()
    {
        foreach (var tile in _tiles)
        {
            tile.Image?.Dispose();
            tile.Image = null;
            tile.Bitmap?.Dispose();
            tile.Bitmap = null;
        }
        _tiles.Clear();
    }

    private void RebuildBitmap()
    {
        CancelContentRefresh();
        if (_state.Volume is null || _state.Metadata is null || _tiles.Count == 0)
            return;

        var width = _bitmapWidth;
        var height = _bitmapHeight;
        if (width <= 0 || height <= 0)
            return;

        var volume = _state.Volume;
        var slice = _state.PlaneSlice(_orientation);
        var pixelCount = width * height;
        var baseDirty =
            _basePixels is null ||
            _basePixels.Length != pixelCount ||
            !ReferenceEquals(_baseVolume, volume) ||
            _baseSlice != slice ||
            _baseCurveMode != _state.CurveMode ||
            !ReferenceEquals(_baseCurve, _state.Curve);
        if (_basePixels is null || _basePixels.Length != pixelCount)
            _basePixels = new uint[pixelCount];
        if (baseDirty)
        {
            // RenderBasePixels overwrites every pixel of the plane, so the existing _basePixels
            // buffer is reused across slice/curve changes instead of allocating a new one.
            RenderBasePixels(_basePixels, volume, slice, width, height);
            _baseVolume = volume;
            _baseSlice = slice;
            _baseCurveMode = _state.CurveMode;
            _baseCurve = _state.Curve;
            _maskedPixelsDirty = true;
        }

        // Masks change only on commit/undo/metadata events, not on every brush preview move. Keep
        // the base + mask composite cached and reuse it while a stroke preview is being dragged.
        if (_maskedPixels is null || _maskedPixels.Length != pixelCount)
        {
            _maskedPixels = new uint[pixelCount];
            _maskedPixelsDirty = true;
        }
        if (_maskedPixelsDirty)
        {
            _basePixels.AsSpan(0, pixelCount).CopyTo(_maskedPixels);
            RenderMaskOverlays(_maskedPixels, width, height, slice);
            _maskedPixelsDirty = false;
        }

        if (_framePixels is null || _framePixels.Length != pixelCount)
            _framePixels = new uint[pixelCount];
        _maskedPixels.AsSpan(0, pixelCount).CopyTo(_framePixels);
        RenderToolPreviews(_framePixels, width, height, slice);
        WriteAllTiles(_framePixels, width, height);
        _pendingContentDirtyRect = null;

        _renderedVolume = volume;
        _renderedSlice = slice;
        _renderedCurveMode = _state.CurveMode;
        _renderedCurve = _state.Curve;
        if (_toolHost is not null)
        {
            _lastBitmapVersion = _toolHost.GetBitmapVersion(_orientation, slice);
            _lastVisualVersion = _toolHost.GetVisualVersion(_orientation, slice);
        }
    }

    private void WriteAllTiles(uint[] pixels, int width, int height)
    {
        foreach (var tile in _tiles)
            WriteTile(tile, pixels, width);
    }

    private void WriteContentTiles(uint[] pixels, int width, int height, PlaneRect? dirtyRect)
    {
        if (dirtyRect is not { } rect)
        {
            WriteAllTiles(pixels, width, height);
            return;
        }

        var x0 = Math.Clamp(rect.X0, 0, width);
        var y0 = Math.Clamp(rect.Y0, 0, height);
        var x1 = Math.Clamp(rect.X1, 0, width);
        var y1 = Math.Clamp(rect.Y1, 0, height);
        if (x0 >= x1 || y0 >= y1)
            return;

        foreach (var tile in _tiles)
        {
            var tx1 = tile.X0 + tile.Width;
            var ty1 = tile.Y0 + tile.Height;
            if (x1 <= tile.X0 || x0 >= tx1 || y1 <= tile.Y0 || y0 >= ty1)
                continue;
            WriteTile(tile, pixels, width);
        }
    }

    private static void WriteTile(ImageTile tile, uint[] pixels, int sourceWidth)
    {
        if (tile.Bitmap is null)
            return;
        using var ctx = tile.Bitmap.LockForWrite();
        var destination = ctx.PixelsUInt32;
        for (var row = 0; row < tile.Height; row++)
        {
            var source = pixels.AsSpan((tile.Y0 + row) * sourceWidth + tile.X0, tile.Width);
            source.CopyTo(destination.Slice(row * tile.Width, tile.Width));
        }
    }

    private void RenderBasePixels(uint[] target, ReadonlyBig3DArray volume, int slice, int width, int height)
    {
        Span<uint> pixels = target;
        var pixelCount = width * height;
        switch (volume)
        {
            case ReadonlyBig3DArray<byte> v8:
            {
                if (_byteSliceScratch is null || _byteSliceScratch.Length != pixelCount)
                    _byteSliceScratch = new byte[pixelCount];
                var scratch = _byteSliceScratch.AsSpan(0, pixelCount);
                switch (_orientation)
                {
                    case SliceOrientation.Axial:
                        v8.CopyXYSlice(slice, scratch);
                        break;
                    case SliceOrientation.Coronal:
                        v8.CopyXZSlice(slice, scratch);
                        break;
                    default:
                        v8.CopyYZSlice(slice, scratch);
                        break;
                }
                RenderPlane(scratch, 255.0, pixels, width, height);
                break;
            }
            case ReadonlyBig3DArray<ushort> v16:
            {
                if (_ushortSliceScratch is null || _ushortSliceScratch.Length != pixelCount)
                    _ushortSliceScratch = new ushort[pixelCount];
                var scratch = _ushortSliceScratch.AsSpan(0, pixelCount);
                switch (_orientation)
                {
                    case SliceOrientation.Axial:
                        v16.CopyXYSlice(slice, scratch);
                        break;
                    case SliceOrientation.Coronal:
                        v16.CopyXZSlice(slice, scratch);
                        break;
                    default:
                        v16.CopyYZSlice(slice, scratch);
                        break;
                }
                RenderPlane(scratch, 65535.0, pixels, width, height);
                break;
            }
        }
    }

    private void OnMasksChanged(object? sender, EventArgs e) => PostToUi(SyncMasks);

    private void OnMaskContentChanged(object? sender, MaskContentChangedEventArgs e) => PostToUi(() =>
    {
        if (!ContentChangeAffectsView(e, out var dirtyRect))
            return;

        AccumulatePendingContentDirtyRect(dirtyRect);
        if (dirtyRect is not null &&
            !_contentRefreshPending &&
            CanUseLocalContentUpdate() &&
            _pendingContentDirtyRect is { } pending &&
            (long)(pending.X1 - pending.X0) * (pending.Y1 - pending.Y0) <= _bitmapWidth * _bitmapHeight / 4)
        {
            ApplyLocalContentUpdate(pending);
            return;
        }

        ScheduleMaskContentRefresh();
    });

    private bool CanUseLocalContentUpdate()
    {
        if (_tiles.Count == 0 || _bitmapWidth <= 0 || _bitmapHeight <= 0)
            return false;
        if (_state.Volume is null || _state.Metadata is null)
            return false;
        if (_maskedPixelsDirty && _basePixels is null)
            return false;

        var width = _bitmapWidth;
        var height = _bitmapHeight;
        var slice = _state.PlaneSlice(_orientation);
        var baseDirty =
            _basePixels is null ||
            _basePixels.Length != width * height ||
            !ReferenceEquals(_baseVolume, _state.Volume) ||
            _baseSlice != slice ||
            _baseCurveMode != _state.CurveMode ||
            !ReferenceEquals(_baseCurve, _state.Curve);
        if (baseDirty)
            return false;

        if (_toolHost is not null)
        {
            if (_toolHost.ExternalPreviews.Count > 0)
                return false;
            if (_toolHost.GetSlicePreviews(_orientation, slice).Count > 0)
                return false;
            if (_toolHost.GetOverlay(_orientation, slice)?.Region is not null)
                return false;
        }

        return true;
    }

    private void ApplyLocalContentUpdate(PlaneRect rect)
    {
        if (_disposed || _masks is null || _state.Volume is null || _basePixels is null || _tiles.Count == 0)
            return;

        // A local write supersedes any in-flight background refresh; cancel it and bump the content
        // generation so a late frame from an older refresh can never overwrite these fresh tiles.
        CancelContentRefresh();

        var width = _bitmapWidth;
        var height = _bitmapHeight;
        var x0 = Math.Clamp(rect.X0, 0, width);
        var y0 = Math.Clamp(rect.Y0, 0, height);
        var x1 = Math.Clamp(rect.X1, 0, width);
        var y1 = Math.Clamp(rect.Y1, 0, height);
        _pendingContentDirtyRect = null;
        if (x0 >= x1 || y0 >= y1)
            return;

        var rectWidth = x1 - x0;
        var rectHeight = y1 - y0;
        var needed = rectWidth * rectHeight;
        if (_localContentPixels is null || _localContentPixels.Length < needed)
            _localContentPixels = new uint[needed];

        var volume = _state.Volume;
        var slice = _state.PlaneSlice(_orientation);
        var basePixels = _basePixels;
        var localPixels = _localContentPixels;
        var layers = CollectVisibleMaskLayers(volume);
        var orientation = _orientation;

        for (var v = y0; v < y1; v++)
        {
            var planeRow = v * width;
            var localRow = (v - y0) * rectWidth;
            for (var u = x0; u < x1; u++)
            {
                var color = basePixels[planeRow + u];
                foreach (var layer in layers)
                {
                    if (GetMaskVoxel(layer.Bitmap, orientation, slice, u, v))
                        color = BlendColor(color, layer.Red, layer.Green, layer.Blue, layer.Alpha);
                }
                localPixels[localRow + (u - x0)] = color;
            }
        }

        WriteLocalContentTiles(localPixels, width, x0, y0, rectWidth, rectHeight);
        _maskedPixelsDirty = true;
        _contentRefreshPending = false;
        if (_toolHost is not null)
        {
            _lastBitmapVersion = _toolHost.GetBitmapVersion(_orientation, slice);
            _lastVisualVersion = _toolHost.GetVisualVersion(_orientation, slice);
        }
        InvalidateVisual();
    }

    private readonly record struct MaskLayerView(
        Big3DBitMap Bitmap,
        uint Red,
        uint Green,
        uint Blue,
        uint Alpha);

    private List<MaskLayerView> CollectVisibleMaskLayers(ReadonlyBig3DArray volume)
    {
        var layers = new List<MaskLayerView>();
        if (_masks is null)
            return layers;
        foreach (var mask in _masks.Masks)
        {
            if (!mask.IsVisible)
                continue;
            if (!_maskBitmaps.TryGetValue(mask.Id, out var cached) || !ReferenceEquals(cached.Mask, mask))
                continue;
            var bitmap = cached.Bitmap;
            if (!bitmap.MatchesDimensions(volume.X, volume.Y, volume.Z))
                continue;
            var argb = mask.ColorArgb ?? DefaultMaskColorArgb;
            var alpha = (uint)((argb >> 24) & 0xFF);
            if (alpha == 0)
                continue;
            layers.Add(new MaskLayerView(
                bitmap,
                (uint)((argb >> 16) & 0xFF),
                (uint)((argb >> 8) & 0xFF),
                (uint)(argb & 0xFF),
                alpha));
        }
        return layers;
    }

    private static bool GetMaskVoxel(
        Big3DBitMap bitmap,
        SliceOrientation orientation,
        int slice,
        int u,
        int v) =>
        orientation switch
        {
            SliceOrientation.Axial => bitmap[u, v, slice],
            SliceOrientation.Coronal => bitmap[u, slice, v],
            _ => bitmap[slice, u, v],
        };

    private void WriteLocalContentTiles(
        uint[] localPixels,
        int planeWidth,
        int x0,
        int y0,
        int rectWidth,
        int rectHeight)
    {
        var x1 = x0 + rectWidth;
        var y1 = y0 + rectHeight;
        foreach (var tile in _tiles)
        {
            var tx0 = Math.Max(x0, tile.X0);
            var ty0 = Math.Max(y0, tile.Y0);
            var tx1 = Math.Min(x1, tile.X0 + tile.Width);
            var ty1 = Math.Min(y1, tile.Y0 + tile.Height);
            if (tx0 >= tx1 || ty0 >= ty1 || tile.Bitmap is null)
                continue;

            using var ctx = tile.Bitmap.LockForWrite();
            var destination = ctx.PixelsUInt32;
            for (var v = ty0; v < ty1; v++)
            {
                var sourceOffset = (v - y0) * rectWidth + (tx0 - x0);
                var destinationOffset = (v - tile.Y0) * tile.Width + (tx0 - tile.X0);
                localPixels.AsSpan(sourceOffset, tx1 - tx0)
                    .CopyTo(destination.Slice(destinationOffset, tx1 - tx0));
            }
            ctx.AddDirtyRect(tx0 - tile.X0, ty0 - tile.Y0, tx1 - tx0, ty1 - ty0);
        }
    }

    private void AccumulatePendingContentDirtyRect(PlaneRect? dirtyRect)
    {
        var width = _bitmapWidth;
        var height = _bitmapHeight;
        if (width <= 0 || height <= 0)
            return;

        var full = new PlaneRect(0, 0, width, height);
        PlaneRect next;
        if (dirtyRect is { } rect)
        {
            next = new PlaneRect(
                Math.Clamp(rect.X0, 0, width),
                Math.Clamp(rect.Y0, 0, height),
                Math.Clamp(rect.X1, 0, width),
                Math.Clamp(rect.Y1, 0, height));
        }
        else
        {
            next = full;
        }

        if (_pendingContentDirtyRect is not { } existing)
        {
            _pendingContentDirtyRect = next;
            return;
        }

        _pendingContentDirtyRect = new PlaneRect(
            Math.Min(existing.X0, next.X0),
            Math.Min(existing.Y0, next.Y0),
            Math.Max(existing.X1, next.X1),
            Math.Max(existing.Y1, next.Y1));
    }

    private bool ContentChangeAffectsView(MaskContentChangedEventArgs e, out PlaneRect? dirtyRect)
    {
        dirtyRect = null;
        if (_masks is not null)
        {
            var mask = _masks.Masks.FirstOrDefault(m => m.Id == e.MaskId);
            if (mask is not null && !mask.IsVisible)
                return false;
        }

        if (e.Bounds is not { } bounds)
            return true;
        var slice = _state.HasVolume ? _state.PlaneSlice(_orientation) : 0;
        bool intersects = _orientation switch
        {
            SliceOrientation.Axial => slice >= bounds.MinZ && slice <= bounds.MaxZ,
            SliceOrientation.Coronal => slice >= bounds.MinY && slice <= bounds.MaxY,
            _ => slice >= bounds.MinX && slice <= bounds.MaxX,
        };
        if (!intersects)
            return false;

        dirtyRect = _orientation switch
        {
            SliceOrientation.Axial => new PlaneRect(bounds.MinX, bounds.MinY, bounds.MaxX + 1, bounds.MaxY + 1),
            SliceOrientation.Coronal => new PlaneRect(bounds.MinX, bounds.MinZ, bounds.MaxX + 1, bounds.MaxZ + 1),
            _ => new PlaneRect(bounds.MinY, bounds.MinZ, bounds.MaxY + 1, bounds.MaxZ + 1),
        };
        return true;
    }

    private void CancelContentRefresh()
    {
        _contentRefreshCts?.Cancel();
        _contentRefreshCts = null;
        _contentRefreshPending = false;
        _contentGeneration++;
    }

    private sealed record BlendLayerSnapshot(
        bool[,] Region,
        uint Red,
        uint Green,
        uint Blue,
        uint Alpha,
        SlicePreviewBounds? Bounds);

    /// <summary>
    /// V1-style live mask refresh: snapshot the slice data on the UI thread, compose the next
    /// frame on the thread pool, and apply only the latest non-cancelled result. Rapid brush moves
    /// cancel older refreshes instead of rebuilding all views synchronously on every pointer move.
    /// </summary>
    private void ScheduleMaskContentRefresh()
    {
        if (_disposed || _masks is null || _state.Volume is null || _state.Metadata is null || _tiles.Count == 0)
            return;

        var width = _bitmapWidth;
        var height = _bitmapHeight;
        if (width <= 0 || height <= 0)
            return;

        var volume = _state.Volume;
        var slice = _state.PlaneSlice(_orientation);
        var pixelCount = width * height;
        var baseDirty =
            _basePixels is null ||
            _basePixels.Length != pixelCount ||
            !ReferenceEquals(_baseVolume, volume) ||
            _baseSlice != slice ||
            _baseCurveMode != _state.CurveMode ||
            !ReferenceEquals(_baseCurve, _state.Curve);
        if (baseDirty ||
            width != _state.PlaneWidth(_orientation) ||
            height != _state.PlaneHeight(_orientation))
        {
            RebuildAndPaint();
            return;
        }

        _maskedPixelsDirty = true;
        var basePixels = _basePixels!;
        // Snapshot live mask/overlay slices before leaving the UI thread: direct mask writes happen
        // on the UI thread and Big3DBitMap is not thread-safe against concurrent readers.
        var layers = SnapshotBlendLayers(volume, slice);

        _contentRefreshCts?.Cancel();
        var cts = new CancellationTokenSource();
        _contentRefreshCts = cts;
        _contentRefreshPending = true;
        var ct = cts.Token;
        var generation = ++_contentGeneration;

        Task.Run(() => BuildContentPixels(basePixels, width, height, layers, ct), ct)
            .ContinueWith(
                task =>
                {
                    if (task.IsCanceled || task.IsFaulted)
                        return;
                    PostToUi(() => ApplyContentPixels(task.Result, ct, volume, slice, width, height, generation));
                },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion,
                TaskScheduler.Default);
    }

    private List<BlendLayerSnapshot> SnapshotBlendLayers(ReadonlyBig3DArray volume, int slice)
    {
        var layers = new List<BlendLayerSnapshot>();
        if (_masks is not null)
        {
            foreach (var mask in _masksSnapshot)
            {
                if (!mask.IsVisible)
                    continue;
                if (!_maskBitmaps.TryGetValue(mask.Id, out var cached) || !ReferenceEquals(cached.Mask, mask))
                    continue;

                var bitmap = cached.Bitmap;
                if (!bitmap.MatchesDimensions(volume.X, volume.Y, volume.Z))
                    continue;

                var argb = mask.ColorArgb ?? DefaultMaskColorArgb;
                var alpha = (uint)((argb >> 24) & 0xFF);
                if (alpha == 0)
                    continue;

                layers.Add(new BlendLayerSnapshot(
                    ExtractMaskSlice(bitmap, _orientation, slice),
                    (uint)((argb >> 16) & 0xFF),
                    (uint)((argb >> 8) & 0xFF),
                    (uint)(argb & 0xFF),
                    alpha,
                    null));
            }
        }

        if (_toolHost is not null)
        {
            foreach (var (bitmap, colorArgb) in _toolHost.ExternalPreviews)
            {
                if (!bitmap.MatchesDimensions(volume.X, volume.Y, volume.Z))
                    continue;
                var alpha = (uint)((colorArgb >> 24) & 0xFF);
                if (alpha == 0)
                    continue;
                layers.Add(new BlendLayerSnapshot(
                    ExtractMaskSlice(bitmap, _orientation, slice),
                    (uint)((colorArgb >> 16) & 0xFF),
                    (uint)((colorArgb >> 8) & 0xFF),
                    (uint)(colorArgb & 0xFF),
                    alpha,
                    null));
            }

            foreach (var preview in _toolHost.GetSlicePreviews(_orientation, slice))
            {
                var colorArgb = preview.ColorArgb;
                var alpha = (uint)((colorArgb >> 24) & 0xFF);
                if (alpha == 0)
                    continue;
                layers.Add(new BlendLayerSnapshot(
                    preview.Region,
                    (uint)((colorArgb >> 16) & 0xFF),
                    (uint)((colorArgb >> 8) & 0xFF),
                    (uint)(colorArgb & 0xFF),
                    alpha,
                    preview.Bounds));
            }

            if (_toolHost.GetOverlay(_orientation, slice)?.Region is { } region)
            {
                var colorArgb = _toolHost.NextMaskColor;
                layers.Add(new BlendLayerSnapshot(
                    region,
                    (uint)((colorArgb >> 16) & 0xFF),
                    (uint)((colorArgb >> 8) & 0xFF),
                    (uint)(colorArgb & 0xFF),
                    (uint)((colorArgb >> 24) & 0xFF),
                    null));
            }
        }

        return layers;
    }

    private static bool[,] ExtractMaskSlice(Big3DBitMap bitmap, SliceOrientation orientation, int slice) =>
        orientation switch
        {
            SliceOrientation.Axial => bitmap.GetXYSlice(slice),
            SliceOrientation.Coronal => bitmap.GetXZSlice(slice),
            _ => bitmap.GetYZSlice(slice),
        };

    private static uint[] BuildContentPixels(
        uint[] basePixels,
        int width,
        int height,
        List<BlendLayerSnapshot> layers,
        CancellationToken cancellationToken)
    {
        var pixelCount = width * height;
        var result = new uint[pixelCount];
        basePixels.AsSpan(0, pixelCount).CopyTo(result);
        foreach (var layer in layers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BlendRegion(
                result,
                width,
                height,
                layer.Region,
                layer.Red,
                layer.Green,
                layer.Blue,
                layer.Alpha,
                layer.Bounds,
                cancellationToken);
        }
        return result;
    }

    private void ApplyContentPixels(
        uint[] pixels,
        CancellationToken cancellationToken,
        ReadonlyBig3DArray volume,
        int slice,
        int width,
        int height,
        long generation)
    {
        if (_disposed || cancellationToken.IsCancellationRequested || _tiles.Count == 0)
            return;
        if (generation != _contentGeneration)
            return;
        if (_bitmapWidth != width || _bitmapHeight != height)
            return;
        if (_state.Volume is null || !ReferenceEquals(_state.Volume, volume) || _state.PlaneSlice(_orientation) != slice)
            return;

        WriteContentTiles(pixels, width, height, _pendingContentDirtyRect);
        _pendingContentDirtyRect = null;
        _contentRefreshPending = false;
        _contentRefreshCts = null;

        _renderedVolume = volume;
        _renderedSlice = slice;
        _renderedCurveMode = _state.CurveMode;
        _renderedCurve = _state.Curve;
        if (_toolHost is not null)
        {
            _lastBitmapVersion = _toolHost.GetBitmapVersion(_orientation, slice);
            _lastVisualVersion = _toolHost.GetVisualVersion(_orientation, slice);
        }
        _maskedPixelsDirty = true;
        InvalidateVisual();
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

        dispatcher.BeginInvoke(() =>
        {
            if (!_disposed)
                action();
        });
    }

    private void SyncMasks()
    {
        if (_disposed || _masks is null)
            return;

        _maskedPixelsDirty = true;
        var masks = _masksSnapshot = _masks.Masks;
        foreach (var id in _maskBitmaps.Keys.ToArray())
        {
            if (!masks.Any(mask => mask.Id == id && ReferenceEquals(mask, _maskBitmaps[id].Mask)))
                _maskBitmaps.Remove(id);
        }

        foreach (var id in _pendingMaskLoads.Keys.ToArray())
        {
            if (!masks.Any(mask => mask.Id == id && ReferenceEquals(mask, _pendingMaskLoads[id])))
                _pendingMaskLoads.Remove(id);
        }

        foreach (var mask in masks)
        {
            if (!mask.IsVisible)
                continue;
            if (_maskBitmaps.TryGetValue(mask.Id, out var cached) && ReferenceEquals(cached.Mask, mask))
                continue;
            if (_pendingMaskLoads.TryGetValue(mask.Id, out var pending) && ReferenceEquals(pending, mask))
                continue;

            _pendingMaskLoads[mask.Id] = mask;
            BeginMaskLoad(mask);
        }

        RebuildAndPaint();
    }

    private async void BeginMaskLoad(IMask mask)
    {
        try
        {
            var bitmap = await mask.EnsureLoadedAsync().ConfigureAwait(false);
            PostToUi(() => CompleteMaskLoad(mask, bitmap));
        }
        catch (Exception ex)
        {
            _log?.Error($"Failed to load mask {mask.Id} ('{mask.Name}'): {ex.Message}", ex);
            PostToUi(() => AbandonMaskLoad(mask));
        }
    }

    private void CompleteMaskLoad(IMask mask, Big3DBitMap bitmap)
    {
        if (_disposed || _masks is null)
            return;
        if (_pendingMaskLoads.TryGetValue(mask.Id, out var pending) && ReferenceEquals(pending, mask))
            _pendingMaskLoads.Remove(mask.Id);

        var current = _masks.Masks.FirstOrDefault(candidate => candidate.Id == mask.Id);
        if (!ReferenceEquals(current, mask))
            return;

        _maskBitmaps[mask.Id] = (mask, bitmap);
        _maskedPixelsDirty = true;
        RebuildAndPaint();
    }

    private void AbandonMaskLoad(IMask mask)
    {
        if (_pendingMaskLoads.TryGetValue(mask.Id, out var pending) && ReferenceEquals(pending, mask))
            _pendingMaskLoads.Remove(mask.Id);
    }

    private void RebuildAndPaint()
    {
        if (_disposed)
            return;

        if (_tiles.Count > 0 &&
            _state.Volume is not null &&
            _state.Metadata is not null &&
            _bitmapWidth == _state.PlaneWidth(_orientation) &&
            _bitmapHeight == _state.PlaneHeight(_orientation))
        {
            RebuildBitmap();
        }

        InvalidateVisual();
    }

    private void RenderMaskOverlays(Span<uint> pixels, int width, int height, int slice)
    {
        if (_masks is null || _state.Volume is null)
            return;

        var volume = _state.Volume;
        foreach (var mask in _masksSnapshot)
        {
            if (!mask.IsVisible)
                continue;
            if (!_maskBitmaps.TryGetValue(mask.Id, out var cached) || !ReferenceEquals(cached.Mask, mask))
                continue;

            var bitmap = cached.Bitmap;
            if (!bitmap.MatchesDimensions(volume.X, volume.Y, volume.Z))
                continue;

            var argb = mask.ColorArgb ?? DefaultMaskColorArgb;
            var alpha = (uint)((argb >> 24) & 0xFF);
            if (alpha == 0)
                continue;

            var red = (uint)((argb >> 16) & 0xFF);
            var green = (uint)((argb >> 8) & 0xFF);
            var blue = (uint)(argb & 0xFF);
            BlendMaskSlice(pixels, width, height, bitmap, slice, red, green, blue, alpha);
        }
    }

    private void RenderToolPreviews(Span<uint> pixels, int width, int height, int slice)
    {
        if (_toolHost is null || _state.Volume is null)
            return;
        var volume = _state.Volume;
        foreach (var (bitmap, colorArgb) in _toolHost.ExternalPreviews)
        {
            if (!bitmap.MatchesDimensions(volume.X, volume.Y, volume.Z))
                continue;
            var alpha = (uint)((colorArgb >> 24) & 0xFF);
            if (alpha == 0)
                continue;
            BlendMaskSlice(
                pixels, width, height, bitmap, slice,
                (uint)((colorArgb >> 16) & 0xFF),
                (uint)((colorArgb >> 8) & 0xFF),
                (uint)(colorArgb & 0xFF),
                alpha);
        }

        foreach (var preview in _toolHost.GetSlicePreviews(_orientation, slice))
        {
            var colorArgb = preview.ColorArgb;
            var alpha = (uint)((colorArgb >> 24) & 0xFF);
            if (alpha == 0)
                continue;
            BlendRegion(
                pixels, width, height, preview.Region,
                (uint)((colorArgb >> 16) & 0xFF),
                (uint)((colorArgb >> 8) & 0xFF),
                (uint)(colorArgb & 0xFF),
                alpha,
                preview.Bounds);
        }

        var overlay = _toolHost.GetOverlay(_orientation, slice);
        if (overlay?.Region is { } region)
        {
            var colorArgb = _toolHost.NextMaskColor;
            BlendRegion(
                pixels, width, height, region,
                (uint)((colorArgb >> 16) & 0xFF),
                (uint)((colorArgb >> 8) & 0xFF),
                (uint)(colorArgb & 0xFF),
                (uint)((colorArgb >> 24) & 0xFF));
        }
    }

    private static void BlendRegion(
        Span<uint> pixels,
        int width,
        int height,
        bool[,] region,
        uint red,
        uint green,
        uint blue,
        uint alpha,
        SlicePreviewBounds? bounds = null,
        CancellationToken cancellationToken = default)
    {
        if (region.GetLength(0) != height || region.GetLength(1) != width)
            return;

        var x0 = 0;
        var y0 = 0;
        var x1 = width - 1;
        var y1 = height - 1;
        if (bounds is { } b)
        {
            x0 = Math.Clamp(b.X0, 0, width - 1);
            y0 = Math.Clamp(b.Y0, 0, height - 1);
            x1 = Math.Clamp(b.X1, 0, width - 1);
            y1 = Math.Clamp(b.Y1, 0, height - 1);
            if (x0 > x1 || y0 > y1)
                return;
        }

        var cancellable = cancellationToken.CanBeCanceled;
        for (var y = y0; y <= y1; y++)
        {
            if (cancellable && (y & 15) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            for (var x = x0; x <= x1; x++)
            {
                if (region[y, x])
                    BlendPixel(pixels, y * width + x, red, green, blue, alpha);
            }
        }
    }

    private void BlendMaskSlice(
        Span<uint> pixels,
        int width,
        int height,
        Big3DBitMap bitmap,
        int slice,
        uint red,
        uint green,
        uint blue,
        uint alpha)
    {
        const int edge = Big3DBitMap.BlockEdge;

        switch (_orientation)
        {
            case SliceOrientation.Axial:
            {
                var bz = slice / edge;
                var lz = slice - bz * edge;
                for (var by = 0; by < bitmap.BlocksY; by++)
                {
                    var y0 = by * edge;
                    var rows = Math.Min(edge, bitmap.SizeY - y0);
                    for (var bx = 0; bx < bitmap.BlocksX; bx++)
                    {
                        var x0 = bx * edge;
                        var cols = Math.Min(edge, bitmap.SizeX - x0);
                        var occupation = bitmap.GetBlockOccupation(bx, by, bz);
                        if (occupation == Big3DBitMap.BlockOccupation.Empty)
                            continue;

                        if (occupation == Big3DBitMap.BlockOccupation.Full)
                        {
                            for (var ly = 0; ly < rows; ly++)
                            {
                                var row = (y0 + ly) * width + x0;
                                for (var lx = 0; lx < cols; lx++)
                                    BlendPixel(pixels, row + lx, red, green, blue, alpha);
                            }
                            continue;
                        }

                        bitmap.CopyBlockPacked(bx, by, bz, _maskBlockWords);
                        for (var ly = 0; ly < rows; ly++)
                        {
                            var word = _maskBlockWords[(lz << 6) | ly];
                            var row = (y0 + ly) * width + x0;
                            while (word != 0)
                            {
                                var lx = System.Numerics.BitOperations.TrailingZeroCount(word);
                                if (lx < cols)
                                    BlendPixel(pixels, row + lx, red, green, blue, alpha);
                                word &= word - 1;
                            }
                        }
                    }
                }
                break;
            }
            case SliceOrientation.Coronal:
            {
                var by = slice / edge;
                var ly = slice - by * edge;
                for (var bz = 0; bz < bitmap.BlocksZ; bz++)
                {
                    var z0 = bz * edge;
                    var rows = Math.Min(edge, bitmap.SizeZ - z0);
                    for (var bx = 0; bx < bitmap.BlocksX; bx++)
                    {
                        var x0 = bx * edge;
                        var cols = Math.Min(edge, bitmap.SizeX - x0);
                        var occupation = bitmap.GetBlockOccupation(bx, by, bz);
                        if (occupation == Big3DBitMap.BlockOccupation.Empty)
                            continue;

                        if (occupation == Big3DBitMap.BlockOccupation.Full)
                        {
                            for (var lz = 0; lz < rows; lz++)
                            {
                                var row = (z0 + lz) * width + x0;
                                for (var lx = 0; lx < cols; lx++)
                                    BlendPixel(pixels, row + lx, red, green, blue, alpha);
                            }
                            continue;
                        }

                        bitmap.CopyBlockPacked(bx, by, bz, _maskBlockWords);
                        for (var lz = 0; lz < rows; lz++)
                        {
                            var word = _maskBlockWords[(lz << 6) | ly];
                            var row = (z0 + lz) * width + x0;
                            while (word != 0)
                            {
                                var lx = System.Numerics.BitOperations.TrailingZeroCount(word);
                                if (lx < cols)
                                    BlendPixel(pixels, row + lx, red, green, blue, alpha);
                                word &= word - 1;
                            }
                        }
                    }
                }
                break;
            }
            default:
            {
                var bx = slice / edge;
                var lx = slice - bx * edge;
                for (var bz = 0; bz < bitmap.BlocksZ; bz++)
                {
                    var z0 = bz * edge;
                    var rows = Math.Min(edge, bitmap.SizeZ - z0);
                    for (var by = 0; by < bitmap.BlocksY; by++)
                    {
                        var y0 = by * edge;
                        var cols = Math.Min(edge, bitmap.SizeY - y0);
                        var occupation = bitmap.GetBlockOccupation(bx, by, bz);
                        if (occupation == Big3DBitMap.BlockOccupation.Empty)
                            continue;

                        if (occupation == Big3DBitMap.BlockOccupation.Full)
                        {
                            for (var lz = 0; lz < rows; lz++)
                            {
                                var row = (z0 + lz) * width + y0;
                                for (var ly = 0; ly < cols; ly++)
                                    BlendPixel(pixels, row + ly, red, green, blue, alpha);
                            }
                            continue;
                        }

                        bitmap.CopyBlockPacked(bx, by, bz, _maskBlockWords);
                        for (var lz = 0; lz < rows; lz++)
                        {
                            var wordBase = lz << 6;
                            var row = (z0 + lz) * width + y0;
                            for (var ly = 0; ly < cols; ly++)
                            {
                                if (((_maskBlockWords[wordBase | ly] >> lx) & 1UL) != 0)
                                    BlendPixel(pixels, row + ly, red, green, blue, alpha);
                            }
                        }
                    }
                }
                break;
            }
        }
    }

    private static void BlendPixel(
        Span<uint> pixels,
        int index,
        uint red,
        uint green,
        uint blue,
        uint alpha) =>
        pixels[index] = BlendColor(pixels[index], red, green, blue, alpha);

    private static uint BlendColor(
        uint destination,
        uint red,
        uint green,
        uint blue,
        uint alpha)
    {
        if (alpha >= 255)
            return 0xFF000000u | (red << 16) | (green << 8) | blue;

        var inverse = 255u - alpha;
        var destinationRed = (destination >> 16) & 0xFFu;
        var destinationGreen = (destination >> 8) & 0xFFu;
        var destinationBlue = destination & 0xFFu;
        var outRed = (red * alpha + destinationRed * inverse + 127u) / 255u;
        var outGreen = (green * alpha + destinationGreen * inverse + 127u) / 255u;
        var outBlue = (blue * alpha + destinationBlue * inverse + 127u) / 255u;
        return 0xFF000000u | (outRed << 16) | (outGreen << 8) | outBlue;
    }

    private byte[] GetIntensityLookupTable(double maxValue)
    {
        var curve = _state.Curve;
        var useCurve = _state.CurveMode;
        if (_intensityLut is { } cached &&
            _intensityLutMax == maxValue &&
            _intensityLutCurveMode == useCurve &&
            ReferenceEquals(_intensityLutCurve, curve))
        {
            return cached;
        }

        // The voxel value domain is fixed by the element type (byte = 256 entries, ushort = 65536),
        // so every raw value maps directly regardless of block layout or sparse value ranges.
        var size = maxValue <= 255.0 ? 256 : 65536;
        var table = new byte[size];
        for (var i = 0; i < size; i++)
        {
            double t = i / maxValue;
            double mapped = useCurve ? curve.Evaluate(t) : t;
            table[i] = (byte)(int)Math.Round(Math.Clamp(mapped, 0.0, 1.0) * 255.0);
        }

        _intensityLut = table;
        _intensityLutMax = maxValue;
        _intensityLutCurveMode = useCurve;
        _intensityLutCurve = curve;
        return table;
    }

    private void RenderPlane<T>(ReadOnlySpan<T> plane, double maxValue, Span<uint> pixels, int width, int height)
        where T : unmanaged, System.Numerics.INumber<T>
    {
        var lookup = GetIntensityLookupTable(maxValue);
        var pixelCount = width * height;

        // plane is row-major with width = width and height = height, so the linear layout matches pixels.
        for (var i = 0; i < pixelCount; i++)
        {
            var gray = lookup[int.CreateChecked(plane[i])];
            pixels[i] = 0xFF000000u | ((uint)gray << 16) | ((uint)gray << 8) | gray;
        }
    }
}
