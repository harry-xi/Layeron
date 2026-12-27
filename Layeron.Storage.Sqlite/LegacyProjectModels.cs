using Layeron.Big3DArray;

namespace Layeron.Storage.Sqlite;

/// <summary>Header of a legacy split-file volume (<c>.b3d</c>).</summary>
public sealed record LegacyVolumeHeader(
    string Path,
    PixelElementType ElementType,
    int Width,
    int Height,
    int Depth,
    int BlocksX,
    int BlocksY,
    int BlocksZ,
    bool IsCompressed,
    long FileBytes)
{
    public long BlockCount => checked((long)BlocksX * BlocksY * BlocksZ);
}

/// <summary>Header of a legacy split-file mask (<c>.b3m</c>).</summary>
public sealed record LegacyMaskHeader(
    string Path,
    string Name,
    byte R,
    byte G,
    byte B,
    byte A,
    bool Visible,
    int Width,
    int Height,
    int Depth,
    int BlocksX,
    int BlocksY,
    int BlocksZ,
    bool IsCompressed,
    long FileBytes)
{
    public long BlockCount => checked((long)BlocksX * BlocksY * BlocksZ);

    /// <summary>Packed ARGB integer, matching the project's <c>color_argb</c> representation.</summary>
    public int ColorArgb => unchecked((int)(((uint)A << 24) | ((uint)R << 16) | ((uint)G << 8) | B));
}

/// <summary>Preflight result for a legacy split-file project directory.</summary>
public sealed record LegacyProjectInfo(
    string SourcePath,
    string SourceDirectory,
    LegacyVolumeHeader Volume,
    IReadOnlyList<LegacyMaskHeader> Masks)
{
    public long VolumeBlockCount => Volume.BlockCount;

    public long MaskBlockCount => Masks.Sum(mask => mask.BlockCount);

    public long TotalBlockCount => checked(VolumeBlockCount + MaskBlockCount);

    public long TotalFileBytes => checked(Volume.FileBytes + Masks.Sum(mask => mask.FileBytes));
}

public enum LegacyImportStage
{
    Preparing,
    WritingVolume,
    WritingMasks,
    Finalizing,
}

/// <summary>Progress snapshot from a legacy project import.</summary>
public sealed record LegacyImportProgress(
    LegacyImportStage Stage,
    double Fraction,
    string? LayerName = null,
    int CompletedBlocks = 0,
    int TotalBlocks = 0);

/// <summary>Result of a legacy project import.</summary>
public sealed record LegacyImportResult(
    string TargetPath,
    int MaskCount,
    long VolumeBlocks,
    long StoredMaskBlocks,
    long SourceBytes,
    TimeSpan Elapsed);
