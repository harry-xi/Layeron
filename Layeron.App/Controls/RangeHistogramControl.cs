using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Rendering;
using Aprillz.MewUI.Text;

namespace Layeron.App.Controls;

/// <summary>
/// Histogram range editor drawn in the same visual language as the grayscale curve editor: a
/// bordered plot with subtle grid and logarithmic histogram columns, two vertical range lines and
/// circular handles. Low/High are raw integer gray thresholds and the only selection state.
/// </summary>
public sealed class RangeHistogramControl : FrameworkElement
{
    private const double PlotInset = 6.0;
    private const double MaxPlotHeight = 220.0;
    private const double HandleRadius = 4.5;
    private const double HandleHitRadius = 10.0;

    private long[]? _histogram;
    private int _low;
    private int _high;
    private int _maxValue = 255;
    private int _dragHandle;
    private bool _hoverLow;
    private bool _hoverHigh;

    public RangeHistogramControl()
    {
        Focusable = true;
        _high = 255;
    }

    public event Action<int, int>? RangeChanged;

    public Color PlotBackground { get; set; } = Color.White;
    public Color PlotBorder { get; set; } = Color.FromRgb(200, 200, 200);
    public Color GridColor { get; set; } = Color.FromRgb(225, 225, 225);
    public Color HistogramBaseColor { get; set; } = Color.FromArgb(55, 90, 90, 90);
    public Color HistogramHighlightColor { get; set; } = Color.FromArgb(220, 40, 120, 215);
    public Color HandleColor { get; set; } = Color.FromRgb(40, 40, 40);
    public Color TextColor { get; set; } = Color.FromRgb(70, 70, 70);

    public long[]? Histogram
    {
        get => _histogram;
        set
        {
            _histogram = value;
            InvalidateVisual();
        }
    }

    public int Low => _low;
    public int High => _high;

    public int MaxValue
    {
        get => _maxValue;
        set
        {
            var next = Math.Max(1, value);
            if (_maxValue == next)
                return;
            _maxValue = next;
            _low = Math.Clamp(_low, 0, next);
            _high = Math.Clamp(_high, 0, next);
            InvalidateVisual();
        }
    }

    /// <summary>Updates the displayed range without raising RangeChanged.</summary>
    public void SetRange(int low, int high)
    {
        var l = Math.Clamp(low, 0, MaxValue);
        var h = Math.Clamp(high, 0, MaxValue);
        if (l > h)
            (l, h) = (h, l);
        if (_low == l && _high == h)
            return;
        _low = l;
        _high = h;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsFinite(availableSize.Width) ? Math.Max(0, availableSize.Width) : 340;
        var plotWidth = Math.Max(0, width - PlotInset * 2);
        var preferredPlotHeight = Math.Min(MaxPlotHeight, Math.Max(120, plotWidth * 0.62));
        var desiredHeight = preferredPlotHeight + PlotInset * 2;
        if (double.IsFinite(availableSize.Height))
            desiredHeight = Math.Min(desiredHeight, Math.Max(0, availableSize.Height));
        return new Size(width, desiredHeight);
    }

    protected override void OnRender(IGraphicsContext context)
    {
        base.OnRender(context);
        var bounds = Bounds;
        if (bounds.Width <= 2 || bounds.Height <= 2)
            return;

        var localPlot = LocalPlotRect();
        var plot = new Rect(
            bounds.X + localPlot.X,
            bounds.Y + localPlot.Y,
            localPlot.Width,
            localPlot.Height);
        if (plot.Width <= 1 || plot.Height <= 1)
            return;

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
            DrawHandles(context, plot);
            DrawAxisLabels(context, plot, xDivisions);
        }
        finally
        {
            context.Restore();
        }
    }

    private void DrawHistogram(IGraphicsContext context, Rect plot)
    {
        var histogram = _histogram;
        if (histogram is null || histogram.Length == 0)
            return;

        long maxCount = 0;
        foreach (var count in histogram)
            maxCount = Math.Max(maxCount, count);
        if (maxCount <= 0)
            return;

        var columns = (int)Math.Floor(plot.Width);
        if (columns <= 0)
            return;

        var binCount = histogram.Length;
        var logMax = Math.Log(1.0 + maxCount);
        var shift = MaxValue <= 255 ? 0 : 8;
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

            var rawLow = start << shift;
            var rawHigh = ((end << shift) - 1);
            var highlighted = rawHigh >= _low && rawLow <= _high;
            var height = Math.Log(1.0 + peak) / logMax * plot.Height;
            context.FillRectangle(
                new Rect(plot.X + column, plot.Bottom - height, 1.0, height),
                highlighted ? HistogramHighlightColor : HistogramBaseColor);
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

    private void DrawHandles(IGraphicsContext context, Rect plot)
    {
        var lowX = MapValue(plot, _low);
        var highX = MapValue(plot, _high);
        var knobY = plot.Bottom - HandleRadius - 2;
        context.DrawLine(new Point(lowX, plot.Top), new Point(lowX, plot.Bottom), HandleColor, 1.25);
        context.DrawLine(new Point(highX, plot.Top), new Point(highX, plot.Bottom), HandleColor, 1.25);

        DrawKnob(context, lowX, knobY, _hoverLow || _dragHandle == 1);
        DrawKnob(context, highX, knobY, _hoverHigh || _dragHandle == 2);
    }

    private void DrawKnob(IGraphicsContext context, double x, double y, bool active)
    {
        var radius = active ? HandleRadius + 1.0 : HandleRadius;
        var rect = new Rect(x - radius, y - radius, radius * 2, radius * 2);
        if (active)
        {
            context.FillEllipse(rect, HandleColor);
        }
        else
        {
            context.FillEllipse(rect, PlotBackground);
            context.DrawEllipse(rect, HandleColor, 1.2);
        }
    }

    private void DrawAxisLabels(IGraphicsContext context, Rect plot, int xDivisions)
    {
        const double edgeInset = 3;
        for (var i = 0; i <= xDivisions; i++)
        {
            var value = (int)Math.Round(MaxValue * (i / (double)xDivisions));
            var label = value.ToString();
            var anchorX = plot.X + plot.Width * (i / (double)xDivisions);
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
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Handled || e.Button != MouseButton.Left)
            return;
        var position = e.GetPosition(this);
        var plot = LocalPlotRect();
        if (position.Y < plot.Top || position.Y > plot.Bottom || position.X < plot.X || position.X > plot.Right)
            return;

        Focus();
        var lowDistance = Math.Abs(position.X - MapValue(plot, _low));
        var highDistance = Math.Abs(position.X - MapValue(plot, _high));
        _dragHandle = lowDistance <= highDistance ? 1 : 2;
        // Keep receiving moves and the release even when the pointer leaves the control/window.
        if (FindVisualRoot() is Window window)
            window.CaptureMouse(this, OnMouseCaptureLost);
        UpdateFromPointer(position.X, plot);
        e.Handled = true;
    }

    private void OnMouseCaptureLost()
    {
        if (_dragHandle == 0)
            return;
        _dragHandle = 0;
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var position = e.GetPosition(this);
        var plot = LocalPlotRect();
        var hoverLow = Math.Abs(position.X - MapValue(plot, _low)) <= HandleHitRadius;
        var hoverHigh = Math.Abs(position.X - MapValue(plot, _high)) <= HandleHitRadius;
        var changed = hoverLow != _hoverLow || hoverHigh != _hoverHigh;
        _hoverLow = hoverLow;
        _hoverHigh = hoverHigh;
        if (_dragHandle != 0)
        {
            UpdateFromPointer(position.X, plot);
            e.Handled = true;
        }
        else if (changed)
        {
            InvalidateVisual();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButton.Left && _dragHandle != 0)
        {
            _dragHandle = 0;
            if (IsMouseCaptured && FindVisualRoot() is Window window)
                window.ReleaseMouseCapture();
            InvalidateVisual();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled)
            return;
        var step = e.ShiftKey ? 10 : 1;
        var delta = e.Key switch
        {
            Key.Left => -step,
            Key.Right => step,
            _ => 0,
        };
        if (delta == 0)
            return;

        var targetLow = _low;
        var targetHigh = _high;
        if (Math.Abs(_low - _high) < 1)
        {
            targetLow = Math.Clamp(_low + delta, 0, MaxValue);
            targetHigh = Math.Clamp(_high + delta, 0, MaxValue);
            if (targetLow > targetHigh)
                targetHigh = targetLow;
        }
        else if (_hoverHigh && !_hoverLow)
        {
            targetHigh = Math.Clamp(_high + delta, _low, MaxValue);
        }
        else
        {
            targetLow = Math.Clamp(_low + delta, 0, MaxValue);
            if (targetLow > _high)
                targetLow = _high;
        }
        ApplyRange(targetLow, targetHigh);
        e.Handled = true;
    }

    private void UpdateFromPointer(double x, Rect plot)
    {
        var raw = (int)Math.Round(Math.Clamp((x - plot.X) / plot.Width, 0, 1) * MaxValue);
        if (_dragHandle == 1)
            ApplyRange(Math.Min(raw, _high), _high);
        else if (_dragHandle == 2)
            ApplyRange(_low, Math.Max(raw, _low));
    }

    private void ApplyRange(int low, int high)
    {
        low = Math.Clamp(low, 0, MaxValue);
        high = Math.Clamp(high, 0, MaxValue);
        if (low == _low && high == _high)
            return;
        _low = low;
        _high = high;
        InvalidateVisual();
        RangeChanged?.Invoke(low, high);
    }

    // Pointer coordinates from GetPosition(this) are control-local, unlike the parent-space Bounds
    // used while drawing. Keep the hit-test plot in the same local coordinate space.
    private Rect LocalPlotRect() =>
        new(
            PlotInset,
            PlotInset,
            Math.Max(1, Bounds.Width - PlotInset * 2),
            Math.Max(1, Bounds.Height - PlotInset * 2));

    private double MapValue(Rect plot, int value) =>
        plot.X + Math.Clamp(value / (double)Math.Max(1, MaxValue), 0, 1) * plot.Width;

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

        var options = new TextDrawOptions(TextColor, Owner: this);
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
}
