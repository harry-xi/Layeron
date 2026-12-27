using Layeron.Big3DArray;

namespace Layeron.Contracts;

/// <summary>
/// Header-level description of the active volume. Spacing is the only physical geometry stored;
/// there is deliberately no orientation matrix in the v1 metadata model.
/// </summary>
public sealed record VolumeMetadata(
    int Width,
    int Height,
    int Depth,
    PixelElementType ElementType,
    PhysicalSpacing Spacing,
    string? Unit = null)
{
    public long VoxelCount => (long)Width * Height * Depth;
}
