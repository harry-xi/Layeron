using System.Numerics;
using Layeron.Big3DArray;
using Layeron.Core.Masks;

namespace Layeron.App.Tools.Editing;

/// <summary>
/// Whole-volume grayscale region growing for the global grow window. Each seed grows independently
/// against its own value; the window unions the per-seed results. This is the whole-volume form of
/// the local tolerance grow, with 6/26 connectivity.
/// </summary>
public static class GlobalGrowEngine
{
    private static readonly (int X, int Y, int Z)[] Neighbours6 =
    [
        (-1, 0, 0), (1, 0, 0), (0, -1, 0), (0, 1, 0), (0, 0, -1), (0, 0, 1),
    ];

    private static readonly (int X, int Y, int Z)[] Neighbours26 = Build26();

    public static Big3DBitMap GrowSeed(
        ReadonlyBig3DArray volume,
        int seedX,
        int seedY,
        int seedZ,
        double tolerance,
        bool connect26,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(volume);
        ArgumentOutOfRangeException.ThrowIfNegative(tolerance);
        return volume switch
        {
            ReadonlyBig3DArray<byte> v8 => GrowCore(v8, seedX, seedY, seedZ, tolerance, connect26, cancellationToken),
            ReadonlyBig3DArray<ushort> v16 => GrowCore(v16, seedX, seedY, seedZ, tolerance, connect26, cancellationToken),
            _ => throw new NotSupportedException($"Unsupported volume element type '{volume.ElementType}'."),
        };
    }

    private static Big3DBitMap GrowCore<T>(
        ReadonlyBig3DArray<T> volume,
        int seedX,
        int seedY,
        int seedZ,
        double tolerance,
        bool connect26,
        CancellationToken cancellationToken)
        where T : unmanaged, INumber<T>
    {
        var result = new Big3DBitMap(volume.X, volume.Y, volume.Z);
        if ((uint)seedX >= (uint)volume.X || (uint)seedY >= (uint)volume.Y || (uint)seedZ >= (uint)volume.Z)
            return result;

        var sx = volume.X;
        var sy = volume.Y;
        var sz = volume.Z;
        var seedValue = double.CreateChecked(volume[seedX, seedY, seedZ]);
        var neighbours = connect26 ? Neighbours26 : Neighbours6;

        result[seedX, seedY, seedZ] = true;
        var queue = new Queue<int>();
        queue.Enqueue(seedX + sx * (seedY + sy * seedZ));
        var processed = 0;

        while (queue.Count > 0)
        {
            if ((processed++ & 4095) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            var encoded = queue.Dequeue();
            var x = encoded % sx;
            var rest = encoded / sx;
            var y = rest % sy;
            var z = rest / sy;

            foreach (var (dx, dy, dz) in neighbours)
            {
                var nx = x + dx;
                var ny = y + dy;
                var nz = z + dz;
                if ((uint)nx >= (uint)sx || (uint)ny >= (uint)sy || (uint)nz >= (uint)sz)
                    continue;
                if (result[nx, ny, nz])
                    continue;
                var value = double.CreateChecked(volume[nx, ny, nz]);
                if (Math.Abs(value - seedValue) > tolerance)
                    continue;
                result[nx, ny, nz] = true;
                queue.Enqueue(nx + sx * (ny + sy * nz));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    public static Big3DBitMap Union(IReadOnlyList<Big3DBitMap> maps, int sizeX, int sizeY, int sizeZ, CancellationToken cancellationToken = default)
    {
        var result = new Big3DBitMap(sizeX, sizeY, sizeZ);
        var target = new ulong[Big3DBitMap.BlockWordCount];
        var source = new ulong[Big3DBitMap.BlockWordCount];
        for (var bz = 0; bz < result.BlocksZ; bz++)
        for (var by = 0; by < result.BlocksY; by++)
        for (var bx = 0; bx < result.BlocksX; bx++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Array.Clear(target);
            var any = false;
            foreach (var map in maps)
            {
                if (map.SizeX != sizeX || map.SizeY != sizeY || map.SizeZ != sizeZ)
                    continue;
                map.CopyBlockPacked(bx, by, bz, source);
                var changed = false;
                for (var i = 0; i < target.Length; i++)
                {
                    var next = target[i] | source[i];
                    if (next != target[i])
                    {
                        target[i] = next;
                        changed = true;
                    }
                }
                any |= changed;
            }
            if (any)
                result.SetBlockPacked(bx, by, bz, target);
        }
        return result;
    }

    private static (int X, int Y, int Z)[] Build26()
    {
        var list = new List<(int, int, int)>(26);
        for (var z = -1; z <= 1; z++)
        for (var y = -1; y <= 1; y++)
        for (var x = -1; x <= 1; x++)
        {
            if (x == 0 && y == 0 && z == 0)
                continue;
            list.Add((x, y, z));
        }
        return [.. list];
    }
}
