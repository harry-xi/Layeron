using Layeron.Contracts;

namespace Layeron.App.ViewModels;

/// <summary>
/// Editable state behind the grayscale curve editor. It owns the control points, keeps them inside
/// the normalized <c>[0, 1]</c> mapping domain with a minimum horizontal separation, and exposes
/// a <see cref="DisplayCurve"/> snapshot after every mutation. Pointer hit-testing, drawing and
/// window wiring live in the UI layer; this class is plain state so the edit rules can be tested
/// without a window.
/// </summary>
public sealed class CurveEditorModel
{
    /// <summary>Minimum horizontal distance enforced while editing adjacent control points.</summary>
    public const double MinPointGap = 0.01;

    /// <summary>Upper bound on control points, matching the supported curve complexity.</summary>
    public const int MaxPoints = 32;

    private readonly List<DisplayCurvePoint> _points = [];
    private DisplayCurvePoint[]? _dragStartPoints;
    private int _selectedIndex = -1;
    private int _draggingIndex = -1;

    public CurveEditorModel(DisplayCurve curve)
    {
        ArgumentNullException.ThrowIfNull(curve);
        _points.AddRange(curve.Points);
        Curve = new DisplayCurve(_points);
    }

    /// <summary>Raised after control points changed, including while dragging.</summary>
    public event EventHandler? Changed;

    /// <summary>Raised when the selected or dragged point index changes without a curve edit.</summary>
    public event EventHandler? SelectionChanged;

    public IReadOnlyList<DisplayCurvePoint> Points => _points;

    /// <summary>The current mapping snapshot; every edit publishes a new immutable instance.</summary>
    public DisplayCurve Curve { get; private set; }

    public int SelectedIndex => _selectedIndex;

    public int DraggingIndex => _draggingIndex;

    public bool IsDragging => _draggingIndex >= 0;

    public bool HasSelection => _selectedIndex >= 0 && _selectedIndex < _points.Count;

    /// <summary>Replaces the points from <paramref name="curve"/> and clears transient interaction state.</summary>
    public void Load(DisplayCurve curve)
    {
        ArgumentNullException.ThrowIfNull(curve);

        _points.Clear();
        _points.AddRange(curve.Points);
        _dragStartPoints = null;
        _draggingIndex = -1;
        var selectionChanged = _selectedIndex != -1;
        _selectedIndex = -1;
        RebuildCurve();
        Changed?.Invoke(this, EventArgs.Empty);
        if (selectionChanged)
            SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Select(int index)
    {
        var next = index >= 0 && index < _points.Count ? index : -1;
        if (_selectedIndex == next)
            return;

        _selectedIndex = next;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Inserts a control point on the existing curve at <paramref name="normalizedX"/>. Returns the
    /// new point index, or -1 when the position is outside the current point span, too close to an
    /// existing point, or the point limit is reached.
    /// </summary>
    public int AddPoint(double normalizedX)
    {
        if (!double.IsFinite(normalizedX) || _points.Count >= MaxPoints)
            return -1;

        var firstX = _points[0].X;
        var lastX = _points[^1].X;
        if (normalizedX <= firstX + MinPointGap || normalizedX >= lastX - MinPointGap)
            return -1;

        foreach (var point in _points)
        {
            if (Math.Abs(point.X - normalizedX) < MinPointGap)
                return -1;
        }

        var normalizedY = Math.Clamp(Curve.Evaluate(normalizedX), 0.0, 1.0);
        var insertAt = 0;
        while (insertAt < _points.Count && _points[insertAt].X < normalizedX)
            insertAt++;

        _points.Insert(insertAt, new DisplayCurvePoint(normalizedX, normalizedY));
        EndDrag();
        _selectedIndex = insertAt;
        RebuildCurve();
        Changed?.Invoke(this, EventArgs.Empty);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        return insertAt;
    }

    /// <summary>Removes an interior control point. The two endpoints are kept.</summary>
    public bool RemovePoint(int index)
    {
        if (index <= 0 || index >= _points.Count - 1)
            return false;

        EndDrag();
        _points.RemoveAt(index);
        _selectedIndex = _points.Count > 2
            ? Math.Clamp(index, 1, _points.Count - 2)
            : -1;
        RebuildCurve();
        Changed?.Invoke(this, EventArgs.Empty);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>Starts dragging a point; remembers the curve so Escape can cancel the gesture.</summary>
    public bool BeginDrag(int index)
    {
        if (index < 0 || index >= _points.Count)
            return false;

        var selectionChanged = _selectedIndex != index;
        _selectedIndex = index;
        _draggingIndex = index;
        _dragStartPoints = [.. _points];
        if (selectionChanged)
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>Moves the dragged point to normalized coordinates, clamped to valid bounds.</summary>
    public bool DragTo(double normalizedX, double normalizedY)
    {
        if (_draggingIndex < 0)
            return false;

        return MovePointCore(_draggingIndex, normalizedX, normalizedY);
    }

    public void EndDrag()
    {
        if (_draggingIndex < 0 && _dragStartPoints is null)
            return;

        _draggingIndex = -1;
        _dragStartPoints = null;
    }

    /// <summary>Restores the points captured by <see cref="BeginDrag"/> and raises <see cref="Changed"/>.</summary>
    public bool CancelDrag()
    {
        if (_draggingIndex < 0 || _dragStartPoints is null)
            return false;

        var index = _draggingIndex;
        _points.Clear();
        _points.AddRange(_dragStartPoints);
        _dragStartPoints = null;
        _draggingIndex = -1;
        RebuildCurve();
        Changed?.Invoke(this, EventArgs.Empty);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>Moves one control point with the same bounds as a drag.</summary>
    public bool MovePoint(int index, double normalizedX, double normalizedY)
    {
        if (index < 0 || index >= _points.Count)
            return false;

        return MovePointCore(index, normalizedX, normalizedY);
    }

    /// <summary>Nudges the selected point, used by arrow-key editing.</summary>
    public bool NudgeSelected(double deltaX, double deltaY)
    {
        if (!HasSelection)
            return false;

        var point = _points[_selectedIndex];
        return MovePointCore(_selectedIndex, point.X + deltaX, point.Y + deltaY);
    }

    private bool MovePointCore(int index, double normalizedX, double normalizedY)
    {
        if (!double.IsFinite(normalizedX) || !double.IsFinite(normalizedY))
            return false;

        var current = _points[index];
        var x = ClampX(index, normalizedX);
        // Keep the mapping monotonic: a point stays between its neighbors' output values on Y.
        var minY = index > 0 ? _points[index - 1].Y : 0.0;
        var maxY = index < _points.Count - 1 ? _points[index + 1].Y : 1.0;
        var y = Math.Clamp(normalizedY, minY, maxY);
        if (x == current.X && y == current.Y)
            return false;

        _points[index] = new DisplayCurvePoint(x, y);
        RebuildCurve();
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private double ClampX(int index, double normalizedX)
    {
        double lower;
        double upper;

        if (index == 0)
        {
            lower = 0.0;
            var nextX = _points[1].X;
            upper = nextX - Math.Min(MinPointGap, nextX * 0.5);
        }
        else if (index == _points.Count - 1)
        {
            upper = 1.0;
            var previousX = _points[index - 1].X;
            lower = previousX + Math.Min(MinPointGap, (1.0 - previousX) * 0.5);
        }
        else
        {
            var previousX = _points[index - 1].X;
            var nextX = _points[index + 1].X;
            // Loaded curves can legally contain points closer than MinPointGap; keep the bound
            // feasible for those curves while still preventing the point from crossing a neighbor.
            var gap = Math.Min(MinPointGap, (nextX - previousX) / 3.0);
            lower = previousX + gap;
            upper = nextX - gap;
        }

        return Math.Clamp(normalizedX, lower, upper);
    }

    private void RebuildCurve() => Curve = new DisplayCurve(_points);
}
