using System;
using System.Threading;
using System.Threading.Tasks;
using Layeron.Big3DArray;
using Layeron.Plugin.Abstractions;

namespace Layeron.App.Masks;

/// <summary>
/// Voxel-wise set operations between two mask bitmaps.
/// <para>
/// The implementation never touches individual voxels. It walks the 64³ blocks of both maps once and
/// decides each block from its occupation: empty and fully-set blocks are resolved by reference
/// (that is what makes sparse masks cheap), and only blocks that are genuinely mixed are combined as
/// packed words - four word operations per cache line. Block planes run in parallel because every
/// written block is independent, and progress is counted per plane.
/// </para>
/// <para>
/// A 1361×1361×901 pair of dense masks (~208 MB packed each) is a few hundred megabytes of memory
/// traffic; that is the scale this path is built for, hence the cancellation token, the throttled
/// progress and the background-thread friendliness.
/// </para>
/// </summary>
internal static class MaskBooleanOps
{
    private const int Edge = Big3DBitMap.BlockEdge;

    /// <summary>
    /// Returns a new map holding <paramref name="left"/> combined with <paramref name="right"/>.
    /// Both inputs are read-only; the result has the same dimensions.
    /// </summary>
    public static Big3DBitMap Apply(
        Big3DBitMap left,
        Big3DBitMap right,
        MaskBooleanOperation operation,
        CancellationToken ct = default,
        Action<double>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        if (!left.MatchesDimensions(right.SizeX, right.SizeY, right.SizeZ))
        {
            throw new ArgumentException(
                $"Both masks must have the same dimensions, got " +
                $"{left.SizeX}x{left.SizeY}x{left.SizeZ} and {right.SizeX}x{right.SizeY}x{right.SizeZ}.",
                nameof(right));
        }

        var result = new Big3DBitMap(left.SizeX, left.SizeY, left.SizeZ);
        var blocksX = left.BlocksX;
        var blocksY = left.BlocksY;
        var sizeX = left.SizeX;
        var sizeY = left.SizeY;
        var sizeZ = left.SizeZ;
        var counter = new MaskProgressCounter(left.BlocksZ, progress);

        Parallel.For(
            0,
            left.BlocksZ,
            new ParallelOptions { CancellationToken = ct },
            bz =>
            {
                // One pair of block buffers per worker: 32 KB each, reused for every block of the plane.
                var leftWords = new ulong[Big3DBitMap.BlockWordCount];
                var rightWords = new ulong[Big3DBitMap.BlockWordCount];

                for (var by = 0; by < blocksY; by++)
                {
                    for (var bx = 0; bx < blocksX; bx++)
                    {
                        CombineBlock(
                            left, right, result,
                            bx, by, bz,
                            operation,
                            leftWords, rightWords,
                            sizeX, sizeY, sizeZ);
                    }
                }

                counter.Advance();
            });

        counter.Complete();
        return result;
    }

    private static void CombineBlock(
        Big3DBitMap left,
        Big3DBitMap right,
        Big3DBitMap result,
        int bx,
        int by,
        int bz,
        MaskBooleanOperation operation,
        ulong[] leftWords,
        ulong[] rightWords,
        int sizeX,
        int sizeY,
        int sizeZ)
    {
        var leftOccupation = left.GetBlockOccupation(bx, by, bz);
        var rightOccupation = right.GetBlockOccupation(bx, by, bz);

        switch (operation)
        {
            case MaskBooleanOperation.Union:
                if (leftOccupation == Big3DBitMap.BlockOccupation.Full ||
                    rightOccupation == Big3DBitMap.BlockOccupation.Full)
                {
                    MaskBlockOps.FillAll(leftWords, bx, by, bz, sizeX, sizeY, sizeZ);
                    result.SetBlockPacked(bx, by, bz, leftWords);
                    return;
                }

                if (leftOccupation == Big3DBitMap.BlockOccupation.Empty)
                {
                    if (rightOccupation == Big3DBitMap.BlockOccupation.Empty)
                        return;

                    right.CopyBlockPacked(bx, by, bz, rightWords);
                    result.SetBlockPacked(bx, by, bz, rightWords);
                    return;
                }

                if (rightOccupation == Big3DBitMap.BlockOccupation.Empty)
                {
                    left.CopyBlockPacked(bx, by, bz, leftWords);
                    result.SetBlockPacked(bx, by, bz, leftWords);
                    return;
                }

                left.CopyBlockPacked(bx, by, bz, leftWords);
                right.CopyBlockPacked(bx, by, bz, rightWords);
                MaskBlockOps.Or(leftWords, rightWords);
                result.SetBlockPacked(bx, by, bz, leftWords);
                return;

            case MaskBooleanOperation.Intersect:
                if (leftOccupation == Big3DBitMap.BlockOccupation.Empty ||
                    rightOccupation == Big3DBitMap.BlockOccupation.Empty)
                    return;

                if (leftOccupation == Big3DBitMap.BlockOccupation.Full)
                {
                    if (rightOccupation == Big3DBitMap.BlockOccupation.Full)
                    {
                        MaskBlockOps.FillAll(leftWords, bx, by, bz, sizeX, sizeY, sizeZ);
                        result.SetBlockPacked(bx, by, bz, leftWords);
                        return;
                    }

                    right.CopyBlockPacked(bx, by, bz, rightWords);
                    result.SetBlockPacked(bx, by, bz, rightWords);
                    return;
                }

                if (rightOccupation == Big3DBitMap.BlockOccupation.Full)
                {
                    left.CopyBlockPacked(bx, by, bz, leftWords);
                    result.SetBlockPacked(bx, by, bz, leftWords);
                    return;
                }

                left.CopyBlockPacked(bx, by, bz, leftWords);
                right.CopyBlockPacked(bx, by, bz, rightWords);
                MaskBlockOps.And(leftWords, rightWords);
                result.SetBlockPacked(bx, by, bz, leftWords);
                return;

            case MaskBooleanOperation.Subtract:
                if (leftOccupation == Big3DBitMap.BlockOccupation.Empty ||
                    rightOccupation == Big3DBitMap.BlockOccupation.Full)
                    return;

                if (rightOccupation == Big3DBitMap.BlockOccupation.Empty)
                {
                    left.CopyBlockPacked(bx, by, bz, leftWords);
                    result.SetBlockPacked(bx, by, bz, leftWords);
                    return;
                }

                left.CopyBlockPacked(bx, by, bz, leftWords);
                right.CopyBlockPacked(bx, by, bz, rightWords);
                MaskBlockOps.AndNot(leftWords, rightWords);
                result.SetBlockPacked(bx, by, bz, leftWords);
                return;

            case MaskBooleanOperation.ExclusiveOr:
                if (leftOccupation == Big3DBitMap.BlockOccupation.Empty &&
                    rightOccupation == Big3DBitMap.BlockOccupation.Empty)
                    return;

                if (leftOccupation == Big3DBitMap.BlockOccupation.Full &&
                    rightOccupation == Big3DBitMap.BlockOccupation.Full)
                    return;

                if (leftOccupation == Big3DBitMap.BlockOccupation.Empty)
                {
                    right.CopyBlockPacked(bx, by, bz, rightWords);
                    result.SetBlockPacked(bx, by, bz, rightWords);
                    return;
                }

                if (rightOccupation == Big3DBitMap.BlockOccupation.Empty)
                {
                    left.CopyBlockPacked(bx, by, bz, leftWords);
                    result.SetBlockPacked(bx, by, bz, leftWords);
                    return;
                }

                left.CopyBlockPacked(bx, by, bz, leftWords);
                right.CopyBlockPacked(bx, by, bz, rightWords);
                MaskBlockOps.Xor(leftWords, rightWords);
                result.SetBlockPacked(bx, by, bz, leftWords);
                return;

            default:
                throw new ArgumentOutOfRangeException(nameof(operation), operation, "Unknown mask operation.");
        }
    }
}
