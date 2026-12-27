namespace Layeron.Contracts;

/// <summary>
/// Physical spacing of one voxel along each volume axis (x, y, z). Units are whatever the volume
/// metadata declares (normally millimetres). A volume without spacing metadata uses 1:1:1.
/// </summary>
public readonly record struct PhysicalSpacing(double X, double Y, double Z)
{
    public static PhysicalSpacing Unit { get; } = new(1, 1, 1);

    public bool IsIsotropic => X == Y && Y == Z;

    public double Min => Math.Min(X, Math.Min(Y, Z));

    public bool IsPositiveFinite =>
        double.IsFinite(X) && X > 0 &&
        double.IsFinite(Y) && Y > 0 &&
        double.IsFinite(Z) && Z > 0;
}
