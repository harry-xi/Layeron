using System;
using Layeron.App.Masks;
using Layeron.Big3DArray;
using Layeron.Plugin.Abstractions;

namespace Layeron.App.Test;

/// <summary>
/// The whole-volume mask operations the mask tools panel and the plugin mask API expose: boolean
/// combination, axis-aligned box clipping and region growing. All of them work on packed blocks, so
/// the tests pin the voxel-level semantics, the block/word boundaries and the padding invariant
/// (a block that is fully set in a partial edge block must stay "mixed", because the bits outside
/// the volume have to stay zero).
/// </summary>
[TestClass]
public sealed class MaskOperationsTests
{
    // ── Boolean ───────────────────────────────────────────────────────

    [TestMethod]
    public void Boolean_MatchesTheVoxelDefinitionsOfEveryOperation()
    {
        var left = Build(24, 24, 8, (x, y, z) => x < 16 && y < 16 && z < 4);
        var right = Build(24, 24, 8, (x, y, z) => x >= 8 && y < 20 && z is >= 2 and < 6);

        AssertMap(MaskBooleanOps.Apply(left, right, MaskBooleanOperation.Union),
            (x, y, z) => left[x, y, z] || right[x, y, z]);
        AssertMap(MaskBooleanOps.Apply(left, right, MaskBooleanOperation.Intersect),
            (x, y, z) => left[x, y, z] && right[x, y, z]);
        AssertMap(MaskBooleanOps.Apply(left, right, MaskBooleanOperation.Subtract),
            (x, y, z) => left[x, y, z] && !right[x, y, z]);
        AssertMap(MaskBooleanOps.Apply(left, right, MaskBooleanOperation.ExclusiveOr),
            (x, y, z) => left[x, y, z] ^ right[x, y, z]);
    }

    [TestMethod]
    public void Boolean_CrossesWordAndBlockBoundaries()
    {
        // Set voxels on both sides of x = 64 and at the block faces, so the shortcuts that copy or
        // combine whole blocks have to agree with the voxel definition at the seams.
        var left = Build(140, 70, 70, (x, y, z) =>
            (x is >= 60 and <= 68 && y is >= 30 and <= 34 && z is >= 30 and <= 34) ||
            (x is >= 130 and <= 139 && y is >= 60 and <= 69 && z is >= 60 and <= 69));

        var right = Build(140, 70, 70, (x, y, z) =>
            (x is >= 64 and <= 72 && y is >= 32 and <= 36 && z is >= 32 and <= 36) ||
            (x == 0 && y == 0 && z == 0));

        AssertMap(MaskBooleanOps.Apply(left, right, MaskBooleanOperation.Union),
            (x, y, z) => left[x, y, z] || right[x, y, z]);
        AssertMap(MaskBooleanOps.Apply(left, right, MaskBooleanOperation.Intersect),
            (x, y, z) => left[x, y, z] && right[x, y, z]);
        AssertMap(MaskBooleanOps.Apply(left, right, MaskBooleanOperation.Subtract),
            (x, y, z) => left[x, y, z] && !right[x, y, z]);
        AssertMap(MaskBooleanOps.Apply(left, right, MaskBooleanOperation.ExclusiveOr),
            (x, y, z) => left[x, y, z] ^ right[x, y, z]);
    }

    [TestMethod]
    public void Boolean_WithFullAndEmptyBlocksKeepsThePaddingBitsZero()
    {
        // A fully set volume smaller than one block: every block is partial in all three axes, so
        // the "all ones" shortcut must not leave the bits outside the volume set (which would make
        // the block look full although it is not).
        var full = Fill(60, 60, 60);
        var empty = new Big3DBitMap(60, 60, 60);

        var union = MaskBooleanOps.Apply(empty, full, MaskBooleanOperation.Union);
        Assert.AreEqual(0, union.GetBlockStatistics().FullBlocks,
            "a 60³ all-set volume does not fill its 64³ block, so it may not be stored as full");
        Assert.AreEqual(60L * 60 * 60, CountSet(union));

        var intersect = MaskBooleanOps.Apply(full, full, MaskBooleanOperation.Intersect);
        Assert.AreEqual(60L * 60 * 60, CountSet(intersect));

        var subtract = MaskBooleanOps.Apply(full, full, MaskBooleanOperation.Subtract);
        Assert.AreEqual(0L, CountSet(subtract));

        var xor = MaskBooleanOps.Apply(full, empty, MaskBooleanOperation.ExclusiveOr);
        Assert.AreEqual(60L * 60 * 60, CountSet(xor));
    }

    [TestMethod]
    public void Boolean_DoesNotModifyEitherInput()
    {
        var left = Build(16, 16, 16, (x, _, _) => x < 8);
        var right = Build(16, 16, 16, (x, _, _) => x >= 4);

        _ = MaskBooleanOps.Apply(left, right, MaskBooleanOperation.Union);
        _ = MaskBooleanOps.Apply(left, right, MaskBooleanOperation.Subtract);

        AssertMap(left, (x, _, _) => x < 8);
        AssertMap(right, (x, _, _) => x >= 4);
    }

    [TestMethod]
    public void Boolean_DimensionMismatchIsRejected()
    {
        var left = new Big3DBitMap(8, 8, 8);
        var right = new Big3DBitMap(8, 8, 9);

        Assert.ThrowsExactly<ArgumentException>(() =>
            MaskBooleanOps.Apply(left, right, MaskBooleanOperation.Union));
    }

    // ── Box clip ──────────────────────────────────────────────────────

    [TestMethod]
    public void Clip_KeepInsideClearsEverythingOutside()
    {
        var source = Fill(80, 80, 40);
        var box = new MaskBox(10, 20, 5, 30, 40, 25);

        var result = MaskBoxClip.Clip(source, box, MaskBoxClipMode.KeepInside);

        AssertMap(result, (x, y, z) =>
            x >= box.MinX && x <= box.MaxX &&
            y >= box.MinY && y <= box.MaxY &&
            z >= box.MinZ && z <= box.MaxZ);
    }

    [TestMethod]
    public void Clip_RemoveInsideKeepsEverythingOutside()
    {
        var source = Fill(80, 80, 40);
        var box = new MaskBox(10, 20, 5, 30, 40, 25);

        var result = MaskBoxClip.Clip(source, box, MaskBoxClipMode.RemoveInside);

        AssertMap(result, (x, y, z) => !(x >= box.MinX && x <= box.MaxX &&
                                         y >= box.MinY && y <= box.MaxY &&
                                         z >= box.MinZ && z <= box.MaxZ));
    }

    [TestMethod]
    public void Clip_BoxOutsideTheVolume_ProducesEmptyOrAnExactCopy()
    {
        var source = Build(20, 20, 20, (x, y, z) => x == y && y == z);
        var outside = new MaskBox(100, 100, 100, 200, 200, 200);

        Assert.AreEqual(0L, CountSet(MaskBoxClip.Clip(source, outside, MaskBoxClipMode.KeepInside)));
        Assert.AreEqual(CountSet(source), CountSet(MaskBoxClip.Clip(source, outside, MaskBoxClipMode.RemoveInside)));
    }

    [TestMethod]
    public void Clip_DoesNotSetPaddingBitsOnPartialEdgeBlocks()
    {
        var source = Fill(60, 60, 60);
        var box = MaskBox.ForVolume(60, 60, 60);

        var result = MaskBoxClip.Clip(source, box, MaskBoxClipMode.KeepInside);

        Assert.AreEqual(60L * 60 * 60, CountSet(result));
        Assert.AreEqual(0, result.GetBlockStatistics().FullBlocks);
    }

    // ── Region grow ───────────────────────────────────────────────────

    [TestMethod]
    public void Grow_ExtractsOnlyTheComponentContainingTheSeed()
    {
        var source = Build(12, 10, 8, (x, y, z) =>
            (x is >= 1 and <= 3 && y is >= 1 and <= 3 && z is >= 1 and <= 3) ||
            (x >= 8 && y >= 6));

        var result = MaskRegionGrow.Grow(source, 2, 2, 2, connect26: true);

        Assert.IsTrue(result[1, 1, 1]);
        Assert.IsTrue(result[3, 3, 3]);
        Assert.IsFalse(result[8, 6, 0]);
        Assert.AreEqual(27L, CountSet(result), "only the first 3x3x3 blob belongs to the seed's component");
        Assert.AreEqual(27L + 4 * 4 * 8, CountSet(source), "the source must not be modified");
    }

    [TestMethod]
    public void Grow_HonoursSixVersusTwentySixConnectivity()
    {
        var source = new Big3DBitMap(8, 8, 8);
        source[4, 4, 4] = true;
        source[5, 5, 4] = true;

        var six = MaskRegionGrow.Grow(source, 4, 4, 4, connect26: false);
        var twentySix = MaskRegionGrow.Grow(source, 4, 4, 4, connect26: true);

        Assert.AreEqual(1L, CountSet(six), "a diagonal neighbour is not 6-connected");
        Assert.AreEqual(2L, CountSet(twentySix), "26-connectivity reaches the diagonal neighbour");
    }

    [TestMethod]
    public void Grow_CrossesBlockAndWordBoundaries()
    {
        var source = new Big3DBitMap(130, 70, 70);
        source[63, 10, 10] = true;
        source[64, 10, 10] = true;
        source[10, 63, 10] = true;
        source[10, 64, 10] = true;
        source[10, 10, 63] = true;
        source[10, 10, 64] = true;
        source[64, 64, 64] = true;

        var result = MaskRegionGrow.Grow(source, 63, 10, 10, connect26: false);

        Assert.IsTrue(result[64, 10, 10]);
        Assert.AreEqual(2L, CountSet(result), "only the X-seam pair is 6-connected to the seed");

        var twentySix = MaskRegionGrow.Grow(source, 63, 10, 10, connect26: true);
        Assert.AreEqual(2L, CountSet(twentySix), "the other seams are far from the seed, not diagonal to it");
    }

    [TestMethod]
    public void Grow_FindsARunThatCrossesAWordBoundary()
    {
        var source = new Big3DBitMap(200, 10, 10);
        for (var x = 60; x <= 70; x++)
            source[x, 5, 5] = true;

        var fromRight = MaskRegionGrow.Grow(source, 70, 5, 5, connect26: false);

        Assert.AreEqual(11L, CountSet(fromRight), "the whole run belongs to the component");
        Assert.IsTrue(fromRight[60, 5, 5]);
        Assert.IsTrue(fromRight[63, 5, 5]);
        Assert.IsTrue(fromRight[64, 5, 5]);
    }

    [TestMethod]
    public void Grow_EmptyMaskOrOutsideSeed_ProducesAnEmptyMap()
    {
        var source = new Big3DBitMap(8, 8, 8);

        var empty = MaskRegionGrow.Grow(source, 0, 0, 0, connect26: true);
        var outside = MaskRegionGrow.Grow(source, -1, 0, 0, connect26: true);

        Assert.AreEqual(0L, CountSet(empty));
        Assert.AreEqual(0L, CountSet(outside));
        Assert.AreEqual(8, empty.SizeX);
        Assert.AreEqual(8, outside.SizeZ);
    }

    [TestMethod]
    public void Grow_SeedOnAnUnsetVoxel_ProducesAnEmptyMap()
    {
        var source = new Big3DBitMap(8, 8, 8);
        source[3, 3, 3] = true;

        Assert.AreEqual(0L, CountSet(MaskRegionGrow.Grow(source, 4, 4, 4, connect26: true)));
    }

    [TestMethod]
    public void Grow_MatchesABruteForceWalkOnARandomMask()
    {
        var random = new Random(20261214);
        var source = Build(37, 41, 29, (_, _, _) => random.NextDouble() < 0.28);
        source[18, 20, 14] = true;

        foreach (var connect26 in new[] { false, true })
        {
            var expected = BruteForceGrow(source, 18, 20, 14, connect26);
            var actual = MaskRegionGrow.Grow(source, 18, 20, 14, connect26);

            Assert.AreEqual(CountSet(expected), CountSet(actual), connect26 ? "26-connected size" : "6-connected size");
            AssertMap(actual, (x, y, z) => expected[x, y, z]);
        }
    }

    [TestMethod]
    public void Grow_SparseFallbackMatchesThePackedPath()
    {
        var random = new Random(7);
        var source = Build(70, 66, 65, (_, _, _) => random.NextDouble() < 0.2);
        source[35, 33, 32] = true;

        foreach (var connect26 in new[] { false, true })
        {
            var expected = MaskRegionGrow.Grow(source, 35, 33, 32, connect26);
            var fallback = MaskRegionGrow.GrowSparseForTest(source, 35, 33, 32, connect26);

            Assert.AreEqual(CountSet(expected), CountSet(fallback));
            AssertMap(fallback, (x, y, z) => expected[x, y, z]);
        }
    }

    [TestMethod]
    public void Grow_DoesNotSetPaddingBitsWhenTheComponentFillsTheVolume()
    {
        var source = Fill(60, 60, 60);

        var result = MaskRegionGrow.Grow(source, 30, 30, 30, connect26: true);

        Assert.AreEqual(60L * 60 * 60, CountSet(result));
        Assert.AreEqual(0, result.GetBlockStatistics().FullBlocks,
            "the component never reaches the padding bits, so no block may be stored as full");
    }

    // ── Helpers ───────────────────────────────────────────────────────

    private static Big3DBitMap Build(int sizeX, int sizeY, int sizeZ, Func<int, int, int, bool> set)
    {
        var map = new Big3DBitMap(sizeX, sizeY, sizeZ);
        for (var z = 0; z < sizeZ; z++)
        for (var y = 0; y < sizeY; y++)
        for (var x = 0; x < sizeX; x++)
            if (set(x, y, z))
                map[x, y, z] = true;

        return map;
    }

    private static Big3DBitMap Fill(int sizeX, int sizeY, int sizeZ) => Build(sizeX, sizeY, sizeZ, (_, _, _) => true);

    private static void AssertMap(Big3DBitMap map, Func<int, int, int, bool> expected)
    {
        for (var z = 0; z < map.SizeZ; z++)
        for (var y = 0; y < map.SizeY; y++)
        for (var x = 0; x < map.SizeX; x++)
        {
            if (map[x, y, z] != expected(x, y, z))
                Assert.Fail($"voxel ({x}, {y}, {z}) is {map[x, y, z]}, expected {expected(x, y, z)}");
        }
    }

    private static long CountSet(Big3DBitMap map)
    {
        long count = 0;
        for (var z = 0; z < map.SizeZ; z++)
        for (var y = 0; y < map.SizeY; y++)
        for (var x = 0; x < map.SizeX; x++)
            if (map[x, y, z])
                count++;

        return count;
    }

    /// <summary>Deliberately naive 3D flood fill used as the oracle for the run-based search.</summary>
    private static Big3DBitMap BruteForceGrow(Big3DBitMap source, int seedX, int seedY, int seedZ, bool connect26)
    {
        var result = new Big3DBitMap(source.SizeX, source.SizeY, source.SizeZ);
        var queue = new Queue<(int X, int Y, int Z)>();
        result[seedX, seedY, seedZ] = true;
        queue.Enqueue((seedX, seedY, seedZ));

        while (queue.Count > 0)
        {
            var (x, y, z) = queue.Dequeue();
            for (var dz = -1; dz <= 1; dz++)
            for (var dy = -1; dy <= 1; dy++)
            for (var dx = -1; dx <= 1; dx++)
            {
                var moves = (dx != 0 ? 1 : 0) + (dy != 0 ? 1 : 0) + (dz != 0 ? 1 : 0);
                if (moves == 0 || (!connect26 && moves > 1))
                    continue;

                var nx = x + dx;
                var ny = y + dy;
                var nz = z + dz;
                if ((uint)nx >= (uint)source.SizeX || (uint)ny >= (uint)source.SizeY || (uint)nz >= (uint)source.SizeZ)
                    continue;
                if (!source[nx, ny, nz] || result[nx, ny, nz])
                    continue;

                result[nx, ny, nz] = true;
                queue.Enqueue((nx, ny, nz));
            }
        }

        return result;
    }
}
