using System;
using System.Threading;
using System.Threading.Tasks;
using Layeron.Big3DArray;

namespace Layeron.App.Masks;

/// <summary>
/// An axis-aligned (voxel-grid aligned) box: the cube a mask is clipped against. Bounds are
/// inclusive voxel indices, matching how the host talks about slices and crosshair positions.
/// </summary>
public readonly record struct MaskBox(int MinX, int MinY, int MinZ, int MaxX, int MaxY, int MaxZ)
{
    /// <summary>True when the box contains no voxel at all (any axis inverted).</summary>
    public bool IsEmpty => MinX > MaxX || MinY > MaxY || MinZ > MaxZ;

    /// <summary>The box covering a whole volume.</summary>
    public static MaskBox ForVolume(int sizeX, int sizeY, int sizeZ) =>
        new(0, 0, 0, Math.Max(0, sizeX - 1), Math.Max(0, sizeY - 1), Math.Max(0, sizeZ - 1));

    /// <summary>A cube of the given side length centred on a voxel, before clipping to the volume.</summary>
    public static MaskBox Centered(int x, int y, int z, int size)
    {
        var half = Math.Max(1, size) / 2;
        return new MaskBox(x - half, y - half, z - half, x + half, y + half, z + half);
    }

    /// <summary>Clamps every bound into <c>[0, size-1]</c>; a box that misses the volume becomes empty.</summary>
    public MaskBox Clamp(int sizeX, int sizeY, int sizeZ)
    {
        if (IsEmpty)
            return this;

        // Clamping is not enough for a box that lies completely outside: every bound would snap to
        // the nearest volume edge and turn it into a real (non-empty) box on that edge.
        if (MinX >= sizeX || MinY >= sizeY || MinZ >= sizeZ || MaxX < 0 || MaxY < 0 || MaxZ < 0)
            return new MaskBox(1, 1, 1, 0, 0, 0);

        return new MaskBox(
            Math.Clamp(MinX, 0, Math.Max(0, sizeX - 1)),
            Math.Clamp(MinY, 0, Math.Max(0, sizeY - 1)),
            Math.Clamp(MinZ, 0, Math.Max(0, sizeZ - 1)),
            Math.Clamp(MaxX, 0, Math.Max(0, sizeX - 1)),
            Math.Clamp(MaxY, 0, Math.Max(0, sizeY - 1)),
            Math.Clamp(MaxZ, 0, Math.Max(0, sizeZ - 1)));
    }

    /// <summary>Number of voxels the box covers when it is not empty.</summary>
    public long VoxelCount => IsEmpty
        ? 0
        : (long)(MaxX - MinX + 1) * (MaxY - MinY + 1) * (MaxZ - MinZ + 1);
}

/// <summary>What a box clip does with the voxels inside the box.</summary>
public enum MaskBoxClipMode
{
    /// <summary>Keep the voxels inside the box and clear everything outside it.</summary>
    KeepInside = 0,

    /// <summary>Clear the voxels inside the box and keep everything outside it.</summary>
    RemoveInside = 1
}

/// <summary>
/// Clips a mask bitmap against an axis-aligned box.
/// <para>
/// Like the boolean operations this walks 64³ blocks, not voxels: blocks outside the box are either
/// dropped or copied by reference-copy (32 KB per block), and only the blocks that straddle a box
/// face are masked word by word. The source is never modified.
/// </para>
/// </summary>
public static class MaskBoxClip
{
    private const int Edge = Big3DBitMap.BlockEdge;

    /// <summary>
    /// Returns a new map with the part of <paramref name="source"/> selected by
    /// <paramref name="box"/> and <paramref name="mode"/>. The box is clamped to the volume.
    /// </summary>
    public static Big3DBitMap Clip(
        Big3DBitMap source,
        MaskBox box,
        MaskBoxClipMode mode,
        CancellationToken ct = default,
        Action<double>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(source);

        var clamped = box.Clamp(source.SizeX, source.SizeY, source.SizeZ);
        var result = new Big3DBitMap(source.SizeX, source.SizeY, source.SizeZ);

        // An empty selection leaves nothing to keep; removing an empty box is the identity.
        if (clamped.IsEmpty)
        {
            if (mode == MaskBoxClipMode.RemoveInside)
                CopyAll(source, result, ct, progress);
            else
                progress?.Invoke(1.0);

            return result;
        }

        var blocksX = source.BlocksX;
        var blocksY = source.BlocksY;
        var sizeX = source.SizeX;
        var sizeY = source.SizeY;
        var sizeZ = source.SizeZ;
        var counter = new MaskProgressCounter(source.BlocksZ, progress);
        var keep = mode == MaskBoxClipMode.KeepInside;

        Parallel.For(
            0,
            source.BlocksZ,
            new ParallelOptions { CancellationToken = ct },
            bz =>
            {
                var words = new ulong[Big3DBitMap.BlockWordCount];
                var z0 = bz * Edge;
                var zCount = Math.Min(Edge, sizeZ - z0);

                for (var by = 0; by < blocksY; by++)
                {
                    var y0 = by * Edge;
                    var yCount = Math.Min(Edge, sizeY - y0);

                    for (var bx = 0; bx < blocksX; bx++)
                    {
                        var x0 = bx * Edge;
                        var xCount = Math.Min(Edge, sizeX - x0);

                        var overlap = BlockRelation(
                            bx, by, bz, x0, y0, z0, xCount, yCount, zCount, clamped);

                        if (overlap == BlockBoxRelation.Outside)
                        {
                            // Outside the box: keeping drops it, removing copies it untouched.
                            if (keep)
                                continue;

                            source.CopyBlockPacked(bx, by, bz, words);
                            result.SetBlockPacked(bx, by, bz, words);
                            continue;
                        }

                        if (overlap == BlockBoxRelation.Inside)
                        {
                            if (!keep)
                                continue;

                            source.CopyBlockPacked(bx, by, bz, words);
                            result.SetBlockPacked(bx, by, bz, words);
                            continue;
                        }

                        source.CopyBlockPacked(bx, by, bz, words);
                        MaskPartialBlock(words, bx, y0, z0, yCount, zCount, clamped, keep);
                        result.SetBlockPacked(bx, by, bz, words);
                    }
                }

                counter.Advance();
            });

        counter.Complete();
        return result;
    }

    /// <summary>
    /// Applies the box mask to the rows of one block that straddles a face. Rows outside the box are
    /// zeroed (keep) or left as they are (remove); rows inside are ANDed with the X range mask
    /// (keep) or ANDed with its complement (remove).
    /// </summary>
    private static void MaskPartialBlock(
        ulong[] words,
        int bx,
        int y0,
        int z0,
        int yCount,
        int zCount,
        in MaskBox box,
        bool keep)
    {
        var boxMask = MaskBlockOps.XRangeMask(bx, box.MinX, box.MaxX);

        for (var lz = 0; lz < zCount; lz++)
        {
            var z = z0 + lz;
            var zInside = z >= box.MinZ && z <= box.MaxZ;
            var rowBase = lz << 6;

            for (var ly = 0; ly < yCount; ly++)
            {
                var y = y0 + ly;
                var index = rowBase | ly;

                if (!zInside || y < box.MinY || y > box.MaxY)
                {
                    if (keep)
                        words[index] = 0;
                    continue;
                }

                words[index] = keep ? words[index] & boxMask : words[index] & ~boxMask;
            }
        }
    }

    private static BlockBoxRelation BlockRelation(
        int bx, int by, int bz,
        int x0, int y0, int z0,
        int xCount, int yCount, int zCount,
        in MaskBox box)
    {
        var xMax = x0 + xCount - 1;
        var yMax = y0 + yCount - 1;
        var zMax = z0 + zCount - 1;

        if (box.MinX > xMax || box.MaxX < x0 ||
            box.MinY > yMax || box.MaxY < y0 ||
            box.MinZ > zMax || box.MaxZ < z0)
            return BlockBoxRelation.Outside;

        var inside = box.MinX <= x0 && box.MaxX >= xMax &&
                     box.MinY <= y0 && box.MaxY >= yMax &&
                     box.MinZ <= z0 && box.MaxZ >= zMax;

        return inside ? BlockBoxRelation.Inside : BlockBoxRelation.Partial;
    }

    private static void CopyAll(Big3DBitMap source, Big3DBitMap destination, CancellationToken ct, Action<double>? progress)
    {
        var words = new ulong[Big3DBitMap.BlockWordCount];
        var counter = new MaskProgressCounter(source.BlockCount, progress);

        for (var bz = 0; bz < source.BlocksZ; bz++)
        for (var by = 0; by < source.BlocksY; by++)
        for (var bx = 0; bx < source.BlocksX; bx++)
        {
            ct.ThrowIfCancellationRequested();
            source.CopyBlockPacked(bx, by, bz, words);
            destination.SetBlockPacked(bx, by, bz, words);
            counter.Advance();
        }

        counter.Complete();
    }

    private enum BlockBoxRelation
    {
        Outside,
        Partial,
        Inside
    }
}
