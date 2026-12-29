using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Layeron.Big3DArray;

namespace Layeron.App.Tools.Editing;

/// <summary>
/// Block-level primitives shared by the mask producers in this folder.
/// <para>
/// A <see cref="Big3DBitMap"/> stores one 64-bit word per 64 X voxels of a row and keeps whole 64³
/// blocks as references: an empty block is a null reference and a fully set block is a shared
/// singleton. That layout is what makes a boolean operation cheap: whole blocks are decided from
/// their occupation, and the blocks that really need combining are handled as packed words
/// (32 KB per block instead of 256 KB of bools). Nothing here reads or writes individual voxels.
/// </para>
/// </summary>
internal static class MaskBlockOps
{
    /// <summary>Bits of one block row that fall inside the volume's X extent.</summary>
    public static ulong XWordMask(int blockX, int sizeX)
    {
        var validBits = sizeX - blockX * Big3DBitMap.BlockEdge;
        if (validBits >= 64)
            return ulong.MaxValue;
        return validBits <= 0 ? 0UL : (1UL << validBits) - 1;
    }

    /// <summary>
    /// Bits of one block row whose voxel X index falls inside the inclusive range
    /// <paramref name="minX"/>..<paramref name="maxX"/>; zero when the row is outside the range.
    /// </summary>
    public static ulong XRangeMask(int blockX, int minX, int maxX)
    {
        var x0 = blockX * Big3DBitMap.BlockEdge;
        var low = Math.Max(minX - x0, 0);
        var high = Math.Min(maxX - x0, Big3DBitMap.BlockEdge - 1);
        if (low > high)
            return 0UL;

        var lower = low == 0 ? ulong.MaxValue : ulong.MaxValue << low;
        var upper = high == Big3DBitMap.BlockEdge - 1 ? ulong.MaxValue : (1UL << (high + 1)) - 1;
        return lower & upper;
    }

    /// <summary>
    /// Fills one block buffer with all bits set, keeping the padding bits outside the volume at zero.
    /// The buffer must hold <see cref="Big3DBitMap.BlockWordCount"/> words.
    /// </summary>
    public static void FillAll(ulong[] words, int blockX, int blockY, int blockZ, int sizeX, int sizeY, int sizeZ)
    {
        var x0 = blockX * Big3DBitMap.BlockEdge;
        var y0 = blockY * Big3DBitMap.BlockEdge;
        var z0 = blockZ * Big3DBitMap.BlockEdge;
        var rowsY = Math.Min(Big3DBitMap.BlockEdge, sizeY - y0);
        var rowsZ = Math.Min(Big3DBitMap.BlockEdge, sizeZ - z0);
        var word = XWordMask(blockX, sizeX);

        if (rowsY == Big3DBitMap.BlockEdge && rowsZ == Big3DBitMap.BlockEdge && word == ulong.MaxValue)
        {
            words.AsSpan().Fill(ulong.MaxValue);
            return;
        }

        Array.Clear(words);
        if (word == 0)
            return;

        for (var lz = 0; lz < rowsZ; lz++)
        {
            var row = lz << 6;
            for (var ly = 0; ly < rowsY; ly++)
                words[row | ly] = word;
        }
    }

    /// <summary>
    /// Returns an independent copy of <paramref name="source"/>. Block planes are copied in parallel
    /// because a stable snapshot of a mask the user may keep painting is the entry condition of every
    /// background mask operation (grow, combine, clip) - they must never read the live bitmap.
    /// </summary>
    public static Big3DBitMap Clone(Big3DBitMap source, CancellationToken ct = default, Action<double>? progress = null)
    {
        var destination = new Big3DBitMap(source.SizeX, source.SizeY, source.SizeZ);
        var counter = new MaskProgressCounter(source.BlocksZ, progress);

        Parallel.For(
            0,
            source.BlocksZ,
            new ParallelOptions { CancellationToken = ct },
            bz =>
            {
                var words = new ulong[Big3DBitMap.BlockWordCount];
                for (var by = 0; by < source.BlocksY; by++)
                {
                    for (var bx = 0; bx < source.BlocksX; bx++)
                    {
                        source.CopyBlockPacked(bx, by, bz, words);
                        destination.SetBlockPacked(bx, by, bz, words);
                    }
                }

                counter.Advance();
            });

        counter.Complete();
        return destination;
    }

    // ── Word-wise combine kernels ─────────────────────────────────────

    /// <summary>destination |= other</summary>
    public static void Or(Span<ulong> destination, ReadOnlySpan<ulong> other)
        => Combine(destination, other, 0);

    /// <summary>destination &amp;= other</summary>
    public static void And(Span<ulong> destination, ReadOnlySpan<ulong> other)
        => Combine(destination, other, 1);

    /// <summary>destination ^= other</summary>
    public static void Xor(Span<ulong> destination, ReadOnlySpan<ulong> other)
        => Combine(destination, other, 2);

    /// <summary>destination &amp;= ~other</summary>
    public static void AndNot(Span<ulong> destination, ReadOnlySpan<ulong> other)
        => Combine(destination, other, 3);

    private static void Combine(Span<ulong> destination, ReadOnlySpan<ulong> other, int operation)
    {
        var i = 0;

        if (Vector.IsHardwareAccelerated && destination.Length == other.Length)
        {
            var lanes = Vector<ulong>.Count;
            if (destination.Length >= lanes)
            {
                var left = MemoryMarshal.Cast<ulong, Vector<ulong>>(destination);
                var right = MemoryMarshal.Cast<ulong, Vector<ulong>>(other);
                for (var v = 0; v < left.Length; v++)
                {
                    left[v] = operation switch
                    {
                        0 => left[v] | right[v],
                        1 => left[v] & right[v],
                        2 => left[v] ^ right[v],
                        _ => left[v] & Vector.OnesComplement(right[v])
                    };
                }

                i = left.Length * lanes;
            }
        }

        switch (operation)
        {
            case 0:
                for (; i < destination.Length; i++) destination[i] |= other[i];
                break;
            case 1:
                for (; i < destination.Length; i++) destination[i] &= other[i];
                break;
            case 2:
                for (; i < destination.Length; i++) destination[i] ^= other[i];
                break;
            default:
                for (; i < destination.Length; i++) destination[i] &= ~other[i];
                break;
        }
    }
}
