using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Layeron.Big3DArray.Test;

/// <summary>
/// Regression tests for overflow guards, edge-block padding hygiene, atomic Save and the
/// block-wise bulk write paths.
/// </summary>
[TestClass]
public sealed class Big3DArrayHardeningTests
{
    // ---- Overflow protection ----

    [TestMethod]
    public void HugeDimensions_ThrowInsteadOfWrapping()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            _ = new Big3DArray<byte>(int.MaxValue, int.MaxValue, int.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            _ = new Big3DBitMap(int.MaxValue, int.MaxValue, int.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            _ = Big3DArray<byte>.FromBlocks(int.MaxValue, int.MaxValue, int.MaxValue, []));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            _ = ReadonlyBig3DArray<byte>.FromRawBlocks(int.MaxValue, int.MaxValue, int.MaxValue, []));
    }

    [TestMethod]
    public void ReadRoi_RegionSumOverflow_Throws()
    {
        var volume = new Big3DArray<byte>(16, 16, 16);

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => volume.ReadRoi(1, 0, 0, int.MaxValue, 1, 1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => volume.ReadRoi(0, 1, 0, 1, int.MaxValue, 1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => volume.ReadRoi(0, 0, 1, 1, 1, int.MaxValue));
    }

    [TestMethod]
    public void VolumeHeader_RejectsTooManyBlocksAndMismatchedGrid()
    {
        var tooMany = MakeVolumeHeader(PixelElementType.Byte, int.MaxValue, int.MaxValue, int.MaxValue,
            33554432, 33554432, 33554432);
        Assert.ThrowsExactly<InvalidDataException>(() =>
            Big3DArrayFactory.LoadStream(new MemoryStream(tooMany)));

        var mismatch = MakeVolumeHeader(PixelElementType.Byte, 100, 10, 10, 1, 1, 1);
        Assert.ThrowsExactly<InvalidDataException>(() =>
            Big3DArrayFactory.LoadStream(new MemoryStream(mismatch)));

        var path = Path.Combine(Path.GetTempPath(), $"layeron-header-{Guid.NewGuid():N}.b3d");
        try
        {
            File.WriteAllBytes(path, tooMany);
            Assert.ThrowsExactly<InvalidDataException>(() => Big3DArrayFactory.PeekHeader(path));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private static byte[] MakeVolumeHeader(
        PixelElementType elementType, int x, int y, int z, int blocksX, int blocksY, int blocksZ)
    {
        var header = new byte[33];
        BinaryPrimitives.WriteInt32LittleEndian(header, 0x3244334C); // "L3D2"
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), 2);
        header[8] = (byte)elementType;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(9), x);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(13), y);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(17), z);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(21), blocksX);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(25), blocksY);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(29), blocksZ);
        return header;
    }

    // ---- Edge-block padding hygiene ----

    [TestMethod]
    public void LoadStream_ClearsEdgeBlockPadding_AndInBoundsAllOnesCollapsesToFull()
    {
        const int sx = 5, sy = 3, sz = 2;
        var payload = new byte[Big3DBitMap.BlockVolumeElements / 8];
        Array.Fill(payload, (byte)0xFF);

        var raw = BuildBitmapBody(sx, sy, sz, payload, blockState: 2);
        var legacy = Big3DBitMap.LoadStream(new MemoryStream(raw));
        AssertEdgeBlockCleaned(legacy, sx, sy, sz);

        using var compressed = new MemoryStream();
        compressed.Write("B3MC"u8);
        using (var gz = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(raw);
        compressed.Position = 0;
        var fromCompressed = Big3DBitMap.LoadStream(compressed);
        AssertEdgeBlockCleaned(fromCompressed, sx, sy, sz);
    }

    [TestMethod]
    public void LoadStream_ClearsPadding_WhilePreservingInBoundsValues()
    {
        const int sx = 5, sy = 3, sz = 2;
        var payload = new byte[Big3DBitMap.BlockVolumeElements / 8];
        Array.Fill(payload, (byte)0xFF);
        // Clear the in-bounds bit at (2, 1, 0); every padding bit stays set.
        var bitIndex = (0 << 12) | (1 << 6) | 2;
        payload[bitIndex >> 3] &= (byte)~(1 << (bitIndex & 7));

        var map = Big3DBitMap.LoadStream(new MemoryStream(BuildBitmapBody(sx, sy, sz, payload, blockState: 2)));

        Assert.AreEqual(Big3DBitMap.BlockOccupation.Mixed, map.GetBlockOccupation(0, 0, 0));
        Assert.IsFalse(map[2, 1, 0]);
        for (var z = 0; z < sz; z++)
        for (var y = 0; y < sy; y++)
        for (var x = 0; x < sx; x++)
            Assert.AreEqual(!(x == 2 && y == 1 && z == 0), map[x, y, z], $"[{x},{y},{z}]");
        AssertPaddingBitsAreZero(map, sx, sy, sz);
    }

    [TestMethod]
    public void LoadStream_EdgeAllOnesState_CollapsesToFull_WithZeroPadding()
    {
        const int sx = 5, sy = 3, sz = 2;
        var edge = Big3DBitMap.LoadStream(new MemoryStream(BuildBitmapBody(sx, sy, sz, null, blockState: 1)));
        AssertEdgeBlockCleaned(edge, sx, sy, sz);

        // Full/Empty collapse for complete blocks is unchanged.
        var full = Big3DBitMap.LoadStream(new MemoryStream(BuildBitmapBody(64, 64, 64, null, blockState: 1)));
        Assert.AreEqual(Big3DBitMap.BlockOccupation.Full, full.GetBlockOccupation(0, 0, 0));
        Assert.IsTrue(full[63, 63, 63]);

        var empty = Big3DBitMap.LoadStream(new MemoryStream(BuildBitmapBody(64, 64, 64, null, blockState: 0)));
        Assert.AreEqual(Big3DBitMap.BlockOccupation.Empty, empty.GetBlockOccupation(0, 0, 0));
    }

    [TestMethod]
    public void SetBlockPacked_ClearsEdgePadding_AndInBoundsAllOnesCollapsesToFull()
    {
        const int sx = 5, sy = 3, sz = 2;
        var map = new Big3DBitMap(sx, sy, sz);
        var words = new ulong[Big3DBitMap.BlockWordCount];
        Array.Fill(words, ulong.MaxValue);

        map.SetBlockPacked(0, 0, 0, words);

        AssertEdgeBlockCleaned(map, sx, sy, sz);

        // A buffer containing only padding bits must collapse to Empty.
        var paddingOnly = new Big3DBitMap(sx, sy, sz);
        var paddingWords = new ulong[Big3DBitMap.BlockWordCount];
        var xMask = (1UL << sx) - 1;
        for (var lz = 0; lz < 64; lz++)
        for (var ly = 0; ly < 64; ly++)
        {
            var index = (lz << 6) | ly;
            paddingWords[index] = lz < sz && ly < sy ? ~xMask : ulong.MaxValue;
        }

        paddingOnly.SetBlockPacked(0, 0, 0, paddingWords);
        Assert.AreEqual(Big3DBitMap.BlockOccupation.Empty, paddingOnly.GetBlockOccupation(0, 0, 0));
        Assert.AreEqual(0L, paddingOnly.OccupiedBlockCount);
    }

    private static byte[] BuildBitmapBody(int sx, int sy, int sz, byte[]? payload, byte blockState)
    {
        using var ms = new MemoryStream();
        using (var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(sx);
            writer.Write(sy);
            writer.Write(sz);
            writer.Write(blockState);
            if (blockState == 2)
                writer.Write(payload!);
        }
        return ms.ToArray();
    }

    private static void AssertEdgeBlockCleaned(Big3DBitMap map, int sx, int sy, int sz)
    {
        // In-bounds all-true edge blocks collapse to the shared Full singleton so state=1
        // (empty payload) remains the canonical serialized form; CopyBlockPacked still
        // exposes zero padding outside the in-volume extent.
        Assert.AreEqual(Big3DBitMap.BlockOccupation.Full, map.GetBlockOccupation(0, 0, 0));
        for (var z = 0; z < sz; z++)
        for (var y = 0; y < sy; y++)
        for (var x = 0; x < sx; x++)
            Assert.IsTrue(map[x, y, z], $"[{x},{y},{z}]");

        AssertPaddingBitsAreZero(map, sx, sy, sz);
    }

    private static void AssertPaddingBitsAreZero(Big3DBitMap map, int sx, int sy, int sz)
    {
        var words = new ulong[Big3DBitMap.BlockWordCount];
        map.CopyBlockPacked(0, 0, 0, words);
        var rowMask = sx >= 64 ? ulong.MaxValue : (1UL << sx) - 1;
        for (var lz = 0; lz < 64; lz++)
        for (var ly = 0; ly < 64; ly++)
        {
            var word = words[(lz << 6) | ly];
            if (lz >= sz || ly >= sy)
                Assert.AreEqual(0UL, word, $"padding row ({lz},{ly})");
            else
                Assert.AreEqual(0UL, word & ~rowMask, $"padding x bits in row ({lz},{ly})");
        }
    }

    // ---- Atomic Save ----

    [TestMethod]
    public void Save_ReplacesExistingFile_AndLeavesNoTemporaryFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"layeron-save-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "volume.b3d");
            File.WriteAllBytes(path, [1, 2, 3, 4]);

            var source = new Big3DArray<byte>(6, 5, 4);
            source.Fill((x, y, z) => (byte)(x + y * 7 + z * 31));
            source.Save(path);

            var loaded = (ReadonlyBig3DArray<byte>)Big3DArrayFactory.Load(path);
            for (var z = 0; z < 4; z++)
            for (var y = 0; y < 5; y++)
            for (var x = 0; x < 6; x++)
                Assert.AreEqual(source[x, y, z], loaded[x, y, z]);

            var files = Directory.GetFiles(dir);
            Assert.AreEqual(1, files.Length, "no temporary file may remain after a successful save");
            Assert.AreEqual(path, files[0]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public void Save_FailureAfterWritingTemporaryFile_KeepsOriginalIntact()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"layeron-save-fail-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "volume.b3d");
            var original = new byte[] { 9, 8, 7, 6, 5 };
            File.WriteAllBytes(path, original);

            var source = new Big3DArray<byte>(6, 5, 4);
            source.Fill((x, y, z) => (byte)(x + y + z));

            Exception? failure = null;
            using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                try
                {
                    source.Save(path);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }

            Assert.IsNotNull(failure, "Save must fail while the destination is locked");
            CollectionAssert.AreEqual(original, File.ReadAllBytes(path), "original file must not be damaged");
            Assert.AreEqual(0, Directory.GetFiles(dir, "*.tmp-*").Length, "temporary file must be cleaned up");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- Bulk write fallback paths ----

    [TestMethod]
    public void Init_SmallerImages_CopiesClampedRegionBlockWise()
    {
        const int X = 130, Y = 129, Z = 2;
        var array = new Big3DArray<byte>(X, Y, Z);
        var images = new List<byte[,]>();
        for (var z = 0; z < Z; z++)
        {
            var image = new byte[70, 80];
            for (var y = 0; y < 70; y++)
            for (var x = 0; x < 80; x++)
                image[y, x] = (byte)(z * 50 + y + x * 3);
            images.Add(image);
        }

        array.Init(images);

        for (var z = 0; z < Z; z++)
        for (var y = 0; y < Y; y++)
        for (var x = 0; x < X; x++)
        {
            var expected = y < 70 && x < 80 ? (byte)(z * 50 + y + x * 3) : (byte)0;
            Assert.AreEqual(expected, array[x, y, z], $"z={z} y={y} x={x}");
        }
    }

    [TestMethod]
    public void FromImages_SmallerImages_CopiesClampedRegionBlockWise()
    {
        const int X = 130, Y = 129, Z = 2;
        var images = new Dictionary<string, byte[,]>();
        for (var z = 0; z < Z; z++)
        {
            // Larger than X, smaller than Y: exercises the clamped fallback and source stride.
            var image = new byte[70, 200];
            for (var y = 0; y < 70; y++)
            for (var x = 0; x < 200; x++)
                image[y, x] = (byte)(z * 40 + y * 2 + x);
            images[$"slice{z}"] = image;
        }

        var array = Big3DArray<byte>.FromImages(images.Keys, path => images[path], X, Y, Z);

        for (var z = 0; z < Z; z++)
        for (var y = 0; y < Y; y++)
        for (var x = 0; x < X; x++)
        {
            var expected = y < 70 ? (byte)(z * 40 + y * 2 + x) : (byte)0;
            Assert.AreEqual(expected, array[x, y, z], $"z={z} y={y} x={x}");
        }
    }
}
