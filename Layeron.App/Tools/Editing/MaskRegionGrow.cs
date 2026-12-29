using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Layeron.Big3DArray;

namespace Layeron.App.Tools.Editing;

/// <summary>
/// Extracts the mask component connected to a seed voxel. Region growing works on the mask itself:
/// a candidate is accepted when it is set in the source and reachable from the seed through 6- or
/// 26-connected voxels. The volume's grey values are deliberately not consulted.
/// <para>
/// The fast path flattens the mask into packed 64-bit rows and grows whole horizontal <em>runs</em>
/// instead of single voxels: one queue entry covers a contiguous set of set bits, and dequeuing it
/// scans the neighbouring rows with word bit operations. A 28-million-voxel component that takes
/// seconds to walk voxel by voxel finishes in a couple of hundred milliseconds this way, which is
/// fast enough that the operation needs no progress reporting. Volumes whose packed form would not
/// fit the memory budget fall back to the sparse block walk, which needs no volume-sized buffer.
/// </para>
/// </summary>
public static class MaskRegionGrow
{
    /// <summary>Largest packed buffer the run-based path may allocate, per array (source + visited).</summary>
    private const long MaxPackedBytes = 256L * 1024 * 1024;

    /// <summary>How many runs are dequeued between cancellation checks.</summary>
    private const long RunCheckInterval = 4096;

    private static readonly (int X, int Y, int Z)[] Neighbours6 =
    [
        (-1, 0, 0), (1, 0, 0),
        (0, -1, 0), (0, 1, 0),
        (0, 0, -1), (0, 0, 1)
    ];

    private static readonly (int X, int Y, int Z)[] Neighbours26 = BuildNeighbours26();

    /// <summary>
    /// Returns a new map containing exactly the connected component that contains the seed. The
    /// source is never modified. An out-of-bounds seed, or a seed where the source is not set,
    /// produces an empty map with the source's dimensions.
    /// </summary>
    /// <param name="source">Mask to grow in; read-only.</param>
    /// <param name="seedX">Seed voxel X index.</param>
    /// <param name="seedY">Seed voxel Y index.</param>
    /// <param name="seedZ">Seed voxel Z index.</param>
    /// <param name="connect26">True for 26-connectivity, false for 6-connectivity.</param>
    /// <param name="ct">Cancellation token; the search stops between runs.</param>
    public static Big3DBitMap Grow(
        Big3DBitMap source,
        int seedX,
        int seedY,
        int seedZ,
        bool connect26,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        if ((uint)seedX >= (uint)source.SizeX ||
            (uint)seedY >= (uint)source.SizeY ||
            (uint)seedZ >= (uint)source.SizeZ ||
            !source[seedX, seedY, seedZ])
        {
            return new Big3DBitMap(source.SizeX, source.SizeY, source.SizeZ);
        }

        var wordsPerRow = (source.SizeX + Big3DBitMap.BlockEdge - 1) >> 6;
        var packedBytes = (long)wordsPerRow * source.SizeY * source.SizeZ * sizeof(ulong);

        return packedBytes <= MaxPackedBytes
            ? GrowPacked(source, seedX, seedY, seedZ, connect26, wordsPerRow, ct)
            : GrowBlocks(source, seedX, seedY, seedZ, connect26, ct);
    }

    // ── Run-based path ────────────────────────────────────────────────

    private readonly record struct Run(int Z, int Y, int X0, int X1)
    {
        public bool IsEmpty => X1 < X0;
    }

    private static Big3DBitMap GrowPacked(
        Big3DBitMap source,
        int seedX,
        int seedY,
        int seedZ,
        bool connect26,
        int wordsPerRow,
        CancellationToken ct)
    {
        var sizeX = source.SizeX;
        var sizeY = source.SizeY;
        var sizeZ = source.SizeZ;
        var planeWords = wordsPerRow * sizeY;

        // Two packed words per mask row: the input snapshot and the visited set. Both are released
        // as soon as the component is written into the result map.
        var src = new ulong[(long)planeWords * sizeZ];
        var visited = new ulong[src.Length];

        LoadPacked(source, src, wordsPerRow, ct);

        var extent = connect26 ? 1 : 0;
        var queue = new Queue<Run>();
        var runs = 0L;
        var nextCheck = RunCheckInterval;

        var seedRow = ((long)seedZ * sizeY + seedY) * wordsPerRow;
        var seed = Expand(src, visited, seedRow, wordsPerRow, sizeX, seedZ, seedY, seedX);
        if (!seed.IsEmpty)
            queue.Enqueue(seed);

        while (queue.Count > 0)
        {
            if (++runs >= nextCheck)
            {
                nextCheck += RunCheckInterval;
                ct.ThrowIfCancellationRequested();
            }

            var run = queue.Dequeue();

            for (var dz = -1; dz <= 1; dz++)
            {
                for (var dy = -1; dy <= 1; dy++)
                {
                    if (dz == 0 && dy == 0)
                        continue;

                    // 6-connectivity only crosses a face, so a row that differs in both Y and Z is
                    // out of reach.
                    if (!connect26 && dz != 0 && dy != 0)
                        continue;

                    var nz = run.Z + dz;
                    var ny = run.Y + dy;
                    if ((uint)nz >= (uint)sizeZ || (uint)ny >= (uint)sizeY)
                        continue;

                    // 26-connectivity reaches one voxel diagonally, which widens the scanned span;
                    // 6-connectivity needs the neighbour row to overlap the run exactly.
                    var lo = Math.Max(run.X0 - extent, 0);
                    var hi = Math.Min(run.X1 + extent, sizeX - 1);
                    var rowBase = ((long)nz * sizeY + ny) * wordsPerRow;

                    for (var word = lo >> 6; word <= hi >> 6; word++)
                    {
                        var mask = RangeMask(word, lo, hi);
                        long wordBase = word << 6;

                        while (true)
                        {
                            var bits = src[rowBase + word] & ~visited[rowBase + word] & mask;
                            if (bits == 0)
                                break;

                            var x = (int)wordBase + BitOperations.TrailingZeroCount(bits);
                            var bit = 1UL << (x & 63);
                            var next = Expand(src, visited, rowBase, wordsPerRow, sizeX, nz, ny, x);
                            if (next.IsEmpty)
                            {
                                // Defensive: a voxel that vanished between the bit test and the
                                // expansion must not wedge the scan on the same word.
                                mask &= ~bit;
                                continue;
                            }

                            queue.Enqueue(next);
                        }
                    }
                }
            }
        }

        ct.ThrowIfCancellationRequested();

        var result = new Big3DBitMap(sizeX, sizeY, sizeZ);
        StorePacked(result, visited, wordsPerRow, ct);
        return result;
    }

    /// <summary>
    /// Marks the whole horizontal run of set, unvisited bits around (z, y, x) as visited and returns
    /// it. Returns an empty run when the voxel is not set or already visited.
    /// </summary>
    private static Run Expand(
        ulong[] src,
        ulong[] visited,
        long rowBase,
        int wordsPerRow,
        int sizeX,
        int z,
        int y,
        int x)
    {
        var wordIndex = x >> 6;
        var word = rowBase + wordIndex;
        var bit = 1UL << (x & 63);
        var empty = new Run(z, y, 1, 0);

        if ((src[word] & bit) == 0)
            return empty;

        var bits = src[word] & ~visited[word];
        if ((bits & bit) == 0)
            return empty;

        // Walk outwards from the seed bit inside this word.
        var left = bit;
        while (true)
        {
            var next = left >> 1;
            if (next == 0 || (bits & next) == 0)
                break;
            left = next;
        }

        var right = bit;
        while (true)
        {
            var next = right << 1;
            if (next == 0 || (bits & next) == 0)
                break;
            right = next;
        }

        var mask = ((right == 1UL << 63 ? ulong.MaxValue : (right << 1) - 1)) & ~(left - 1);
        visited[word] |= mask;

        var startX = (wordIndex << 6) + BitOperations.TrailingZeroCount(mask);
        var endX = (wordIndex << 6) + 63 - BitOperations.LeadingZeroCount(mask);

        // A run can continue in the previous / next word of the same row.
        while ((startX & 63) == 0 && (startX >> 6) > 0)
        {
            var previous = rowBase + (startX >> 6) - 1;
            var more = src[previous] & ~visited[previous];
            if ((more & (1UL << 63)) == 0)
                break;

            var run = 0UL;
            var m = 1UL << 63;
            while (m != 0 && (more & m) != 0)
            {
                run |= m;
                m >>= 1;
            }

            visited[previous] |= run;
            startX -= BitOperations.PopCount(run);
        }

        while ((endX & 63) == 63 && (endX >> 6) + 1 < wordsPerRow)
        {
            var next = rowBase + (endX >> 6) + 1;
            var more = src[next] & ~visited[next];
            if ((more & 1) == 0)
                break;

            var run = 0UL;
            var m = 1UL;
            while (m != 0 && (more & m) != 0)
            {
                run |= m;
                m <<= 1;
            }

            visited[next] |= run;
            endX += BitOperations.PopCount(run);
        }

        if (endX >= sizeX)
            endX = sizeX - 1;

        return new Run(z, y, startX, endX);
    }

    private static ulong RangeMask(int word, int lo, int hi)
    {
        var first = word << 6;
        var a = Math.Max(lo - first, 0);
        var b = Math.Min(hi - first, 63);
        if (a > b)
            return 0;

        var lower = a == 0 ? ulong.MaxValue : ulong.MaxValue << a;
        var upper = b == 63 ? ulong.MaxValue : (1UL << (b + 1)) - 1;
        return lower & upper;
    }

    /// <summary>Copies the mask into its packed flat form, block plane by block plane.</summary>
    private static void LoadPacked(
        Big3DBitMap source,
        ulong[] destination,
        int wordsPerRow,
        CancellationToken ct)
    {
        var sizeY = source.SizeY;
        var sizeZ = source.SizeZ;

        Parallel.For(
            0,
            source.BlocksZ,
            new ParallelOptions { CancellationToken = ct },
            bz =>
            {
                var blockWords = new ulong[Big3DBitMap.BlockWordCount];
                var z0 = bz * Big3DBitMap.BlockEdge;
                var zCount = Math.Min(Big3DBitMap.BlockEdge, sizeZ - z0);

                for (var by = 0; by < source.BlocksY; by++)
                {
                    var y0 = by * Big3DBitMap.BlockEdge;
                    var yCount = Math.Min(Big3DBitMap.BlockEdge, sizeY - y0);

                    for (var bx = 0; bx < source.BlocksX; bx++)
                    {
                        var occupation = source.GetBlockOccupation(bx, by, bz);
                        if (occupation == Big3DBitMap.BlockOccupation.Empty)
                            continue;

                        if (occupation == Big3DBitMap.BlockOccupation.Full)
                        {
                            // A fully set block still has to become rows of ones; the flat row is
                            // the only place where the padded X bits differ between blocks.
                            var wordMask = MaskBlockOps.XWordMask(bx, source.SizeX);
                            for (var lz = 0; lz < zCount; lz++)
                            for (var ly = 0; ly < yCount; ly++)
                                destination[((long)(z0 + lz) * sizeY + y0 + ly) * wordsPerRow + bx] = wordMask;
                            continue;
                        }

                        source.CopyBlockPacked(bx, by, bz, blockWords);
                        for (var lz = 0; lz < zCount; lz++)
                        for (var ly = 0; ly < yCount; ly++)
                            destination[((long)(z0 + lz) * sizeY + y0 + ly) * wordsPerRow + bx] = blockWords[(lz << 6) | ly];
                    }
                }
            });
    }

    /// <summary>Writes the packed visited set back into a block map, block plane by block plane.</summary>
    private static void StorePacked(
        Big3DBitMap destination,
        ulong[] visited,
        int wordsPerRow,
        CancellationToken ct)
    {
        var sizeY = destination.SizeY;
        var sizeZ = destination.SizeZ;

        Parallel.For(
            0,
            destination.BlocksZ,
            new ParallelOptions { CancellationToken = ct },
            bz =>
            {
                var blockWords = new ulong[Big3DBitMap.BlockWordCount];
                var z0 = bz * Big3DBitMap.BlockEdge;
                var zCount = Math.Min(Big3DBitMap.BlockEdge, sizeZ - z0);

                for (var by = 0; by < destination.BlocksY; by++)
                {
                    var y0 = by * Big3DBitMap.BlockEdge;
                    var yCount = Math.Min(Big3DBitMap.BlockEdge, sizeY - y0);

                    for (var bx = 0; bx < destination.BlocksX; bx++)
                    {
                        Array.Clear(blockWords);
                        var any = false;

                        for (var lz = 0; lz < zCount; lz++)
                        {
                            for (var ly = 0; ly < yCount; ly++)
                            {
                                var row = ((long)(z0 + lz) * sizeY + y0 + ly) * wordsPerRow;
                                var value = visited[row + bx];
                                blockWords[(lz << 6) | ly] = value;
                                if (value != 0)
                                    any = true;
                            }
                        }

                        if (any)
                            destination.SetBlockPacked(bx, by, bz, blockWords);
                    }
                }
            });
    }

    // ── Sparse fallback ───────────────────────────────────────────────

    /// <summary>Test seam: runs the sparse block walk directly, bypassing the packed-size choice.</summary>
    internal static Big3DBitMap GrowSparseForTest(
        Big3DBitMap source,
        int seedX,
        int seedY,
        int seedZ,
        bool connect26,
        CancellationToken ct = default) =>
        GrowBlocks(source, seedX, seedY, seedZ, connect26, ct);

    /// <summary>
    /// Voxel-by-voxel walk over the sparse block map. Used only when the packed snapshot would not
    /// fit the budget; it allocates nothing proportional to the volume, but is roughly an order of
    /// magnitude slower on a big component.
    /// </summary>
    private static Big3DBitMap GrowBlocks(
        Big3DBitMap source,
        int seedX,
        int seedY,
        int seedZ,
        bool connect26,
        CancellationToken ct)
    {
        var sizeX = source.SizeX;
        var sizeY = source.SizeY;
        var sizeZ = source.SizeZ;
        var result = new Big3DBitMap(sizeX, sizeY, sizeZ);
        var neighbours = connect26 ? Neighbours26 : Neighbours6;
        var queue = new Queue<long>();

        result[seedX, seedY, seedZ] = true;
        queue.Enqueue(Index(seedX, seedY, seedZ, sizeX, sizeY));

        var visited = 0L;

        while (queue.Count > 0)
        {
            if ((visited++ & 0x1FFF) == 0)
                ct.ThrowIfCancellationRequested();

            var index = queue.Dequeue();
            var x = (int)(index % sizeX);
            var rest = index / sizeX;
            var y = (int)(rest % sizeY);
            var z = (int)(rest / sizeY);

            foreach (var (dx, dy, dz) in neighbours)
            {
                var nx = x + dx;
                var ny = y + dy;
                var nz = z + dz;
                if ((uint)nx >= (uint)sizeX || (uint)ny >= (uint)sizeY || (uint)nz >= (uint)sizeZ)
                    continue;
                if (!source[nx, ny, nz] || result[nx, ny, nz])
                    continue;

                result[nx, ny, nz] = true;
                queue.Enqueue(Index(nx, ny, nz, sizeX, sizeY));
            }
        }

        return result;
    }

    private static long Index(int x, int y, int z, int sizeX, int sizeY) =>
        ((long)z * sizeY + y) * sizeX + x;

    private static (int X, int Y, int Z)[] BuildNeighbours26()
    {
        var neighbours = new List<(int X, int Y, int Z)>(26);
        for (var z = -1; z <= 1; z++)
        for (var y = -1; y <= 1; y++)
        for (var x = -1; x <= 1; x++)
        {
            if (x != 0 || y != 0 || z != 0)
                neighbours.Add((x, y, z));
        }

        return [.. neighbours];
    }
}
