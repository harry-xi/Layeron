using System.IO.Compression;
using System.Text;
using Layeron.Big3DArray;
using Layeron.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Layeron.Storage.Sqlite.Test;

[TestClass]
public sealed class LegacyProjectImportTests
{
    private string _directory = "";

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(
            Path.GetTempPath(),
            "layeron-legacy-import-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [TestMethod]
    public void Imports_raw_byte_volume_with_compressed_and_legacy_masks()
    {
        var sourceDir = Path.Combine(_directory, "legacy");
        Directory.CreateDirectory(sourceDir);

        var volume = new Big3DArray<byte>(130, 66, 65);
        for (var z = 0; z < volume.Z; z++)
        for (var y = 0; y < volume.Y; y++)
        for (var x = 0; x < volume.X; x++)
            volume[x, y, z] = (byte)((x * 7 + y * 13 + z * 29) & 0xFF);
        var volumePath = Path.Combine(sourceDir, "volume.b3d");
        volume.Save(volumePath, VolumeCompression.None);

        // Same internal name on purpose: legacy projects allow duplicate mask names.
        var firstBitmap = new Big3DBitMap(130, 66, 65);
        firstBitmap[1, 2, 3] = true;
        firstBitmap[64, 0, 0] = true;
        firstBitmap[0, 64, 0] = true;
        firstBitmap[0, 0, 64] = true;
        firstBitmap[129, 65, 64] = true;
        var full = new ulong[Big3DBitMap.BlockWordCount];
        Array.Fill(full, ulong.MaxValue);
        firstBitmap.SetBlockPacked(2, 1, 1, full);
        firstBitmap.SetBlockPacked(0, 0, 1, full);
        // Clear one bit so the full block becomes mixed (state 2).
        firstBitmap[0, 0, 64] = false;
        firstBitmap[1, 0, 64] = true;
        var firstPath = Path.Combine(sourceDir, "masks", "first.b3m");
        WriteLegacyMask(firstPath, "Shared Name", firstBitmap, 255, 0, 0, 102, visible: true, compressed: true);

        var secondBitmap = new Big3DBitMap(130, 66, 65);
        secondBitmap[130 - 1, 65, 1] = true;
        secondBitmap[70, 65, 1] = true;
        secondBitmap[64, 64, 64] = true;
        var secondPath = Path.Combine(sourceDir, "nested", "second.b3m");
        WriteLegacyMask(secondPath, "Shared Name", secondBitmap, 10, 20, 30, 255, visible: false, compressed: false);

        var sourceHashes = new[] { volumePath, firstPath, secondPath }
            .ToDictionary(path => path, File.ReadAllBytes);

        var info = LegacyProjectInspector.Inspect(sourceDir);
        Assert.AreEqual(sourceDir, info.SourceDirectory);
        Assert.AreEqual(volumePath, info.Volume.Path);
        Assert.AreEqual(PixelElementType.Byte, info.Volume.ElementType);
        Assert.AreEqual((130, 66, 65), (info.Volume.Width, info.Volume.Height, info.Volume.Depth));
        Assert.AreEqual((3, 2, 2), (info.Volume.BlocksX, info.Volume.BlocksY, info.Volume.BlocksZ));
        Assert.IsFalse(info.Volume.IsCompressed);
        Assert.AreEqual(2, info.Masks.Count);
        Assert.AreEqual(firstPath, info.Masks[0].Path);
        Assert.AreEqual("Shared Name", info.Masks[0].Name);
        Assert.AreEqual(255, info.Masks[0].R);
        Assert.AreEqual(102, info.Masks[0].A);
        Assert.IsTrue(info.Masks[0].Visible);
        Assert.IsTrue(info.Masks[0].IsCompressed);
        Assert.AreEqual(secondPath, info.Masks[1].Path);
        Assert.IsFalse(info.Masks[1].Visible);
        Assert.IsFalse(info.Masks[1].IsCompressed);
        Assert.AreEqual(12 + 12 + 12, info.TotalBlockCount);

        var target = Path.Combine(_directory, "out", "converted.layeron");
        var events = new List<LegacyImportProgress>();
        var result = LegacyProjectImporter.Import(
            info,
            target,
            overwrite: false,
            progress: new SynchronousProgress(events.Add));

        Assert.AreEqual(Path.GetFullPath(target), result.TargetPath);
        Assert.AreEqual(2, result.MaskCount);
        Assert.AreEqual(12, result.VolumeBlocks);
        Assert.IsTrue(result.StoredMaskBlocks > 0);
        Assert.AreEqual(info.TotalFileBytes, result.SourceBytes);
        Assert.IsTrue(File.Exists(target));
        Assert.IsFalse(File.Exists(target + ".tmp"));
        Assert.IsFalse(File.Exists(target + "-wal"));
        Assert.IsFalse(File.Exists(target + "-shm"));
        Assert.IsTrue(events.Count > 0);
        Assert.AreEqual(1.0, events[^1].Fraction);
        Assert.IsTrue(events.Any(e => e.Stage == LegacyImportStage.WritingVolume));
        Assert.IsTrue(events.Any(e => e.Stage == LegacyImportStage.WritingMasks));
        Assert.IsTrue(events.Any(e => e.Stage == LegacyImportStage.Finalizing));

        // Source files remain untouched.
        foreach (var (path, expectedBytes) in sourceHashes)
            CollectionAssert.AreEqual(expectedBytes, File.ReadAllBytes(path));

        using (var project = SqliteProject.OpenReadOnly(target))
        {
            var metadata = project.ReadVolumeMetadata();
            Assert.AreEqual(PixelElementType.Byte, metadata.ElementType);
            Assert.AreEqual((130, 66, 65), (metadata.Width, metadata.Height, metadata.Depth));
            Assert.AreEqual(PhysicalSpacing.Unit, metadata.Spacing);
            Assert.IsNull(metadata.Unit);
            Assert.AreEqual(1, project.Volexes.Count);
            Assert.AreEqual("volume", project.Volexes[0].Name);
            Assert.AreEqual(BlockOrder.XFastest, project.Volexes[0].BlockOrder);
            Assert.AreEqual(BlockCompression.None, project.Volexes[0].Compression);

            AssertVolumesEqual(volume, project.LoadVolume());

            var masks = project.ReadMasks();
            Assert.AreEqual(2, masks.Count);
            Assert.AreEqual("Shared Name", masks[0].Name);
            Assert.AreEqual(unchecked((int)0x66FF0000), masks[0].ColorArgb);
            Assert.IsTrue(masks[0].Visible);
            Assert.AreEqual("Shared Name", masks[1].Name);
            Assert.AreEqual(unchecked((int)0xFF0A141E), masks[1].ColorArgb);
            Assert.IsFalse(masks[1].Visible);

            AssertBitMapsEqual(firstBitmap, project.LoadMask(masks[0].Id));
            AssertBitMapsEqual(secondBitmap, project.LoadMask(masks[1].Id));
        }

        using (var connection = new SqliteConnection($"Data Source={target}"))
        {
            connection.Open();
            Assert.AreEqual(12L, Scalar(connection, "SELECT count(*) FROM volex_blocks"));
            Assert.AreEqual(8L, Scalar(connection, "SELECT count(*) FROM mask_blocks"));
            Assert.AreEqual("1", Scalar(connection, "SELECT value FROM meta WHERE key='import.completed'"));
            Assert.AreEqual("2", Scalar(connection, "SELECT value FROM meta WHERE key='import.mask_count'"));
        }
    }

    [TestMethod]
    public void Imports_gzip_ushort_volume_without_masks()
    {
        var sourceDir = Path.Combine(_directory, "legacy-gzip");
        Directory.CreateDirectory(sourceDir);
        var volume = new Big3DArray<ushort>(70, 3, 2);
        for (var z = 0; z < volume.Z; z++)
        for (var y = 0; y < volume.Y; y++)
        for (var x = 0; x < volume.X; x++)
            volume[x, y, z] = (ushort)((x * 1000 + y * 100 + z * 7) & 0xFFFF);
        volume.Save(Path.Combine(sourceDir, "volume.b3d"), VolumeCompression.GZip);

        var info = LegacyProjectInspector.Inspect(sourceDir);
        Assert.AreEqual(PixelElementType.UInt16, info.Volume.ElementType);
        Assert.IsTrue(info.Volume.IsCompressed);
        Assert.AreEqual(0, info.Masks.Count);

        var target = Path.Combine(_directory, "gzip.layeron");
        var events = new List<LegacyImportProgress>();
        var result = LegacyProjectImporter.Import(info, target, progress: new SynchronousProgress(events.Add));
        Assert.AreEqual(0, result.MaskCount);

        using var project = SqliteProject.OpenReadOnly(target);
        Assert.AreEqual(PixelElementType.UInt16, project.ReadVolumeMetadata().ElementType);
        AssertVolumesEqual(volume, project.LoadVolume());
        Assert.AreEqual(0, project.ReadMasks().Count);
    }

    [TestMethod]
    public void Inspector_rejects_mask_dimension_mismatch_with_file_name()
    {
        var sourceDir = Path.Combine(_directory, "mismatch");
        Directory.CreateDirectory(sourceDir);
        new Big3DArray<byte>(4, 3, 2).Save(Path.Combine(sourceDir, "volume.b3d"));

        var badPath = Path.Combine(sourceDir, "wrong.b3m");
        var wrong = new Big3DBitMap(5, 3, 2);
        wrong[4, 2, 1] = true;
        WriteLegacyMask(badPath, "Wrong", wrong, 1, 2, 3, 4, visible: true, compressed: true);

        var ex = Assert.Throws<InvalidDataException>(() => LegacyProjectInspector.Inspect(sourceDir));
        StringAssert.Contains(ex.Message, badPath);
        StringAssert.Contains(ex.Message, "do not match volume dimensions");
    }

    [TestMethod]
    public void Importer_refuses_overwrite_by_default_and_replaces_when_allowed()
    {
        var sourceDir = Path.Combine(_directory, "overwrite");
        Directory.CreateDirectory(sourceDir);
        var volume = new Big3DArray<byte>(4, 3, 2);
        volume[3, 2, 1] = 42;
        volume.Save(Path.Combine(sourceDir, "volume.b3d"));
        var info = LegacyProjectInspector.Inspect(sourceDir);

        var target = Path.Combine(_directory, "existing.layeron");
        File.WriteAllBytes(target, "keep me"u8.ToArray());

        var ex = Assert.Throws<IOException>(() =>
            LegacyProjectImporter.Import(info, target, overwrite: false));
        StringAssert.Contains(ex.Message, "already exists");
        CollectionAssert.AreEqual("keep me"u8.ToArray(), File.ReadAllBytes(target));

        var result = LegacyProjectImporter.Import(info, target, overwrite: true);
        Assert.AreEqual(Path.GetFullPath(target), result.TargetPath);
        using var project = SqliteProject.OpenReadOnly(target);
        AssertVolumesEqual(volume, project.LoadVolume());
    }

    [TestMethod]
    public void Importer_rolls_back_truncated_mask_and_keeps_existing_target()
    {
        var sourceDir = Path.Combine(_directory, "truncated");
        Directory.CreateDirectory(sourceDir);
        var volume = new Big3DArray<byte>(4, 3, 2);
        volume[1, 2, 1] = 77;
        volume.Save(Path.Combine(sourceDir, "volume.b3d"));
        WriteTruncatedLegacyMask(Path.Combine(sourceDir, "broken.b3m"), "Broken", 4, 3, 2, 100);

        // Header/dimensions pass preflight; the missing 32 KiB block payload fails during import.
        var info = LegacyProjectInspector.Inspect(sourceDir);
        Assert.AreEqual(1, info.Masks.Count);
        Assert.IsFalse(File.Exists(Path.Combine(sourceDir, "broken.b3m.tmp")));

        var target = Path.Combine(_directory, "target.layeron");
        var sentinel = "original target"u8.ToArray();
        File.WriteAllBytes(target, sentinel);

        var ex = Assert.Throws<InvalidDataException>(() =>
            LegacyProjectImporter.Import(info, target, overwrite: true));
        StringAssert.Contains(ex.Message, "broken.b3m");
        CollectionAssert.AreEqual(sentinel, File.ReadAllBytes(target));
        Assert.IsFalse(File.Exists(target + ".tmp"));
        Assert.IsFalse(File.Exists(target + ".tmp-wal"));
        Assert.IsFalse(File.Exists(target + ".tmp-shm"));
        Assert.IsFalse(File.Exists(target + ".tmp-journal"));
    }

    private static void WriteLegacyMask(
        string path,
        string name,
        Big3DBitMap bitmap,
        byte r,
        byte g,
        byte b,
        byte a,
        bool visible,
        bool compressed)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(name);
            writer.Write(r);
            writer.Write(g);
            writer.Write(b);
            writer.Write(a);
            writer.Write(visible);
        }

        if (compressed)
        {
            bitmap.SaveStream(stream);
        }
        else
        {
            using var saved = new MemoryStream();
            bitmap.SaveStream(saved);
            saved.Position = 4; // drop "B3MC"; the legacy format stores the raw dims + blocks body.
            using var gzip = new GZipStream(saved, CompressionMode.Decompress, leaveOpen: true);
            gzip.CopyTo(stream);
        }

        File.WriteAllBytes(path, stream.ToArray());
    }

    private static void WriteTruncatedLegacyMask(
        string path,
        string name,
        int x,
        int y,
        int z,
        int packedBytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(name);
            writer.Write((byte)10);
            writer.Write((byte)20);
            writer.Write((byte)30);
            writer.Write((byte)255);
            writer.Write(true);
            writer.Write(x);
            writer.Write(y);
            writer.Write(z);
            writer.Write((byte)2); // mixed block, followed by a deliberately truncated payload
            writer.Write(new byte[packedBytes]);
        }

        File.WriteAllBytes(path, stream.ToArray());
    }

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static void AssertBitMapsEqual(Big3DBitMap expected, Big3DBitMap actual)
    {
        Assert.AreEqual(expected.SizeX, actual.SizeX);
        Assert.AreEqual(expected.SizeY, actual.SizeY);
        Assert.AreEqual(expected.SizeZ, actual.SizeZ);
        Assert.AreEqual(expected.GetBlockStatistics().OccupiedBlocks, actual.GetBlockStatistics().OccupiedBlocks);

        var expectedWords = new ulong[Big3DBitMap.BlockWordCount];
        var actualWords = new ulong[Big3DBitMap.BlockWordCount];
        for (var bz = 0; bz < expected.BlocksZ; bz++)
        for (var by = 0; by < expected.BlocksY; by++)
        for (var bx = 0; bx < expected.BlocksX; bx++)
        {
            expected.CopyBlockPacked(bx, by, bz, expectedWords);
            actual.CopyBlockPacked(bx, by, bz, actualWords);
            CollectionAssert.AreEqual(expectedWords, actualWords, $"Block ({bx},{by},{bz}) differs.");
        }
    }

    private static void AssertVolumesEqual(ReadonlyBig3DArray expected, ReadonlyBig3DArray actual)
    {
        Assert.AreEqual(expected.ElementType, actual.ElementType);
        Assert.AreEqual(expected.X, actual.X);
        Assert.AreEqual(expected.Y, actual.Y);
        Assert.AreEqual(expected.Z, actual.Z);

        switch (expected)
        {
            case ReadonlyBig3DArray<byte> e8:
            {
                var a8 = (ReadonlyBig3DArray<byte>)actual;
                for (var z = 0; z < expected.Z; z++)
                for (var y = 0; y < expected.Y; y++)
                for (var x = 0; x < expected.X; x++)
                {
                    if (e8[x, y, z] != a8[x, y, z])
                        Assert.Fail($"Byte voxel mismatch at ({x},{y},{z}): {e8[x, y, z]} != {a8[x, y, z]}.");
                }
                break;
            }
            case ReadonlyBig3DArray<ushort> e16:
            {
                var a16 = (ReadonlyBig3DArray<ushort>)actual;
                for (var z = 0; z < expected.Z; z++)
                for (var y = 0; y < expected.Y; y++)
                for (var x = 0; x < expected.X; x++)
                {
                    if (e16[x, y, z] != a16[x, y, z])
                        Assert.Fail($"Ushort voxel mismatch at ({x},{y},{z}): {e16[x, y, z]} != {a16[x, y, z]}.");
                }
                break;
            }
            default:
                Assert.Fail("Unexpected volume element type.");
                break;
        }
    }

    private sealed class SynchronousProgress(Action<LegacyImportProgress> onReport) : IProgress<LegacyImportProgress>
    {
        public void Report(LegacyImportProgress value) => onReport(value);
    }
}
