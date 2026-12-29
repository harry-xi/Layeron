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
    private bool _toolDragActive;
    private MouseButton _toolDragButton;
    private int _lastBitmapVersion;
    private readonly Dictionary<long, (IMask Mask, Big3DBitMap Bitmap)> _maskBitmaps = [];
    private readonly Dictionary<long, IMask> _pendingMaskLoads = [];
    private readonly ulong[] _maskBlockWords = new ulong[Big3DBitMap.BlockWordCount];
    private bool _disposed;

    private const int DefaultMaskColorArgb = unchecked((int)0x66FF0000);

    private WriteableBitmap? _bitmap;
    private IImage? _image;
    private int _bitmapWidth;
    private int _bitmapHeight;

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
    private ReadonlyBig3DArray? _baseVolume;
    private int _baseSlice = -1;
    private bool _baseCurveMode;
    private DisplayCurve? _baseCurve;
    private bool _lastPhysicalMode;
    private ReadonlyBig3DArray? _lastVolume;
    private VolumeMetadata? _lastMetadata;

    public SliceViewControl(
        SliceViewerState state,
        SliceOrientation orientation,
        InputBindingService inputBindings,
        WindowInputStateTracker? inputState = null,
        ISettingsSection<ViewSettings>? viewSettings = null,
        IMaskService? masks = null,
        SliceToolHost? toolHost = null)
    {
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _orientation = orientation;
        _inputBindings = inputBindings ?? throw new ArgumentNullException(nameof(inputBindings));
        _inputState = inputState;
        _viewSettings = viewSettings;
        _masks = masks;
        _toolHost = toolHost;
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
            SyncMasks();
        }
        if (_toolHost is not null)
        {
            _toolHost.VisualChanged += OnToolVisualChanged;
            _toolHost.ActiveToolChanged += OnToolChanged;
            _toolHost.OptionsChanged += OnToolOptionsChanged;
            _lastBitmapVersion = _toolHost.BitmapVersion;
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
        var metadata = _state.Metadata;
        if (metadata is null || _state.Volume is null)
            return I18n.T(
                "slice.view.noVolume",
                "{0} | no volume",
                SliceViewerState.OrientationName(_orientation));

        var tabName = _orientation switch
        {
            SliceOrientation.Axial => I18n.T("slice.tab.axial", "Axial"),
            SliceOrientation.Coronal => I18n.T("slice.tab.coronal", "Coronal"),
            _ => I18n.T("slice.tab.sagittal", "Sagittal"),
        };
        return I18n.T(
            "slice.view.status",
            "{0} {1}/{2} · {3:0.00}x",
            tabName,
            _state.PlaneSlice(_orientation) + 1,
            _state.DimensionOf(_orientation),
            _viewport.Zoom);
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

                    if (_image is not null)
                    {
                        // Pixel-exact option: nearest-neighbor sampling avoids blending neighboring
                        // source voxels when the slice is scaled or shown in physical spacing mode.
                        var smooth = _viewSettings?.Value.SmoothInterpolation ?? true;
                        var previousQuality = context.ImageScaleQuality;
                        context.ImageScaleQuality = smooth ? ImageScaleQuality.Normal : ImageScaleQuality.Fast;
                        context.DrawImage(_image, drawRect);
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
            InvalidateVisual();
            return;
        }

        if (string.Equals(_dragActionId, SliceInput.Pan, StringComparison.Ordinal))
        {
            var pos = _mousePosition;
            _viewport.PanBy(pos.X - _lastPanPoint.X, pos.Y - _lastPanPoint.Y);
            _lastPanPoint = pos;
        }
        else if (_toolHost is { HasActiveTool: true } && _dragActionId is null &&
                 ScreenToPlane(_mousePosition, out var hoverU, out var hoverV))
        {
            _toolHost.HandlePointer(
                _orientation,
                SlicePointerPhase.Hover,
                hoverU,
                hoverV,
                SliceToolHost.ModifiersOf(e.Modifiers),
                0);
        }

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

        if (FindVisualRoot() is Window window)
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
            _masks.Changed -= OnMasksChanged;
        if (_toolHost is not null)
        {
            _toolHost.VisualChanged -= OnToolVisualChanged;
            _toolHost.ActiveToolChanged -= OnToolChanged;
            _toolHost.OptionsChanged -= OnToolOptionsChanged;
        }
        _maskBitmaps.Clear();
        _pendingMaskLoads.Clear();
        _basePixels = null;
        _baseVolume = null;

        _dragActionId = null;
        _dragButton = null;

        base.OnDispose();
        _image?.Dispose();
        _image = null;
        _bitmap?.Dispose();
        _bitmap = null;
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
        if (_bitmap is null ||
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
        if (_toolHost is not null && _toolHost.BitmapVersion != _lastBitmapVersion)
            RebuildAndPaint();
        else
            InvalidateVisual();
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

        if (_bitmap is not null && _bitmapWidth == width && _bitmapHeight == height)
            return;

        _image?.Dispose();
        _bitmap?.Dispose();
        _bitmap = new WriteableBitmap(width, height, clear: false, hasAlpha: false);
        _bitmapWidth = width;
        _bitmapHeight = height;
        _basePixels = null;
        _baseVolume = null;
        _image = GetGraphicsFactory().CreateImageView(_bitmap);
        if (BitmapNeedsRebuild())
            RebuildBitmap();
    }

    private void RebuildBitmap()
    {
        if (_state.Volume is null || _state.Metadata is null || _bitmap is null)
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
        if (baseDirty)
        {
            _basePixels = new uint[pixelCount];
            RenderBasePixels(_basePixels, volume, slice, width, height);
            _baseVolume = volume;
            _baseSlice = slice;
            _baseCurveMode = _state.CurveMode;
            _baseCurve = _state.Curve;
        }

        using var ctx = _bitmap.LockForWrite();
        Span<uint> pixels = ctx.PixelsUInt32;
        // Mask/brush updates reuse the cached grayscale slice instead of evaluating the display
        // curve for every pixel on every pointer move.
        _basePixels.AsSpan(0, pixelCount).CopyTo(pixels);

        RenderMaskOverlays(pixels, width, height, slice);
        RenderToolPreviews(pixels, width, height, slice);

        _renderedVolume = volume;
        _renderedSlice = slice;
        _renderedCurveMode = _state.CurveMode;
        _renderedCurve = _state.Curve;
        if (_toolHost is not null)
            _lastBitmapVersion = _toolHost.BitmapVersion;
    }

    private void RenderBasePixels(uint[] target, ReadonlyBig3DArray volume, int slice, int width, int height)
    {
        Span<uint> pixels = target;
        switch (volume)
        {
            case ReadonlyBig3DArray<byte> v8:
                switch (_orientation)
                {
                    case SliceOrientation.Axial:
                        RenderPlane(v8.GetXYSlice(slice), 255.0, pixels, width, height);
                        break;
                    case SliceOrientation.Coronal:
                        RenderPlane(v8.GetXZSlice(slice), 255.0, pixels, width, height);
                        break;
                    default:
                        RenderPlane(v8.GetYZSlice(slice), 255.0, pixels, width, height);
                        break;
                }
                break;
            case ReadonlyBig3DArray<ushort> v16:
                switch (_orientation)
                {
                    case SliceOrientation.Axial:
                        RenderPlane(v16.GetXYSlice(slice), 65535.0, pixels, width, height);
                        break;
                    case SliceOrientation.Coronal:
                        RenderPlane(v16.GetXZSlice(slice), 65535.0, pixels, width, height);
                        break;
                    default:
                        RenderPlane(v16.GetYZSlice(slice), 65535.0, pixels, width, height);
                        break;
                }
                break;
        }
    }

    private void OnMasksChanged(object? sender, EventArgs e) => PostToUi(SyncMasks);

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

        var masks = _masks.Masks;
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
        catch
        {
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

        if (_bitmap is not null &&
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
                alpha);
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
        uint alpha)
    {
        if (region.GetLength(0) != height || region.GetLength(1) != width)
            return;
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            if (region[y, x])
                BlendPixel(pixels, y * width + x, red, green, blue, alpha);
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
        uint alpha)
    {
        if (alpha >= 255)
        {
            pixels[index] = 0xFF000000u | (red << 16) | (green << 8) | blue;
            return;
        }

        var destination = pixels[index];
        var inverse = 255u - alpha;
        var destinationRed = (destination >> 16) & 0xFFu;
        var destinationGreen = (destination >> 8) & 0xFFu;
        var destinationBlue = destination & 0xFFu;
        var outRed = (red * alpha + destinationRed * inverse + 127u) / 255u;
        var outGreen = (green * alpha + destinationGreen * inverse + 127u) / 255u;
        var outBlue = (blue * alpha + destinationBlue * inverse + 127u) / 255u;
        pixels[index] = 0xFF000000u | (outRed << 16) | (outGreen << 8) | outBlue;
    }

    private void RenderPlane<T>(T[,] plane, double maxValue, Span<uint> pixels, int width, int height)
        where T : unmanaged, System.Numerics.INumber<T>
    {
        var curve = _state.Curve;
        var useCurve = _state.CurveMode;

        for (var v = 0; v < height; v++)
        {
            var row = v * width;
            for (var u = 0; u < width; u++)
            {
                double raw = double.CreateChecked(plane[v, u]);
                double t = raw / maxValue;
                double mapped = useCurve ? curve.Evaluate(t) : t;
                var gray = (int)Math.Round(Math.Clamp(mapped, 0.0, 1.0) * 255.0);
                pixels[row + u] = 0xFF000000u | ((uint)gray << 16) | ((uint)gray << 8) | (uint)gray;
            }
        }
    }
}
