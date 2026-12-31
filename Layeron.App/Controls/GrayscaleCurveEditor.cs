using System.Globalization;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Rendering;
using Aprillz.MewUI.Text;
using Layeron.App.ViewModels;

namespace Layeron.App.Controls;

/// <summary>
/// Interactive grayscale mapping curve editor. The plot shows the volume's gray-level distribution
/// behind a monotonic piecewise-linear curve. Control points can be dragged, added on the curve and
/// removed. The plot size follows the available width and height, caps its height, and draws its
/// numeric axis scales inside the plot (Y values just right of the left axis, X values along the
/// top). Colors are supplied by the host from the theme.
/// </summary>
public sealed class GrayscaleCurveEditor : FrameworkElement
{
    private const double PlotInset = 6;
    private const double MaxPlotHeight = 220;
    private const double PointRadius = 4.5;
    private const double PointHitRadius = 10.0;
    private const double CurveHitTolerance = 7.0;
    private const double CurveThickness = 1.25;

    private readonly CurveEditorModel _model;
    private int _hoveredIndex = -1;
    private double? _insertX;

    public GrayscaleCurveEditor(CurveEditorModel model)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        Focusable = true;
        _model.Changed += OnModelChanged;
        _model.SelectionChanged += OnModelSelectionChanged;
    }

    /// <summary>Raw gray-level bins (low to high intensity) drawn as the plot background.</summary>
    public IReadOnlyList<long>? Histogram { get; set; }

    public Color CurveColor { get; set; } = Color.FromRgb(0, 120, 215);

    public Color PlotBackground { get; set; } = Color.White;

    public Color PlotBorder { get; set; } = Color.FromRgb(200, 200, 200);

    public Color GridColor { get; set; } = Color.FromRgb(225, 225, 225);

    public Color HistogramColor { get; set; } = Color.FromArgb(56, 0, 0, 0);

    public Color AxisTextColor { get; set; } = Color.FromRgb(70, 70, 70);

    public CurveEditorModel Model => _model;

    /// <summary>Replaces the histogram bins and repaints.</summary>
    public void SetHistogram(IReadOnlyList<long>? histogram)
    {
        Histogram = histogram;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsFinite(availableSize.Width) ? Math.Max(0, availableSize.Width) : 300;
        var plotWidth = Math.Max(0, width - PlotInset * 2);
        // Keep the plot landscape (wider than tall) and bound its height; it still shrinks when the
        // host offers less height and widens as the dock pane is resized.
        var preferredPlotHeight = Math.Min(MaxPlotHeight, plotWidth * 0.64);
        var desiredHeight = preferredPlotHeight + PlotInset * 2;
        if (double.IsFinite(availableSize.Height))
            desiredHeight = Math.Min(desiredHeight, Math.Max(0, availableSize.Height));
        return new Size(width, desiredHeight);
    }

    protected override void OnRender(IGraphicsContext context)
    {
        base.OnRender(context);

        var bounds = Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;

        var localPlot = GetPlotRect();
        // The plot height is capped even when a parent stretches this element.
        localPlot = new Rect(localPlot.X, localPlot.Y, localPlot.Width, Math.Min(localPlot.Height, MaxPlotHeight));
        if (localPlot.Width <= 1 || localPlot.Height <= 1)
            return;

        var plot = new Rect(
            bounds.X + localPlot.X,
            bounds.Y + localPlot.Y,
            localPlot.Width,
            localPlot.Height);

        var xDivisions = plot.Width >= 132 ? 4 : plot.Width >= 64 ? 2 : 1;
        var yDivisions = plot.Height >= 160 ? 4 : plot.Height >= 84 ? 2 : 1;

        context.Save();
        try
        {
            context.SetClip(bounds);

            context.FillRectangle(bounds, PlotBackground);
            context.DrawRectangle(bounds, PlotBorder, 1.0);

            DrawHistogram(context, plot);
            DrawGrid(context, plot, xDivisions, yDivisions);

            var first = _model.Points[0];
            var last = _model.Points[^1];
            var curvePath = new PathGeometry();
            curvePath.MoveTo(plot.X, MapY(plot, first.Y));
            foreach (var point in _model.Points)
                curvePath.LineTo(MapX(plot, point.X), MapY(plot, point.Y));
            curvePath.LineTo(plot.Right, MapY(plot, last.Y));
            context.DrawPath(curvePath, CurveColor, CurveThickness);

            DrawInsertHint(context, plot);
            DrawControlPoints(context, plot);
            DrawAxisLabels(context, plot, xDivisions, yDivisions);
        }
        finally
        {
            context.Restore();
        }
    }

    private void DrawHistogram(IGraphicsContext context, Rect plot)
    {
        var histogram = Histogram;
        if (histogram is null || histogram.Count == 0)
            return;

        long maxCount = 0;
        for (var i = 0; i < histogram.Count; i++)
            maxCount = Math.Max(maxCount, histogram[i]);
        if (maxCount <= 0)
            return;

        var columns = (int)Math.Floor(plot.Width);
        if (columns <= 0)
            return;

        var binCount = histogram.Count;
        var logMax = Math.Log(1.0 + maxCount);
        for (var column = 0; column < columns; column++)
        {
            var start = (int)((long)column * binCount / columns);
            var end = (int)((long)(column + 1) * binCount / columns);
            if (end <= start)
                end = Math.Min(binCount, start + 1);
            end = Math.Min(end, binCount);

            long peak = 0;
            for (var bin = start; bin < end; bin++)
                peak = Math.Max(peak, histogram[bin]);
            if (peak <= 0)
                continue;

            var height = Math.Log(1.0 + peak) / logMax * plot.Height;
            context.FillRectangle(
                new Rect(plot.X + column, plot.Bottom - height, 1.0, height),
                HistogramColor);
        }
    }

    private void DrawGrid(IGraphicsContext context, Rect plot, int xDivisions, int yDivisions)
    {
        for (var i = 1; i < xDivisions; i++)
        {
            var x = plot.X + plot.Width * (i / (double)xDivisions);
            context.DrawLine(new Point(x, plot.Top), new Point(x, plot.Bottom), GridColor, 0.5);
        }

        for (var i = 1; i < yDivisions; i++)
        {
            var y = plot.Y + plot.Height * (i / (double)yDivisions);
            context.DrawLine(new Point(plot.X, y), new Point(plot.Right, y), GridColor, 0.5);
        }

        context.DrawRectangle(plot, PlotBorder, 1.0);
    }

    private void DrawInsertHint(IGraphicsContext context, Rect plot)
    {
        if (_model.IsDragging || _insertX is not { } insertX)
            return;

        var x = MapX(plot, insertX);
        var y = MapY(plot, _model.Curve.Evaluate(insertX));
        const double radius = 4.0;
        context.FillEllipse(
            new Rect(x - radius, y - radius, radius * 2, radius * 2),
            PlotBackground);
        context.DrawEllipse(
            new Rect(x - radius, y - radius, radius * 2, radius * 2),
            CurveColor, 1.0);
    }

    private void DrawControlPoints(IGraphicsContext context, Rect plot)
    {
        var points = _model.Points;
        for (var i = 0; i < points.Count; i++)
        {
            var point = points[i];
            var x = MapX(plot, point.X);
            var y = MapY(plot, point.Y);
            var selected = i == _model.SelectedIndex;
            var hovered = i == _hoveredIndex;
            var radius = selected ? 5.5 : hovered ? 5.0 : PointRadius;
            var rect = new Rect(x - radius, y - radius, radius * 2, radius * 2);

            if (selected)
            {
                context.FillEllipse(rect, CurveColor);
            }
            else
            {
                context.FillEllipse(rect, hovered ? PlotBackground.Lerp(CurveColor, 0.12) : PlotBackground);
                context.DrawEllipse(rect, CurveColor, 1.2);
            }
        }
    }

    private void DrawAxisLabels(IGraphicsContext context, Rect plot, int xDivisions, int yDivisions)
    {
        const double edgeInset = 3;
        var labelHeight = GetLabelLayout(context, "1.00", 9.5).MeasuredSize.Height;
        // X values hug the inside of the top axis.
        for (var i = 0; i <= xDivisions; i++)
        {
            var value = i / (double)xDivisions;
            var label = value.ToString("0.00", CultureInfo.InvariantCulture);
            var anchorX = MapX(plot, value);
            var alignment = i == 0
                ? TextAlignment.Left
                : i == xDivisions ? TextAlignment.Right : TextAlignment.Center;
            var x = alignment switch
            {
                TextAlignment.Center => anchorX,
                TextAlignment.Right => anchorX - edgeInset,
                _ => anchorX + edgeInset,
            };
            DrawText(context, label, x, plot.Top + 2, 9.5, alignment);
        }

        // Y values hug the inside of the left axis. The top value starts just below the X label
        // row so the two sets never collide in the corner.
        var topInset = 2 + labelHeight + 1;
        for (var i = 0; i <= yDivisions; i++)
        {
            var value = i / (double)yDivisions;
            var label = value.ToString("0.00", CultureInfo.InvariantCulture);
            var top = i == yDivisions
                ? plot.Top + topInset
                : i == 0
                    ? plot.Bottom - labelHeight - 2
                    : MapY(plot, value) - labelHeight * 0.5;
            DrawText(context, label, plot.X + edgeInset, top, 9.5, TextAlignment.Left);
        }
    }

    private void DrawText(
        IGraphicsContext context,
        string text,
        double anchorX,
        double top,
        double fontSize,
        TextAlignment alignment)
    {
        var layout = GetLabelLayout(context, text, fontSize);
        var width = layout.MeasuredSize.Width;
        var x = alignment switch
        {
            TextAlignment.Center => anchorX - width * 0.5,
            TextAlignment.Right => anchorX - width,
            _ => anchorX,
        };

        var options = new TextDrawOptions(AxisTextColor, Owner: this);
        context.Text.Draw(layout, new Point(x, top), in options);
    }

    private ITextLayout GetLabelLayout(IGraphicsContext context, string text, double fontSize)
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
            DefaultStyle = new TextRunStyle(ThemeManager.DefaultMetrics.FontFamily, fontSize),
        };
        return GetGraphicsFactory().TextEngine.GetOrCreateLayout(
            request,
            TextLayoutCachePolicy.Owner,
            this);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Handled)
            return;

        var position = e.GetPosition(this);
        var plot = GetPlotRect();
        if (plot.Width <= 1 || plot.Height <= 1)
            return;

        if (e.Button == MouseButton.Right)
        {
            var hit = HitTestPoint(position, plot);
            if (hit > 0 && hit < _model.Points.Count - 1)
            {
                _hoveredIndex = -1;
                _insertX = null;
                _model.RemovePoint(hit);
            }

            e.Handled = true;
            return;
        }

        if (e.Button != MouseButton.Left)
            return;

        Focus();
        e.Handled = true;

        var hitPoint = HitTestPoint(position, plot);
        if (hitPoint >= 0)
        {
            _model.BeginDrag(hitPoint);
            BeginMouseCapture();
            InvalidateVisual();
            return;
        }

        if (e.ClickCount >= 2)
        {
            // A double-click anywhere in the plot inserts at that X on the current curve.
            if (position.X >= plot.X && position.X <= plot.Right &&
                position.Y >= plot.Top && position.Y <= plot.Bottom)
            {
                var x = (position.X - plot.X) / plot.Width;
                if (_model.AddPoint(x) is var added and >= 0)
                {
                    _model.BeginDrag(added);
                    BeginMouseCapture();
                }
            }

            InvalidateVisual();
            return;
        }

        if (TryGetCurveX(position, plot, out var insertX) &&
            _model.AddPoint(insertX) is var inserted and >= 0)
        {
            _model.BeginDrag(inserted);
            BeginMouseCapture();
            InvalidateVisual();
            return;
        }

        _model.Select(-1);
        _hoveredIndex = -1;
        _insertX = null;
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var position = e.GetPosition(this);
        var plot = GetPlotRect();

        if (_model.IsDragging)
        {
            var normalizedX = plot.Width > 0 ? (position.X - plot.X) / plot.Width : 0;
            var normalizedY = plot.Height > 0 ? 1.0 - (position.Y - plot.Y) / plot.Height : 0;
            _model.DragTo(normalizedX, normalizedY);
            e.Handled = true;
            InvalidateVisual();
            return;
        }

        var hovered = HitTestPoint(position, plot);
        double? insertX = null;
        if (hovered < 0 && TryGetCurveX(position, plot, out var curveX))
            insertX = curveX;

        if (_hoveredIndex != hovered || _insertX != insertX)
        {
            _hoveredIndex = hovered;
            _insertX = insertX;
            Cursor = hovered >= 0 || insertX is not null ? CursorType.Hand : CursorType.Arrow;
            InvalidateVisual();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_model.IsDragging && e.Button == MouseButton.Left)
        {
            _model.EndDrag();
            ReleaseMouseCapture();
            e.Handled = true;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (!_model.IsDragging && (_hoveredIndex != -1 || _insertX is not null))
        {
            _hoveredIndex = -1;
            _insertX = null;
            Cursor = CursorType.Arrow;
            InvalidateVisual();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled)
            return;

        if (e.Key == Key.Escape)
        {
            if (_model.IsDragging)
            {
                _model.CancelDrag();
                ReleaseMouseCapture();
            }
            else
            {
                _model.Select(-1);
            }

            e.Handled = true;
            InvalidateVisual();
            return;
        }

        if (e.Key is Key.Delete or Key.Backspace && _model.HasSelection)
        {
            if (_model.RemovePoint(_model.SelectedIndex))
                e.Handled = true;
            InvalidateVisual();
            return;
        }

        var step = e.Modifiers.HasFlag(ModifierKeys.Shift) ? 0.02 : 0.005;
        var handled = e.Key switch
        {
            Key.Left => _model.NudgeSelected(-step, 0),
            Key.Right => _model.NudgeSelected(step, 0),
            Key.Up => _model.NudgeSelected(0, step),
            Key.Down => _model.NudgeSelected(0, -step),
            _ => false,
        };
        if (handled)
        {
            e.Handled = true;
            InvalidateVisual();
        }
    }

    private void BeginMouseCapture()
    {
        if (FindVisualRoot() is Window window)
            window.CaptureMouse(this, OnMouseCaptureLost);
    }

    private void ReleaseMouseCapture()
    {
        if (!IsMouseCaptured)
            return;
        if (FindVisualRoot() is Window window)
            window.ReleaseMouseCapture();
    }

    private void OnMouseCaptureLost()
    {
        if (_model.IsDragging)
            _model.EndDrag();
        _hoveredIndex = -1;
        _insertX = null;
        InvalidateVisual();
    }

    private int HitTestPoint(Point position, Rect plot)
    {
        var points = _model.Points;
        var best = -1;
        var bestDistanceSquared = PointHitRadius * PointHitRadius;
        for (var i = 0; i < points.Count; i++)
        {
            var dx = position.X - MapX(plot, points[i].X);
            var dy = position.Y - MapY(plot, points[i].Y);
            var distanceSquared = dx * dx + dy * dy;
            if (distanceSquared <= bestDistanceSquared)
            {
                bestDistanceSquared = distanceSquared;
                best = i;
            }
        }

        return best;
    }

    /// <summary>Finds the closest point on the interpolated curve span to the pointer.</summary>
    private bool TryGetCurveX(Point position, Rect plot, out double normalizedX)
    {
        normalizedX = 0;
        if (_model.IsDragging)
            return false;

        var points = _model.Points;
        var bestDistanceSquared = CurveHitTolerance * CurveHitTolerance;
        var found = false;

        for (var i = 0; i < points.Count - 1; i++)
        {
            var a = new Point(MapX(plot, points[i].X), MapY(plot, points[i].Y));
            var b = new Point(MapX(plot, points[i + 1].X), MapY(plot, points[i + 1].Y));
            var abx = b.X - a.X;
            var aby = b.Y - a.Y;
            var lengthSquared = abx * abx + aby * aby;
            if (lengthSquared <= 1e-12)
                continue;

            var t = Math.Clamp(((position.X - a.X) * abx + (position.Y - a.Y) * aby) / lengthSquared, 0.0, 1.0);
            var dx = position.X - (a.X + abx * t);
            var dy = position.Y - (a.Y + aby * t);
            var distanceSquared = dx * dx + dy * dy;
            if (distanceSquared > bestDistanceSquared)
                continue;

            bestDistanceSquared = distanceSquared;
            found = true;
            normalizedX = points[i].X + (points[i + 1].X - points[i].X) * t;
        }

        return found;
    }

    private Rect GetPlotRect()
    {
        var width = Math.Max(0, RenderSize.Width - PlotInset * 2);
        var height = Math.Max(0, RenderSize.Height - PlotInset * 2);
        return new Rect(PlotInset, PlotInset, width, height);
    }

    private static double MapX(Rect plot, double normalizedX) => plot.X + normalizedX * plot.Width;

    private static double MapY(Rect plot, double normalizedY) => plot.Bottom - normalizedY * plot.Height;

    private void OnModelChanged(object? sender, EventArgs e)
    {
        if (!_model.IsDragging)
        {
            _hoveredIndex = -1;
            _insertX = null;
        }

        InvalidateVisual();
    }

    private void OnModelSelectionChanged(object? sender, EventArgs e) => InvalidateVisual();

    protected override void OnDispose()
    {
        _model.Changed -= OnModelChanged;
        _model.SelectionChanged -= OnModelSelectionChanged;
        base.OnDispose();
    }
}
