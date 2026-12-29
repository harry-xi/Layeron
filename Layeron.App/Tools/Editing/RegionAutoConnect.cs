using Layeron.App.Tools.Geometry;
using Layeron.Core.Masks;

namespace Layeron.App.Tools.Editing;

/// <summary>
/// Legacy cross-slice auto-connect: consecutive single-slice region commits on the same mask,
/// plane and mode with a 2..maxGap slice gap bridge the intermediate slices by signed-distance
/// blending. The bridge writes through the triggering edit scope, so it is one undo entry.
/// </summary>
internal sealed class RegionAutoConnect
{
    private long? _maskId;
    private SlicePlane _plane;
    private int _index;
    private MaskWriteMode _mode;
    private bool[,]? _region;

    public void Reset()
    {
        _maskId = null;
        _region = null;
    }

    public void OnRegionCommit(
        MaskEditScope scope,
        long? maskId,
        SlicePlane plane,
        int index,
        bool[,] region,
        MaskWriteMode mode,
        bool enabled,
        int maxGap)
    {
        try
        {
            if (enabled &&
                maskId is { } current &&
                _maskId == current &&
                _plane == plane &&
                _mode == mode &&
                _region is { } previous &&
                previous.GetLength(0) == region.GetLength(0) &&
                previous.GetLength(1) == region.GetLength(1))
            {
                var gap = Math.Abs(index - _index);
                if (gap >= 2 && gap <= maxGap)
                    Bridge(scope, plane, previous, _index, region, index, mode);
            }
        }
        finally
        {
            _maskId = maskId;
            _plane = plane;
            _index = index;
            _mode = mode;
            _region = region;
        }
    }

    private static void Bridge(
        MaskEditScope scope,
        SlicePlane plane,
        bool[,] regionA,
        int indexA,
        bool[,] regionB,
        int indexB,
        MaskWriteMode mode)
    {
        if (indexA > indexB)
        {
            (regionA, regionB) = (regionB, regionA);
            (indexA, indexB) = (indexB, indexA);
        }

        var lower = ShapeInterpolation.SignedDistance(regionA);
        var upper = ShapeInterpolation.SignedDistance(regionB);
        var span = indexB - indexA;
        for (var slice = indexA + 1; slice < indexB; slice++)
        {
            var weight = (double)(slice - indexA) / span;
            scope.Write(plane, slice, ShapeInterpolation.Blend(lower, upper, weight), mode);
        }
    }
}
