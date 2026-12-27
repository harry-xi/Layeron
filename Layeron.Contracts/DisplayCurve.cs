namespace Layeron.Contracts;

/// <summary>
/// One control point of a display mapping curve. X is normalized voxel intensity in [0, 1] and Y is
/// normalized display luminance in [0, 1].
/// </summary>
public readonly record struct DisplayCurvePoint(double X, double Y);

/// <summary>
/// Monotonic piecewise-linear intensity-to-display mapping. The stored voxels are never changed: the
/// curve is applied only while producing display pixels. Window/level, gamma and log are presets that
/// can be expressed as curves; this minimal model starts with explicit control points. Control points
/// have strictly increasing X and non-decreasing Y.
/// </summary>
public sealed class DisplayCurve
{
    private readonly DisplayCurvePoint[] _points;

    public DisplayCurve(IEnumerable<DisplayCurvePoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);

        _points = [.. points];
        if (_points.Length < 2)
            throw new ArgumentException("A display curve needs at least two control points.", nameof(points));

        for (var i = 0; i < _points.Length; i++)
        {
            var point = _points[i];
            if (!double.IsFinite(point.X) || point.X < 0 || point.X > 1 ||
                !double.IsFinite(point.Y) || point.Y < 0 || point.Y > 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(points), $"Control point {i} must be normalized to [0, 1].");
            }

            if (i > 0 && point.X <= _points[i - 1].X)
            {
                throw new ArgumentException(
                    "Display curve control points must have strictly increasing X values.", nameof(points));
            }

            if (i > 0 && point.Y < _points[i - 1].Y)
            {
                throw new ArgumentException(
                    "Display curve control points must be monotonic: Y must not decrease as X increases.",
                    nameof(points));
            }
        }
    }

    public IReadOnlyList<DisplayCurvePoint> Points => _points;

    public double Evaluate(double normalizedIntensity)
    {
        var t = Math.Clamp(normalizedIntensity, 0.0, 1.0);

        if (t <= _points[0].X)
            return _points[0].Y;

        for (var i = 1; i < _points.Length; i++)
        {
            var right = _points[i];
            if (t <= right.X)
            {
                var left = _points[i - 1];
                var u = (t - left.X) / (right.X - left.X);
                return left.Y + (right.Y - left.Y) * u;
            }
        }

        return _points[^1].Y;
    }

    public static DisplayCurve Linear { get; } = new(
    [
        new DisplayCurvePoint(0.0, 0.0),
        new DisplayCurvePoint(1.0, 1.0),
    ]);

    /// <summary>Default curve used by the v2 slice view until the curve editor is added.</summary>
    public static DisplayCurve Default { get; } = new(
    [
        new DisplayCurvePoint(0.00, 0.00),
        new DisplayCurvePoint(0.15, 0.02),
        new DisplayCurvePoint(0.35, 0.18),
        new DisplayCurvePoint(0.55, 0.62),
        new DisplayCurvePoint(0.75, 0.92),
        new DisplayCurvePoint(1.00, 1.00),
    ]);
}
