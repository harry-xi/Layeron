using Layeron.App.Tools.Geometry;
using Layeron.Core.Masks;
using Layeron.Localization;

namespace Layeron.App.Tools.Editing;

internal abstract class DiscStampTool : ISliceTool
{
    protected const string OptionRadius = "radius";
    protected const string OptionDepth = "depth";
    private const string PreviewOwner = "brushstroke";

    private ISliceToolContext? _context;
    private BrushStrokeWriter? _writer;
    private readonly Dictionary<int, bool[,]> _previewRegions = new();
    private SlicePlane _plane;
    private int _sliceIndex;
    private double _radius;
    private int _depth;
    private int _previewColor;
    private bool _previewHasPixels;
    private bool _finishing;
    private double _lastU;
    private double _lastV;
    private bool _stroking;

    protected abstract MaskWriteMode Mode { get; }
    public abstract SliceToolDescriptor Descriptor { get; }

    public void Activate(ISliceToolContext context)
    {
        _context = context;
        ResetState();
    }

    public void Deactivate()
    {
        ResetState();
        _context = null;
    }

    public void HandlePointer(in SlicePointerEvent e)
    {
        var context = _context;
        if (context is null)
            return;

        switch (e.Phase)
        {
            case SlicePointerPhase.Press:
                if (!context.CanEdit || _finishing || context.ActiveMaskId is not { } maskId ||
                    !context.TryGetActiveMaskBitmap(out var liveBitmap))
                {
                    return;
                }
                ResetState();
                _plane = e.Plane;
                _sliceIndex = e.Index;
                _radius = context.GetNumber(OptionRadius);
                _depth = (int)context.GetNumber(OptionDepth);
                _previewColor = Mode == MaskWriteMode.Set
                    ? context.ActiveMaskColor
                    : unchecked((int)0x78FFFFFF);
                _writer = new BrushStrokeWriter(
                    maskId,
                    liveBitmap,
                    _plane,
                    _sliceIndex,
                    _radius,
                    _depth,
                    Mode,
                    I18n.T("tools.edit.stroke", "{0} stroke", Descriptor.DisplayName));
                _stroking = true;
                PreparePreview(context);
                _lastU = e.U;
                _lastV = e.V;
                var firstSamples = new List<(double U, double V)> { (e.U, e.V) };
                AddSamples(context, firstSamples);
                _writer.Enqueue(firstSamples);
                PublishPreview(context);
                break;

            case SlicePointerPhase.Move:
                if (!_stroking || _writer is null)
                    return;
                var samples = Raster.InterpolateLine(_lastU, _lastV, e.U, e.V);
                if (samples.Count > 0)
                {
                    AddSamples(context, samples);
                    _writer.Enqueue(samples);
                    PublishPreview(context);
                }
                _lastU = e.U;
                _lastV = e.V;
                break;

            case SlicePointerPhase.Release:
                if (!_stroking)
                    return;
                _stroking = false;
                var writer = _writer;
                _writer = null;
                if (writer is null)
                {
                    ClearPreview(context);
                    return;
                }
                _finishing = true;
                writer.FinishAsync().ContinueWith(
                    task => context.Post(() => CompleteStroke(context, writer, task)),
                    TaskScheduler.Default);
                break;
        }
    }

    public void HandleKey(SliceToolKey key)
    {
        if (key == SliceToolKey.Escape)
            ResetState();
    }

    private void PreparePreview(ISliceToolContext context)
    {
        _previewRegions.Clear();
        var planeU = context.GetPlaneU(_plane);
        var planeV = context.GetPlaneV(_plane);
        var count = context.GetPlaneCount(_plane);
        if (planeU <= 0 || planeV <= 0 || count <= 0)
            return;

        var first = Math.Max(0, _sliceIndex - _depth);
        var last = Math.Min(count - 1, _sliceIndex + _depth);
        for (var slice = first; slice <= last; slice++)
            _previewRegions[slice] = new bool[planeV, planeU];
    }

    private void AddSamples(ISliceToolContext context, IReadOnlyList<(double U, double V)> samples)
    {
        if (_previewRegions.Count == 0 || samples.Count == 0)
            return;
        foreach (var region in _previewRegions.Values)
            RasterizePreview(region, samples, _radius);
        _previewHasPixels = true;
    }

    private static void RasterizePreview(
        bool[,] region,
        IReadOnlyList<(double U, double V)> centers,
        double radius)
    {
        var height = region.GetLength(0);
        var width = region.GetLength(1);
        var r2 = radius * radius;
        const double epsilon = 1e-9;
        foreach (var (u, v) in centers)
        {
            if (!double.IsFinite(u) || !double.IsFinite(v) || !double.IsFinite(radius))
                continue;
            if (radius <= 0)
            {
                var px = (int)Math.Floor(u);
                var py = (int)Math.Floor(v);
                if ((uint)px < (uint)width && (uint)py < (uint)height)
                    region[py, px] = true;
                continue;
            }

            var x0 = Math.Max(0, (int)Math.Ceiling(u - radius - epsilon));
            var x1 = Math.Min(width - 1, (int)Math.Floor(u + radius + epsilon));
            var y0 = Math.Max(0, (int)Math.Ceiling(v - radius - epsilon));
            var y1 = Math.Min(height - 1, (int)Math.Floor(v + radius + epsilon));
            if (x0 > x1 || y0 > y1)
                continue;
            for (var y = y0; y <= y1; y++)
            {
                var dy = y - v;
                var dy2 = dy * dy;
                for (var x = x0; x <= x1; x++)
                {
                    var dx = x - u;
                    if (dx * dx + dy2 <= r2 + epsilon)
                        region[y, x] = true;
                }
            }
        }
    }

    private void PublishPreview(ISliceToolContext context)
    {
        if (!_previewHasPixels || _previewRegions.Count == 0)
        {
            context.SetSlicePreview(PreviewOwner, null);
            return;
        }

        var previews = new List<SlicePreview>(_previewRegions.Count);
        foreach (var (slice, region) in _previewRegions)
            previews.Add(new SlicePreview(_plane, slice, region, _previewColor));
        context.SetSlicePreview(PreviewOwner, previews);
    }

    private void ClearPreview(ISliceToolContext context)
    {
        _previewRegions.Clear();
        _previewHasPixels = false;
        context.SetSlicePreview(PreviewOwner, null);
    }

    private async Task CompleteStrokeAsync(
        ISliceToolContext context,
        BrushStrokeWriter writer,
        Task<MaskBlockEdit?> task)
    {
        try
        {
            if (task.IsFaulted)
            {
                context.SetBusyStatus(I18n.T("tools.status.failed", "操作失败: {0}", task.Exception?.GetBaseException().Message));
                ClearPreview(context);
                return;
            }
            if (task.IsCanceled)
            {
                ClearPreview(context);
                return;
            }

            var edit = task.Result;
            ClearPreview(context);
            if (edit is not null)
                await context.CommitComputedEditAsync(edit).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            context.SetBusyStatus(I18n.T("tools.status.failed", "操作失败: {0}", ex.Message));
        }
        finally
        {
            writer.Dispose();
            _finishing = false;
        }
    }

    private void CompleteStroke(ISliceToolContext context, BrushStrokeWriter writer, Task<MaskBlockEdit?> task) =>
        _ = CompleteStrokeAsync(context, writer, task);

    private void ResetState()
    {
        var context = _context;
        if (_writer is not null)
        {
            _writer.Cancel();
            _writer.Dispose();
            _writer = null;
        }
        _previewRegions.Clear();
        _previewHasPixels = false;
        _stroking = false;
        context?.SetSlicePreview(PreviewOwner, null);
    }
}

internal sealed class BrushTool : DiscStampTool
{
    public static readonly SliceToolDescriptor SharedDescriptor = new()
    {
        Id = "layeron.tools.brush",
        DisplayName = I18n.T("tools.brush.name", "画笔"),
        Description = I18n.T("tools.brush.description", "按住拖动涂画；深度可跨层；Esc 丢弃当前描边"),
        Group = "retouch",
        Order = 10,
        Cursor = SliceCursor.Disc,
        CursorRadiusOption = "radius",
        Options =
        [
            new SliceToolOption { Id = "radius", Label = I18n.T("tools.option.radius", "半径"), Kind = SliceToolOptionKind.Number, Min = 1, Max = 64, Step = 1, NumberDefault = 3 },
            new SliceToolOption { Id = "depth", Label = I18n.T("tools.option.depth", "深度"), Kind = SliceToolOptionKind.Number, Min = 0, Max = 16, Step = 1, NumberDefault = 0 },
        ],
    };

    protected override MaskWriteMode Mode => MaskWriteMode.Set;
    public override SliceToolDescriptor Descriptor => SharedDescriptor;
}

internal sealed class EraserTool : DiscStampTool
{
    public static readonly SliceToolDescriptor SharedDescriptor = new()
    {
        Id = "layeron.tools.eraser",
        DisplayName = I18n.T("tools.eraser.name", "橡皮"),
        Description = I18n.T("tools.eraser.description", "按住拖动擦除；Esc 丢弃当前描边"),
        Group = "retouch",
        Order = 20,
        Cursor = SliceCursor.Disc,
        CursorRadiusOption = "radius",
        Options =
        [
            new SliceToolOption { Id = "radius", Label = I18n.T("tools.option.radius", "半径"), Kind = SliceToolOptionKind.Number, Min = 1, Max = 64, Step = 1, NumberDefault = 3 },
            new SliceToolOption { Id = "depth", Label = I18n.T("tools.option.depth", "深度"), Kind = SliceToolOptionKind.Number, Min = 0, Max = 16, Step = 1, NumberDefault = 0 },
        ],
    };

    protected override MaskWriteMode Mode => MaskWriteMode.Clear;
    public override SliceToolDescriptor Descriptor => SharedDescriptor;
}

internal abstract class RegionToolBase : ISliceTool
{
    protected ISliceToolContext? Context;

    public abstract SliceToolDescriptor Descriptor { get; }
    public virtual bool WantsSecondaryPress => false;

    public void Activate(ISliceToolContext context)
    {
        Context = context;
        ClearPending();
    }

    public void Deactivate()
    {
        ClearPending();
        Context = null;
    }

    public abstract void HandlePointer(in SlicePointerEvent e);
    public abstract void HandleKey(SliceToolKey key);

    protected abstract void ClearPending();

    protected bool CanEdit => Context?.CanEdit ?? false;

    protected void CommitRegion(SlicePlane plane, int index, bool[,] region)
    {
        var context = Context;
        if (context is null)
            return;
        try
        {
            if (!CanEdit || !HasAny(region))
                return;
            if (index < 0 || index >= context.GetPlaneCount(plane))
                return;
            var mode = context.WriteMode;
            using var scope = context.BeginEdit(I18n.T("tools.edit.region", "{0} region", Descriptor.DisplayName));
            scope.Write(plane, index, region, mode);
            context.AutoConnectRegion(scope, plane, index, region, mode);
        }
        finally
        {
            ClearPreview();
        }
    }

    protected void SetPreview(SlicePlane plane, int index, IReadOnlyList<SlicePoint>? path, IReadOnlyList<SlicePoint>? points, bool[,]? region)
    {
        Context?.SetOverlay(new SliceOverlay(path, points, region, plane, index));
    }

    protected void ClearPreview() => Context?.SetOverlay(null);

    protected (int PlaneU, int PlaneV) PlaneSize(SlicePlane plane) =>
        Context is null ? (0, 0) : (Context.GetPlaneU(plane), Context.GetPlaneV(plane));

    protected bool[,] FillPolygon(IReadOnlyList<SlicePoint> vertices, SlicePlane plane)
    {
        var (planeU, planeV) = PlaneSize(plane);
        var points = new (double U, double V)[vertices.Count];
        for (var i = 0; i < vertices.Count; i++)
            points[i] = (vertices[i].U, vertices[i].V);
        return Raster.FillPolygon(points, planeU, planeV);
    }

    private static bool HasAny(bool[,] region)
    {
        for (var y = 0; y < region.GetLength(0); y++)
        for (var x = 0; x < region.GetLength(1); x++)
            if (region[y, x])
                return true;
        return false;
    }
}

internal abstract class BoxRegionTool : RegionToolBase
{
    private SlicePoint _anchor;
    private bool _dragging;

    public override void HandlePointer(in SlicePointerEvent e)
    {
        switch (e.Phase)
        {
            case SlicePointerPhase.Press:
                if (!CanEdit)
                    return;
                _anchor = new SlicePoint(e.U, e.V);
                _dragging = true;
                Preview(e);
                break;
            case SlicePointerPhase.Move:
                if (!_dragging)
                    return;
                Preview(e);
                break;
            case SlicePointerPhase.Release:
                if (!_dragging)
                    return;
                _dragging = false;
                CommitRegion(e.Plane, e.Index, Rasterize(e.Plane, e.U, e.V));
                break;
        }
    }

    public override void HandleKey(SliceToolKey key)
    {
        if (key == SliceToolKey.Escape)
            ClearPending();
    }

    protected override void ClearPending()
    {
        _dragging = false;
        ClearPreview();
    }

    private void Preview(in SlicePointerEvent e) =>
        SetPreview(e.Plane, e.Index, PreviewPath(_anchor, e.U, e.V), null, null);

    private bool[,] Rasterize(SlicePlane plane, double u, double v)
    {
        var (planeU, planeV) = PlaneSize(plane);
        return Rasterize(_anchor.U, _anchor.V, u, v, planeU, planeV);
    }

    protected abstract bool[,] Rasterize(double u0, double v0, double u1, double v1, int planeU, int planeV);

    protected abstract IReadOnlyList<SlicePoint> PreviewPath(SlicePoint anchor, double u, double v);
}

internal sealed class RectangleTool : BoxRegionTool
{
    public static readonly SliceToolDescriptor SharedDescriptor = new()
    {
        Id = "layeron.tools.rectangle",
        DisplayName = I18n.T("tools.rectangle.name", "矩形"),
        Description = I18n.T("tools.rectangle.description", "按住拖对角，抬起填充"),
        Group = "region",
        Order = 30,
    };

    public override SliceToolDescriptor Descriptor => SharedDescriptor;

    protected override bool[,] Rasterize(double u0, double v0, double u1, double v1, int planeU, int planeV) =>
        Raster.Rectangle(u0, v0, u1, v1, planeU, planeV);

    protected override IReadOnlyList<SlicePoint> PreviewPath(SlicePoint anchor, double u, double v) =>
    [
        new SlicePoint(anchor.U, anchor.V),
        new SlicePoint(u, anchor.V),
        new SlicePoint(u, v),
        new SlicePoint(anchor.U, v),
        new SlicePoint(anchor.U, anchor.V),
    ];
}

internal sealed class EllipseTool : BoxRegionTool
{
    public static readonly SliceToolDescriptor SharedDescriptor = new()
    {
        Id = "layeron.tools.ellipse",
        DisplayName = I18n.T("tools.ellipse.name", "椭圆"),
        Description = I18n.T("tools.ellipse.description", "按住拖外接矩形，抬起填充"),
        Group = "region",
        Order = 40,
    };

    public override SliceToolDescriptor Descriptor => SharedDescriptor;

    protected override bool[,] Rasterize(double u0, double v0, double u1, double v1, int planeU, int planeV) =>
        Raster.Ellipse(u0, v0, u1, v1, planeU, planeV);

    protected override IReadOnlyList<SlicePoint> PreviewPath(SlicePoint anchor, double u, double v)
    {
        var cx = (anchor.U + u) * 0.5;
        var cy = (anchor.V + v) * 0.5;
        var rx = Math.Abs(u - anchor.U) * 0.5;
        var ry = Math.Abs(v - anchor.V) * 0.5;
        const int segments = 48;
        var points = new List<SlicePoint>(segments + 1);
        for (var i = 0; i <= segments; i++)
        {
            var angle = i * Math.PI * 2 / segments;
            points.Add(new SlicePoint(cx + Math.Cos(angle) * rx, cy + Math.Sin(angle) * ry));
        }
        return points;
    }
}

internal sealed class LassoTool : RegionToolBase
{
    public static readonly SliceToolDescriptor SharedDescriptor = new()
    {
        Id = "layeron.tools.lasso",
        DisplayName = I18n.T("tools.lasso.name", "套索"),
        Description = I18n.T("tools.lasso.description", "按住拖画轮廓，抬起闭合填充"),
        Group = "region",
        Order = 10,
    };

    private readonly List<SlicePoint> _path = [];
    private bool _drawing;

    public override SliceToolDescriptor Descriptor => SharedDescriptor;

    public override void HandlePointer(in SlicePointerEvent e)
    {
        switch (e.Phase)
        {
            case SlicePointerPhase.Press:
                if (!CanEdit)
                    return;
                _path.Clear();
                _path.Add(new SlicePoint(e.U, e.V));
                _drawing = true;
                SetPreview(e.Plane, e.Index, _path, null, null);
                break;
            case SlicePointerPhase.Move:
                if (!_drawing)
                    return;
                _path.Add(new SlicePoint(e.U, e.V));
                SetPreview(e.Plane, e.Index, _path, null, null);
                break;
            case SlicePointerPhase.Release:
                if (!_drawing)
                    return;
                _drawing = false;
                _path.Add(new SlicePoint(e.U, e.V));
                var region = FillPolygon(_path, e.Plane);
                _path.Clear();
                CommitRegion(e.Plane, e.Index, region);
                break;
        }
    }

    public override void HandleKey(SliceToolKey key)
    {
        if (key == SliceToolKey.Escape)
            ClearPending();
    }

    protected override void ClearPending()
    {
        _drawing = false;
        _path.Clear();
        ClearPreview();
    }
}

internal sealed class PolygonTool : RegionToolBase
{
    public static readonly SliceToolDescriptor SharedDescriptor = new()
    {
        Id = "layeron.tools.polygon",
        DisplayName = I18n.T("tools.polygon.name", "多边形"),
        Description = I18n.T("tools.polygon.description", "点击加顶点；双击、回车或点击起点闭合；Esc 取消"),
        Group = "region",
        Order = 20,
    };

    private const double CloseSnapRadius = 6.0;
    private readonly List<SlicePoint> _vertices = [];
    private SlicePoint _hover;
    private bool _hoverValid;
    private SlicePlane _plane;
    private int _index;

    public override SliceToolDescriptor Descriptor => SharedDescriptor;
    public override bool WantsSecondaryPress => _vertices.Count > 0;

    public override void HandlePointer(in SlicePointerEvent e)
    {
        switch (e.Phase)
        {
            case SlicePointerPhase.SecondaryPress:
                if (_vertices.Count == 0)
                    return;
                _vertices.RemoveAt(_vertices.Count - 1);
                if (_vertices.Count == 0)
                    ClearPending();
                else
                    Preview();
                break;

            case SlicePointerPhase.Press:
                if (!CanEdit)
                    return;
                if (_vertices.Count > 0 && (e.Plane != _plane || e.Index != _index))
                    return;
                if (e.ClickCount >= 2)
                {
                    ClosePending();
                    return;
                }
                if (_vertices.Count == 0)
                {
                    _plane = e.Plane;
                    _index = e.Index;
                }
                else if (_vertices.Count >= 3 && Distance(_vertices[0], e.U, e.V) <= CloseSnapRadius)
                {
                    ClosePending();
                    return;
                }
                _vertices.Add(new SlicePoint(e.U, e.V));
                Preview();
                break;
            case SlicePointerPhase.Hover:
                if (_vertices.Count == 0 || e.Plane != _plane || e.Index != _index)
                    return;
                _hover = new SlicePoint(e.U, e.V);
                _hoverValid = true;
                Preview();
                break;
        }
    }

    public override void HandleKey(SliceToolKey key)
    {
        if (key == SliceToolKey.Enter)
            ClosePending();
        else if (key == SliceToolKey.Escape)
            ClearPending();
    }

    private void ClosePending()
    {
        if (_vertices.Count < 3)
            return;
        var region = FillPolygon(_vertices, _plane);
        var plane = _plane;
        var index = _index;
        ClearPending();
        CommitRegion(plane, index, region);
    }

    protected override void ClearPending()
    {
        _vertices.Clear();
        _hoverValid = false;
        ClearPreview();
    }

    private void Preview()
    {
        IReadOnlyList<SlicePoint> path = _hoverValid ? [.. _vertices, _hover] : _vertices;
        SetPreview(_plane, _index, path, _vertices, null);
    }

    private static double Distance(SlicePoint point, double u, double v)
    {
        var du = point.U - u;
        var dv = point.V - v;
        return Math.Sqrt(du * du + dv * dv);
    }
}

internal sealed class MagneticLassoTool : RegionToolBase
{
    public static readonly SliceToolDescriptor SharedDescriptor = new()
    {
        Id = "layeron.tools.magneticlasso",
        DisplayName = I18n.T("tools.magnetic.name", "磁力套索"),
        Description = I18n.T("tools.magnetic.description", "点击种子，拖动实时吸附，点击钉住；右键撤销上一个点；双击或回车闭合；Esc 取消"),
        Group = "region",
        Order = 60,
        Options =
        [
            new SliceToolOption { Id = "search_radius", Label = I18n.T("tools.option.searchRadius", "搜索半径"), Kind = SliceToolOptionKind.Number, Min = 4, Max = 256, Step = 1, NumberDefault = 48 },
        ],
    };

    private readonly List<SlicePoint> _pinned = [];
    private readonly List<SlicePoint> _live = [];
    private readonly List<int> _segmentStarts = [];
    private SlicePlane _plane;
    private int _index;
    private bool _started;
    private int _pinCount;
    private long _lastLiveTick;

    public override SliceToolDescriptor Descriptor => SharedDescriptor;
    public override bool WantsSecondaryPress => _started;

    public override void HandlePointer(in SlicePointerEvent e)
    {
        switch (e.Phase)
        {
            case SlicePointerPhase.Press:
                if (!CanEdit)
                    return;
                if (_started)
                {
                    if (e.Plane != _plane || e.Index != _index)
                        return;
                    if (e.ClickCount >= 2)
                    {
                        CloseChain(e.U, e.V);
                        return;
                    }
                    UpdateLiveSegment(e.U, e.V, force: true);
                    if (!_started)
                        return;
                    _segmentStarts.Add(_pinned.Count);
                    _pinned.AddRange(_live);
                    _live.Clear();
                    _pinCount++;
                }
                else
                {
                    _started = true;
                    _plane = e.Plane;
                    _index = e.Index;
                    _pinned.Add(new SlicePoint(e.U, e.V));
                    _live.Clear();
                    _pinCount = 1;
                }
                Preview();
                break;
            case SlicePointerPhase.Hover:
            case SlicePointerPhase.Move:
                if (!_started || e.Plane != _plane || e.Index != _index)
                    return;
                UpdateLiveSegment(e.U, e.V);
                if (_started)
                    Preview();
                break;
            case SlicePointerPhase.SecondaryPress:
                if (!_started || e.Plane != _plane || e.Index != _index)
                    return;
                UndoLastPin(e.U, e.V);
                break;
        }
    }

    public override void HandleKey(SliceToolKey key)
    {
        if (key == SliceToolKey.Enter)
        {
            if (_started)
                CloseChain();
        }
        else if (key == SliceToolKey.Escape)
        {
            ClearPending();
        }
    }

    private void UndoLastPin(double u, double v)
    {
        if (_segmentStarts.Count == 0)
        {
            ClearPending();
            return;
        }
        var start = _segmentStarts[^1];
        _segmentStarts.RemoveAt(_segmentStarts.Count - 1);
        _pinned.RemoveRange(start, _pinned.Count - start);
        _pinCount--;
        UpdateLiveSegment(u, v, force: true);
        if (_started)
            Preview();
    }

    protected override void ClearPending()
    {
        _started = false;
        _pinCount = 0;
        _pinned.Clear();
        _segmentStarts.Clear();
        _live.Clear();
        ClearPreview();
    }

    private void UpdateLiveSegment(double u, double v, bool force = false)
    {
        if (_pinned.Count == 0)
            return;
        if (Context is { } context && _index >= context.GetPlaneCount(_plane))
        {
            ClearPending();
            return;
        }

        // The live-wire corridor search is the expensive part of hover previews; throttle pointer
        // updates while always recomputing on pins and closing clicks.
        var now = Environment.TickCount64;
        if (!force && now - _lastLiveTick < 32)
            return;
        _lastLiveTick = now;

        var from = _pinned[^1];
        var to = new SlicePoint(u, v);
        var radius = (int)(Context?.GetNumber("search_radius") ?? 48);
        var cost = Context?.GetLiveWireCost(_plane, _index);
        IReadOnlyList<SlicePoint> segment = cost is null ? [from, to] : LiveWire.FindPath(cost, from, to, radius);
        _live.Clear();
        for (var i = 1; i < segment.Count; i++)
            _live.Add(segment[i]);
    }

    private void CloseChain(double u, double v)
    {
        UpdateLiveSegment(u, v, force: true);
        CloseChain();
    }

    private void CloseChain()
    {
        if (_pinCount < 3)
        {
            ClearPending();
            return;
        }
        var chain = new List<SlicePoint>(_pinned.Count + _live.Count + 8);
        chain.AddRange(_pinned);
        chain.AddRange(_live);
        if (chain.Count >= 2)
        {
            var closing = Segment(chain[^1], _pinned[0]);
            for (var i = 1; i < closing.Count; i++)
                chain.Add(closing[i]);
        }
        var plane = _plane;
        var index = _index;
        ClearPending();
        CommitRegion(plane, index, FillPolygon(chain, plane));
    }

    private IReadOnlyList<SlicePoint> Segment(SlicePoint from, SlicePoint to)
    {
        var cost = Context?.GetLiveWireCost(_plane, _index);
        if (cost is null)
            return [from, to];
        var radius = (int)(Context?.GetNumber("search_radius") ?? 48);
        return LiveWire.FindPath(cost, from, to, radius);
    }

    private void Preview() => SetPreview(_plane, _index, [.. _pinned, .. _live], null, null);
}
