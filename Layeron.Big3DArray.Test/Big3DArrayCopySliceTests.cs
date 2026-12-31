using System.Runtime.InteropServices;

namespace Layeron.Big3DArray.Test;

[TestClass]
public sealed class Big3DArrayCopySliceTests
{
    [TestMethod]
    [DataRow(5, 3, 2)]
    [DataRow(70, 66, 130)]
    [DataRow(129, 130, 67)]
    public void CopySlice_MatchesGetSlice_Byte(int sx, int sy, int sz)
    {
        var volume = new Big3DArray<byte>(sx, sy, sz);
        volume.Fill((x, y, z) => unchecked((byte)(x * 31 + y * 17 + z * 7)));
        AssertCopySlicesMatch((ReadonlyBig3DArray<byte>)volume);
    }

    [TestMethod]
    [DataRow(5, 3, 2)]
    [DataRow(70, 66, 130)]
    [DataRow(129, 130, 67)]
    public void CopySlice_MatchesGetSlice_UShort(int sx, int sy, int sz)
    {
        var volume = new Big3DArray<ushort>(sx, sy, sz);
        volume.Fill((x, y, z) => unchecked((ushort)(x * 4093 + y * 257 + z * 11)));
        AssertCopySlicesMatch((ReadonlyBig3DArray<ushort>)volume);
    }

    private static void AssertCopySlicesMatch<T>(ReadonlyBig3DArray<T> volume) where T : unmanaged
    {
        // Probe every slice for small volumes and slice positions around block edges for large ones.
        var zIndices = ProbeIndices(volume.Z);
        var yIndices = ProbeIndices(volume.Y);
        var xIndices = ProbeIndices(volume.X);

        var xy = new T[checked(volume.X * volume.Y)];
        foreach (var z in zIndices)
        {
            volume.CopyXYSlice(z, xy);
            var expected = volume.GetXYSlice(z);
            for (var y = 0; y < volume.Y; y++)
            for (var x = 0; x < volume.X; x++)
                Assert.AreEqual(expected[y, x], xy[y * volume.X + x], $"XY z={z} x={x} y={y}");
        }

        var xz = new T[checked(volume.X * volume.Z)];
        foreach (var y in yIndices)
        {
            volume.CopyXZSlice(y, xz);
            var expected = volume.GetXZSlice(y);
            for (var z = 0; z < volume.Z; z++)
            for (var x = 0; x < volume.X; x++)
                Assert.AreEqual(expected[z, x], xz[z * volume.X + x], $"XZ y={y} x={x} z={z}");
        }

        var yz = new T[checked(volume.Y * volume.Z)];
        foreach (var x in xIndices)
        {
            volume.CopyYZSlice(x, yz);
            var expected = volume.GetYZSlice(x);
            for (var z = 0; z < volume.Z; z++)
            for (var y = 0; y < volume.Y; y++)
                Assert.AreEqual(expected[z, y], yz[z * volume.Y + y], $"YZ x={x} y={y} z={z}");
        }
    }

    private static int[] ProbeIndices(int length)
    {
        if (length <= 132)
            return Enumerable.Range(0, length).ToArray();
        return [0, 1, 63, 64, 65, 127, 128, length / 2, length - 1];
    }

    [TestMethod]
    public void CopySlice_OutOfRange_ThrowsArgumentOutOfRange()
    {
        var volume = new Big3DArray<byte>(16, 12, 10);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => volume.CopyXYSlice(-1, new byte[16 * 12]));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => volume.CopyXYSlice(10, new byte[16 * 12]));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => volume.CopyXZSlice(-1, new byte[16 * 10]));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => volume.CopyXZSlice(12, new byte[16 * 10]));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => volume.CopyYZSlice(-1, new byte[12 * 10]));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => volume.CopyYZSlice(16, new byte[12 * 10]));
    }

    [TestMethod]
    public void CopySlice_TooSmallDestination_ThrowsArgumentException()
    {
        var volume = new Big3DArray<ushort>(16, 12, 10);
        Assert.ThrowsExactly<ArgumentException>(() => volume.CopyXYSlice(0, new ushort[16 * 12 - 1]));
        Assert.ThrowsExactly<ArgumentException>(() => volume.CopyXZSlice(0, new ushort[16 * 10 - 1]));
        Assert.ThrowsExactly<ArgumentException>(() => volume.CopyYZSlice(0, new ushort[12 * 10 - 1]));
    }

    [TestMethod]
    public void CopySlice_DoesNotAllocate()
    {
        var volume = new Big3DArray<ushort>(130, 70, 66);
        volume.Fill((x, y, z) => (ushort)(x + y + z));
        var buffer = new ushort[130 * 70 + 130 * 66];

        // Warm up JIT/static initialization before measuring.
        volume.CopyXYSlice(64, buffer);
        volume.CopyXZSlice(64, buffer);
        volume.CopyYZSlice(64, buffer);

        var before = GC.GetAllocatedBytesForCurrentThread();
        volume.CopyXYSlice(65, buffer);
        volume.CopyXZSlice(65, buffer);
        volume.CopyYZSlice(65, buffer);
        var after = GC.GetAllocatedBytesForCurrentThread();

        Assert.AreEqual(0L, after - before, "slice copy APIs must not allocate");
    }

    [TestMethod]
    public void CopySlice_RawBlockVolume_MatchesGetSlice()
    {
        var source = new Big3DArray<ushort>(70, 66, 130);
        source.Fill((x, y, z) => (ushort)(x * 7 + y * 13 + z * 19));
        var rawBlocks = new byte[source.BlocksX * source.BlocksY * source.BlocksZ][];
        for (var i = 0; i < rawBlocks.Length; i++)
        {
            var block = source.GetBlockSpan(i);
            var bytes = new byte[block.Length * sizeof(ushort)];
            MemoryMarshal.AsBytes(block).CopyTo(bytes);
            rawBlocks[i] = bytes;
        }

        var raw = ReadonlyBig3DArray<ushort>.FromRawBlocks(70, 66, 130, rawBlocks);
        AssertCopySlicesMatch(raw);
    }
}
