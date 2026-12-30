using Layeron.App.Tools.Editing;
using Layeron.Big3DArray;
using Layeron.Contracts;
using Layeron.Core.Masks;
using Layeron.Storage.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Layeron.App.Test;

[TestClass]
public sealed class MaskEditingCoreTests
{
    [TestMethod]
    public void Threshold_engine_uses_inclusive_integer_bounds_for_16_bit()
    {
        var volume = new Big3DArray<ushort>(8, 8, 2);
        volume.Fill((x, _, _) => (ushort)(x * 100));
        using var cts = new CancellationTokenSource();
        var mask = ThresholdEngine.CreateMask(volume, 100, 300, cts.Token);
        Assert.IsTrue(mask[1, 0, 0]);
        Assert.IsTrue(mask[2, 0, 0]);
        Assert.IsTrue(mask[3, 0, 0]);
        Assert.IsFalse(mask[0, 0, 0]);
        Assert.IsFalse(mask[4, 0, 0]);
    }

    [TestMethod]
    public void Global_grow_seeds_are_independent_and_union_removes_overlap_duplicates()
    {
        var volume = new Big3DArray<byte>(12, 8, 4);
        volume.Fill((_, _, _) => (byte)0);
        // Two separate blobs, both within the 5% tolerance of 200.
        for (var x = 1; x <= 2; x++)
        for (var y = 1; y <= 2; y++)
            volume[x, y, 0] = 200;
        volume[9, 6, 0] = 200;

        var a = GlobalGrowEngine.GrowSeed(volume, 1, 1, 0, 255 * 0.05, connect26: true);
        var b = GlobalGrowEngine.GrowSeed(volume, 9, 6, 0, 255 * 0.05, connect26: true);
        var union = GlobalGrowEngine.Union([a, b], volume.X, volume.Y, volume.Z);

        Assert.IsTrue(union[1, 1, 0]);
        Assert.IsTrue(union[2, 2, 0]);
        Assert.IsTrue(union[9, 6, 0]);
        Assert.IsFalse(union[5, 5, 0]);
        Assert.IsTrue(union.OccupiedBlockCount > 0);
    }

    [TestMethod]
    public void Mask_region_grow_extracts_only_the_seed_component()
    {
        var source = new Big3DBitMap(16, 16, 4);
        for (var y = 6; y <= 9; y++)
        for (var x = 6; x <= 9; x++)
            source[x, y, 0] = true;
        source[1, 1, 0] = true;
        var result = MaskRegionGrow.Grow(source, 7, 7, 0, connect26: true);
        Assert.IsTrue(result[7, 7, 0]);
        Assert.IsTrue(result[9, 9, 0]);
        Assert.IsFalse(result[1, 1, 0]);
    }

    [TestMethod]
    public async Task Partial_multi_block_edit_roundtrips_through_flush_undo_redo_and_reopen()
    {
        var root = Path.Combine(Path.GetTempPath(), "layeron-multiblock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "multiblock.layeron");
        try
        {
            var volume = new Big3DArray<byte>(130, 70, 66); // 3 x 2 x 2 blocks
            var metadata = new VolumeMetadata(
                volume.X, volume.Y, volume.Z, PixelElementType.Byte, new PhysicalSpacing(1, 1, 1), "px");
            SqliteProjectWriter.CreateVolumeProject(path, volume, metadata);

            using (var project = SqliteProject.OpenReadWrite(path))
            using (var service = new MaskService())
            {
                await service.OpenAsync(project);
                var mask = await service.CreateAsync("Multi", unchecked((int)0x80FF0000), visible: true);
                var bitmap = await service.GetBitmapAsync(mask.Id);

                var regionA = new bool[70, 130];
                regionA[65, 70] = true; // block (bx=1, by=1, bz=0) -> z-fastest index 6
                var regionB = new bool[70, 130];
                regionB[2, 1] = true;   // block (bx=0, by=0, bz=1) -> z-fastest index 1

                var tx = new MaskEditTransaction(service, mask.Id, bitmap, "paint");
                tx.WriteSlice(SlicePlane.XY, 1, regionA, MaskWriteMode.Set);
                tx.WriteSlice(SlicePlane.XY, 64, regionB, MaskWriteMode.Set);
                var edit = tx.Commit();
                Assert.IsNotNull(edit);
                CollectionAssert.AreEquivalent(new[] { 1, 6 }, edit.Blocks.Select(block => block.BlockIndex).ToArray());

                var history = new MaskEditHistory(service);
                history.PushExecuted(edit);
                Assert.IsTrue(bitmap[70, 65, 1]);
                Assert.IsTrue(bitmap[1, 2, 64]);

                await service.FlushSavesAsync();

                Assert.IsTrue(await history.UndoAsync());
                Assert.IsFalse(bitmap[70, 65, 1]);
                Assert.IsFalse(bitmap[1, 2, 64]);
                Assert.IsTrue(await history.RedoAsync());
                Assert.IsTrue(bitmap[70, 65, 1]);
                Assert.IsTrue(bitmap[1, 2, 64]);
                await service.FlushSavesAsync();
            }

            using (var project = SqliteProject.OpenReadWrite(path))
            using (var service = new MaskService())
            {
                await service.OpenAsync(project);
                var mask = service.Masks.Single();
                var loaded = await service.GetBitmapAsync(mask.Id);
                Assert.IsTrue(loaded[70, 65, 1]);
                Assert.IsTrue(loaded[1, 2, 64]);
                Assert.IsFalse(loaded[0, 0, 0]);
            }
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [TestMethod]
    public async Task Block_edit_undo_redo_and_save_roundtrip_preserves_mask_bits()
    {
        var root = Path.Combine(Path.GetTempPath(), "layeron-edit-core-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "edit.layeron");
        try
        {
            var volume = new Big3DArray<byte>(16, 16, 4);
            volume.Fill((_, _, _) => (byte)128);
            var metadata = new VolumeMetadata(
                volume.X, volume.Y, volume.Z, PixelElementType.Byte, new PhysicalSpacing(1, 1, 1), "px");
            SqliteProjectWriter.CreateVolumeProject(path, volume, metadata);

            using (var project = SqliteProject.OpenReadWrite(path))
            using (var service = new MaskService())
            {
                await service.OpenAsync(project);
                var empty = new Big3DBitMap(16, 16, 4);
                var created = await service.CreateFromBitmapAsync("Edit", empty, unchecked((int)0x80FF0000));
                var bitmap = await service.GetBitmapAsync(created.Id);
                var history = new MaskEditHistory(service);

                var region = new bool[16, 16];
                for (var y = 2; y < 6; y++)
                for (var x = 3; x < 8; x++)
                    region[y, x] = true;

                var tx = new MaskEditTransaction(service, created.Id, bitmap, "paint");
                tx.WriteSlice(SlicePlane.XY, 1, region, MaskWriteMode.Set);
                var edit = tx.Commit();
                Assert.IsNotNull(edit);
                history.PushExecuted(edit);
                await service.FlushSavesAsync();
                Assert.IsTrue(bitmap[3, 2, 1]);
                Assert.IsFalse(bitmap[3, 2, 2]);

                Assert.IsTrue(await history.UndoAsync());
                Assert.IsFalse(bitmap[3, 2, 1]);
                Assert.IsTrue(await history.RedoAsync());
                Assert.IsTrue(bitmap[3, 2, 1]);
                await service.FlushSavesAsync();
            }

            using (var project = SqliteProject.OpenReadWrite(path))
            using (var service = new MaskService())
            {
                await service.OpenAsync(project);
                var mask = service.Masks.Single();
                var bitmap = await service.GetBitmapAsync(mask.Id);
                Assert.IsTrue(bitmap[3, 2, 1]);
                Assert.IsFalse(bitmap[3, 2, 2]);
            }
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
