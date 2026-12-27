using Microsoft.VisualStudio.TestTools.UnitTesting;
using Layeron.Big3DArray;
using Layeron.Contracts;
using Layeron.Core.Masks;
using Layeron.Storage.Sqlite;

namespace Layeron.Storage.Sqlite.Test;

[TestClass]
public sealed class SqliteProjectTests
{
    private string _directory = "";

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(
            Path.GetTempPath(),
            "layeron-storage-tests",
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
    public void Roundtrips_byte_volume_with_edge_blocks_and_metadata()
    {
        var volume = new Big3DArray<byte>(70, 66, 65);
        var value = 0;
        for (var z = 0; z < volume.Z; z++)
        for (var y = 0; y < volume.Y; y++)
        for (var x = 0; x < volume.X; x++)
            volume[x, y, z] = (byte)((x * 3 + y * 5 + z * 7 + value++) & 0xFF);

        var metadata = new VolumeMetadata(
            volume.X, volume.Y, volume.Z, PixelElementType.Byte,
            new PhysicalSpacing(0.6, 0.9, 2.5), "mm");
        var path = Path.Combine(_directory, "byte.layeron");

        SqliteProjectWriter.CreateVolumeProject(path, volume, metadata);

        using var project = SqliteProject.OpenReadOnly(path);
        var readMetadata = project.ReadVolumeMetadata();
        var loaded = project.LoadVolume();

        Assert.AreEqual(1, project.Volexes.Count);
        Assert.AreEqual("volume", project.Volexes[0].Name);
        Assert.AreEqual(BlockOrder.XFastest, project.Volexes[0].BlockOrder);
        Assert.AreEqual(BlockCompression.None, project.Volexes[0].Compression);
        Assert.AreEqual(64, project.Volexes[0].BlockEdge);
        Assert.AreEqual(metadata, readMetadata);
        Assert.AreEqual(PixelElementType.Byte, loaded.ElementType);
        Assert.AreEqual(volume.X, loaded.X);
        Assert.AreEqual(volume.Y, loaded.Y);
        Assert.AreEqual(volume.Z, loaded.Z);
        AssertVolumesEqual(volume, loaded);
    }

    [TestMethod]
    public void Roundtrips_ushort_volume_with_default_spacing()
    {
        var volume = new Big3DArray<ushort>(5, 3, 2);
        for (var z = 0; z < volume.Z; z++)
        for (var y = 0; y < volume.Y; y++)
        for (var x = 0; x < volume.X; x++)
            volume[x, y, z] = (ushort)((x * 10000 + y * 1000 + z * 100 + x + y + z) % 65536);

        var path = Path.Combine(_directory, "ushort.layeron");
        SqliteProjectWriter.CreateVolumeProject(path, volume);

        using var project = SqliteProject.OpenReadOnly(path);
        var readMetadata = project.ReadVolumeMetadata();
        var loaded = project.LoadVolume();

        Assert.AreEqual(PixelElementType.UInt16, loaded.ElementType);
        Assert.AreEqual(PhysicalSpacing.Unit, readMetadata.Spacing);
        Assert.IsNull(readMetadata.Unit);
        AssertVolumesEqual(volume, loaded);
    }

    [TestMethod]
    public void Rejects_missing_file_and_foreign_database()
    {
        Assert.Throws<FileNotFoundException>(() =>
            SqliteProject.OpenReadOnly(Path.Combine(_directory, "missing.layeron")));

        var foreign = Path.Combine(_directory, "foreign.sqlite");
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={foreign}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE something(id INTEGER);";
            command.ExecuteNonQuery();
        }

        Assert.Throws<InvalidDataException>(() => SqliteProject.OpenReadOnly(foreign));
        Assert.Throws<InvalidDataException>(() => SqliteProject.OpenReadWrite(foreign));
    }

    [TestMethod]
    public void Missing_spacing_metadata_degrades_to_unit_spacing()
    {
        var path = Path.Combine(_directory, "nospacing.layeron");
        var volume = new Big3DArray<byte>(2, 2, 2);
        SqliteProjectWriter.CreateVolumeProject(path, volume);

        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM meta WHERE key = 'volume.metadata'";
            command.ExecuteNonQuery();
        }

        using var project = SqliteProject.OpenReadOnly(path);
        Assert.AreEqual(PhysicalSpacing.Unit, project.ReadVolumeMetadata().Spacing);
    }

    [TestMethod]
    public void Schema_uses_plural_volex_and_mask_tables()
    {
        var path = Path.Combine(_directory, "schema.layeron");
        SqliteProjectWriter.CreateVolumeProject(path, new Big3DArray<byte>(2, 2, 2));

        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name";
        var tables = new List<string>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                tables.Add(reader.GetString(0));
        }

        CollectionAssert.Contains(tables, "volexes");
        CollectionAssert.Contains(tables, "volex_blocks");
        CollectionAssert.Contains(tables, "masks");
        CollectionAssert.Contains(tables, "mask_blocks");
    }

    [TestMethod]
    public void Mask_metadata_crud_and_show_state_persist()
    {
        var path = Path.Combine(_directory, "masks.layeron");
        SqliteProjectWriter.CreateVolumeProject(path, new Big3DArray<byte>(4, 3, 2));

        long renamedId;
        long deletedId;
        using (var project = SqliteProject.OpenReadWrite(path))
        {
            var first = project.CreateMask("First", unchecked((int)0x80FF0000), visible: true);
            var second = project.CreateMask("Hidden", colorArgb: null, visible: false);
            renamedId = first.Id;
            deletedId = second.Id;

            var records = project.ReadMasks();
            Assert.AreEqual(2, records.Count);
            Assert.AreEqual("First", records[0].Name);
            Assert.IsTrue(records[0].Visible);
            Assert.AreEqual(unchecked((int)0x80FF0000), records[0].ColorArgb);
            Assert.IsFalse(records[1].Visible);
            Assert.IsNull(records[1].ColorArgb);

            project.RenameMask(first.Id, "Renamed");
            project.SetMaskColor(first.Id, unchecked((int)0x4022AA44));
            project.SetMaskVisible(first.Id, false);
            project.DeleteMask(second.Id);

            var updated = project.ReadMasks().Single();
            Assert.AreEqual("Renamed", updated.Name);
            Assert.AreEqual(unchecked((int)0x4022AA44), updated.ColorArgb);
            Assert.IsFalse(updated.Visible);
        }

        using (var reopened = SqliteProject.OpenReadWrite(path))
        {
            var records = reopened.ReadMasks();
            Assert.AreEqual(1, records.Count);
            Assert.AreEqual(renamedId, records[0].Id);
            Assert.AreEqual("Renamed", records[0].Name);
            Assert.IsFalse(records[0].Visible);
            Assert.Throws<KeyNotFoundException>(() => reopened.DeleteMask(deletedId));
        }
    }

    [TestMethod]
    public void Mask_full_load_roundtrips_all_blocks_in_z_fastest_order()
    {
        var path = Path.Combine(_directory, "mask-roundtrip.layeron");
        var volume = new Big3DArray<byte>(130, 70, 66);
        SqliteProjectWriter.CreateVolumeProject(path, volume);

        var source = new Big3DBitMap(130, 70, 66);
        // Blocks: 3 x 2 x 2. Leave one empty, make one full, populate edge and middle blocks.
        var full = new bool[Big3DBitMap.BlockVolumeElements];
        Array.Fill(full, true);
        source.SetBlock(2, 1, 1, full); // block index (2*2 + 1)*2 + 1 = 11

        // Put asymmetric voxels in distinct blocks so a z-fastest / x-fastest mix-up fails.
        source[1, 2, 3] = true;
        source[64, 0, 0] = true;
        source[0, 64, 0] = true;
        source[0, 0, 64] = true;
        source[129, 69, 65] = true;
        source[70, 65, 1] = true;

        using (var project = SqliteProject.OpenReadWrite(path))
        {
            var mask = project.CreateMask("Mask A", unchecked((int)0x66FF0000), visible: true);
            var allBlocks = Enumerable.Range(0, mask.BlocksX * mask.BlocksY * mask.BlocksZ).ToArray();
            project.SaveMaskBlocks(mask.Id, allBlocks, source);

            var loaded = project.LoadMask(mask.Id);
            AssertBitMapsEqual(source, loaded);
        }

        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT block_index, state, length(payload) FROM mask_blocks ORDER BY block_index";
            var rows = new Dictionary<long, (int State, long Length)>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
                rows[reader.GetInt64(0)] = (reader.GetInt32(1), reader.GetInt64(2));

            // (2,0,0) empty -> omitted. (2,1,1) full -> state 1 empty payload.
            Assert.IsFalse(rows.ContainsKey(8));
            Assert.AreEqual(1, rows[11].State);
            Assert.AreEqual(0, rows[11].Length);
            Assert.AreEqual(2, rows[1].State);
            Assert.IsTrue(rows[1].Length > 0);
        }
    }

    [TestMethod]
    public void Mask_incremental_block_save_updates_only_requested_blocks()
    {
        var path = Path.Combine(_directory, "mask-incremental.layeron");
        SqliteProjectWriter.CreateVolumeProject(path, new Big3DArray<byte>(130, 70, 66));

        var bitmap = new Big3DBitMap(130, 70, 66);
        bitmap[0, 0, 0] = true;   // block (0,0,0) index 0
        bitmap[0, 64, 0] = true;  // block (0,1,0) index 2

        using (var project = SqliteProject.OpenReadWrite(path))
        {
            var mask = project.CreateMask("Incremental", null, visible: false);

            project.SaveMaskBlocks(mask.Id, [0, 2], bitmap);
            var loaded = project.LoadMask(mask.Id);
            Assert.IsTrue(loaded[0, 0, 0]);
            Assert.IsTrue(loaded[0, 64, 0]);

            // Clear block 0 -> its row is deleted; block 2 remains untouched.
            bitmap[0, 0, 0] = false;
            project.SaveMaskBlocks(mask.Id, [0], bitmap);
            loaded = project.LoadMask(mask.Id);
            Assert.IsFalse(loaded[0, 0, 0]);
            Assert.IsTrue(loaded[0, 64, 0]);

            // Make block 1 (0,0,1) full -> state 1 with empty payload.
            var fullWords = new ulong[Big3DBitMap.BlockWordCount];
            Array.Fill(fullWords, ulong.MaxValue);
            bitmap.SetBlockPacked(0, 0, 1, fullWords);
            project.SaveMaskBlocks(mask.Id, [1], bitmap);

            loaded = project.LoadMask(mask.Id);
            Assert.IsTrue(loaded[0, 0, 64]);
            Assert.IsTrue(loaded[0, 64, 0]);

            // Clear the full block again -> row deleted.
            var zeroWords = new ulong[Big3DBitMap.BlockWordCount];
            bitmap.SetBlockPacked(0, 0, 1, zeroWords);
            project.SaveMaskBlocks(mask.Id, [1], bitmap);
            loaded = project.LoadMask(mask.Id);
            Assert.IsFalse(loaded[0, 0, 64]);
        }

        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT block_index, state, length(payload) FROM mask_blocks ORDER BY block_index";
        var rows = new Dictionary<long, (int State, long Length)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows[reader.GetInt64(0)] = (reader.GetInt32(1), reader.GetInt64(2));

        Assert.AreEqual(1, rows.Count);
        Assert.IsTrue(rows.ContainsKey(2));
        Assert.AreEqual(2, rows[2].State);
    }

    [TestMethod]
    public void Repository_sample_project_opens_and_loads_volume()
    {
        var sample = FindSampleProject();
        if (sample is null)
        {
            Assert.Inconclusive("LocalTestData/sample512.layeron is not present next to this test run.");
            return;
        }

        using var project = SqliteProject.OpenReadOnly(sample);
        var metadata = project.ReadVolumeMetadata();
        var volume = project.LoadVolume();

        Assert.AreEqual(512, metadata.Width);
        Assert.AreEqual(512, metadata.Height);
        Assert.AreEqual(512, metadata.Depth);
        Assert.AreEqual(new PhysicalSpacing(0.75, 0.75, 1.25), metadata.Spacing);
        Assert.AreEqual("mm", metadata.Unit);
        Assert.AreEqual(512, volume.X);
        foreach (var mask in project.ReadMasks())
        {
            Assert.AreEqual(512, mask.DimX);
            Assert.AreEqual(512, mask.DimY);
            Assert.AreEqual(512, mask.DimZ);
        }
    }

    private static string? FindSampleProject()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "LocalTestData", "sample512.layeron");
            if (File.Exists(candidate))
                return candidate;
            directory = directory.Parent;
        }

        return null;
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
}

