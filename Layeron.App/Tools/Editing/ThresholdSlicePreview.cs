using System.Numerics;
using Layeron.Big3DArray;
using Layeron.Core.Masks;

namespace Layeron.App.Tools.Editing;

/// <summary>Threshold preview for one current slice, independent of the whole-volume confirm path.</summary>
public static class ThresholdSlicePreview
{
    public static bool[,] Create(
        ReadonlyBig3DArray volume,
        SlicePlane plane,
        int index,
        long low,
        long high,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(volume);
        cancellationToken.ThrowIfCancellationRequested();
        if (low > high)
            (low, high) = (high, low);
        return volume switch
        {
            ReadonlyBig3DArray<byte> v8 => CreateCore(v8, plane, index, low, high, cancellationToken),
            ReadonlyBig3DArray<ushort> v16 => CreateCore(v16, plane, index, low, high, cancellationToken),
            _ => throw new NotSupportedException($"Unsupported volume element type '{volume.ElementType}'."),
        };
    }

    private static bool[,] CreateCore<T>(
        ReadonlyBig3DArray<T> volume,
        SlicePlane plane,
        int index,
        long low,
        long high,
        CancellationToken cancellationToken)
        where T : unmanaged, INumber<T>
    {
        var (count, width, height) = plane switch
        {
            SlicePlane.XY => (volume.Z, volume.X, volume.Y),
            SlicePlane.XZ => (volume.Y, volume.X, volume.Z),
            _ => (volume.X, volume.Y, volume.Z),
        };
        if ((uint)index >= (uint)count)
            return new bool[height, width];

        var slice = plane switch
        {
            SlicePlane.XY => volume.GetXYSlice(index),
            SlicePlane.XZ => volume.GetXZSlice(index),
            _ => volume.GetYZSlice(index),
        };
        var lo = T.CreateChecked(low);
        var hi = T.CreateChecked(high);
        var region = new bool[slice.GetLength(0), slice.GetLength(1)];
        for (var v = 0; v < region.GetLength(0); v++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var u = 0; u < region.GetLength(1); u++)
            {
                var value = slice[v, u];
                region[v, u] = value >= lo && value <= hi;
            }
        }
        return region;
    }
}
