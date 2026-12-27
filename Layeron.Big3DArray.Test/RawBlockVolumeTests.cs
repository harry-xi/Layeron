using System.Runtime.InteropServices;
using Layeron.Big3DArray;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Layeron.Big3DArray.Test;

[TestClass]
public sealed class RawBlockVolumeTests
{
    [TestMethod]
    public void Raw_backed_ushort_volume_matches_typed_storage_for_all_read_paths()
    {
        var source = new Big3DArray<ushort>(10, 7, 5);
        source.Fill((x, y, z) => (ushort)(x + y * 17 + z * 31));
        var raw = new byte[source.BlockCount][];
        for (var i = 0; i < source.BlockCount; i++)
            raw[i] = MemoryMarshal.AsBytes(source.GetBlockSpan(i)).ToArray();

        var volume = ReadonlyBig3DArray<ushort>.FromRawBlocks(source.X, source.Y, source.Z, raw);

        Assert.AreEqual(source.X, volume.X);
        Assert.AreEqual(source.Y, volume.Y);
        Assert.AreEqual(source.Z, volume.Z);
        Assert.AreEqual(PixelElementType.UInt16, volume.ElementType);
        for (var i = 0; i < source.BlockCount; i++)
            CollectionAssert.AreEqual(source.GetBlockSpan(i).ToArray(), volume.GetBlockSpan(i).ToArray());
        for (var z = 0; z < source.Z; z++)
        for (var y = 0; y < source.Y; y++)
        for (var x = 0; x < source.X; x++)
            Assert.AreEqual(source[x, y, z], volume[x, y, z]);

        var xy = volume.GetXYSlice(3);
        var xz = volume.GetXZSlice(2);
        var yz = volume.GetYZSlice(4);
        Assert.AreEqual(source[9, 6, 3], xy[6, 9]);
        Assert.AreEqual(source[9, 2, 4], xz[4, 9]);
        Assert.AreEqual(source[4, 6, 4], yz[4, 6]);

        var roi = volume.ReadRoi(3, 2, 1, 5, 4, 3);
        Assert.AreEqual(source[7, 5, 3], roi[2, 3, 4]);

        var buffer = new ushort[ReadonlyBig3DArray.BlockVolumeElements];
        volume.CopyBlock(0, buffer);
        Assert.AreEqual(source[5, 3, 1], buffer[1 * 64 * 64 + 3 * 64 + 5]);

        // Serialization goes through WriteBlocks and must preserve the raw-backed data too.
        using var stream = new MemoryStream();
        volume.SaveStream(stream);
        stream.Position = 0;
        var reloaded = (ReadonlyBig3DArray<ushort>)Big3DArrayFactory.LoadStream(stream);
        for (var z = 0; z < source.Z; z++)
        for (var y = 0; y < source.Y; y++)
        for (var x = 0; x < source.X; x++)
            Assert.AreEqual(source[x, y, z], reloaded[x, y, z]);
    }

    [TestMethod]
    public void Raw_backed_byte_volume_exposes_the_same_blocks_without_copy()
    {
        var source = new Big3DArray<byte>(4, 3, 2);
        source.Fill((x, y, z) => (byte)(x + y * 5 + z * 11));
        var raw = new byte[source.BlockCount][];
        for (var i = 0; i < source.BlockCount; i++)
            raw[i] = source.GetBlockSpan(i).ToArray();

        var volume = ReadonlyBig3DArray<byte>.FromRawBlocks(source.X, source.Y, source.Z, raw);

        // The volume must view the supplied arrays directly rather than copy them.
        raw[0][0] = 77;
        Assert.AreEqual(77, volume[0, 0, 0]);
        Assert.AreEqual(source[3, 2, 1], volume[3, 2, 1]);
        var expectedSlice = source.GetXYSlice(1);
        var actualSlice = volume.GetXYSlice(1);
        for (var y = 0; y < source.Y; y++)
        for (var x = 0; x < source.X; x++)
            Assert.AreEqual(expectedSlice[y, x], actualSlice[y, x]);
    }

    [TestMethod]
    public void Raw_backed_volume_validates_block_count_and_byte_length()
    {
        Assert.ThrowsExactly<ArgumentException>(() =>
            ReadonlyBig3DArray<ushort>.FromRawBlocks(4, 4, 4, []));
        Assert.ThrowsExactly<ArgumentException>(() =>
            ReadonlyBig3DArray<ushort>.FromRawBlocks(4, 4, 4, [new byte[10]]));
    }
}
