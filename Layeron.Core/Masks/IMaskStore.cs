using Layeron.Big3DArray;

namespace Layeron.Core.Masks;

/// <summary>Persisted metadata of one mask row, read without touching any pixel blocks.</summary>
public sealed record MaskRecord(
    long Id,
    string Name,
    int DimX,
    int DimY,
    int DimZ,
    int BlocksX,
    int BlocksY,
    int BlocksZ,
    int BlockEdge,
    int? ColorArgb,
    bool Visible);

/// <summary>
/// Persistence boundary for masks. <see cref="SaveMaskBlocks"/> is a pure block-level API: dirty
/// tracking belongs to the editing/undo system, never inside <see cref="Big3DBitMap"/> or the
/// continuous edit path.
/// </summary>
public interface IMaskStore
{
    IReadOnlyList<MaskRecord> ReadMasks();

    MaskRecord CreateMask(string name, int? colorArgb, bool visible);

    void RenameMask(long id, string name);

    void SetMaskVisible(long id, bool visible);

    void SetMaskColor(long id, int? colorArgb);

    void DeleteMask(long id);

    /// <summary>Loads every stored block of one mask into a complete <see cref="Big3DBitMap"/>.</summary>
    Big3DBitMap LoadMask(long id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes only the supplied block indices from <paramref name="bitmap"/>. This is called at an
    /// explicit save/checkpoint boundary, not during continuous painting or reading.
    /// </summary>
    void SaveMaskBlocks(
        long id,
        IReadOnlyCollection<int> blockIndices,
        Big3DBitMap bitmap,
        CancellationToken cancellationToken = default);
}
