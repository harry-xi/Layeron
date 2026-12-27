using Layeron.Big3DArray;

namespace Layeron.Storage.Sqlite;

/// <summary>Serialized block order of a voxel store. Volex blocks are x-fastest; masks are z-fastest.</summary>
public enum BlockOrder
{
    XFastest = 0,
    ZFastest = 1
}

public enum BlockCompression
{
    None = 0,
    GZip = 1
}

public sealed record VolexInfo(
    long Id,
    string Name,
    int DimX,
    int DimY,
    int DimZ,
    int BlocksX,
    int BlocksY,
    int BlocksZ,
    int BlockEdge,
    PixelElementType ElementType,
    BlockOrder BlockOrder,
    BlockCompression Compression);
