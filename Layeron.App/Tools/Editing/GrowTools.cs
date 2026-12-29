using Layeron.Localization;
using Layeron.App.Tools.Geometry;
using Layeron.Big3DArray;
using Layeron.Core.Masks;

namespace Layeron.App.Tools.Editing;

internal static class BitmapCopy
{
    public static Big3DBitMap Clone(Big3DBitMap source)
    {
        var clone = new Big3DBitMap(source.SizeX, source.SizeY, source.SizeZ);
        var words = new ulong[Big3DBitMap.BlockWordCount];
        for (var bz = 0; bz < source.BlocksZ; bz++)
        for (var by = 0; by < source.BlocksY; by++)
        for (var bx = 0; bx < source.BlocksX; bx++)
        {
            source.CopyBlockPacked(bx, by, bz, words);
            clone.SetBlockPacked(bx, by, bz, words);
        }
        return clone;
    }
}

/// <summary>
/// Extracts the connected component of the active mask that contains the clicked seed and creates
/// a new mask immediately. Connectivity is 6/26; grayscale values are never consulted.
/// </summary>
internal sealed class MaskRegionGrowTool : ISliceTool
{
    public static readonly SliceToolDescriptor SharedDescriptor = new()
    {
        Id = "layeron.tools.regiongrow",
        DisplayName = I18n.T("tools.maskRegionGrow.name", "掩膜区域生长"),
        Description = I18n.T("tools.maskRegionGrow.description", "点击当前掩膜中的体素，立即按连通性提取该区域为新掩膜"),
        Group = "retouch",
        Order = 70,
        Options =
        [
            new SliceToolOption { Id = "connectivity", Label = I18n.T("tools.option.connectivity", "连通"), Kind = SliceToolOptionKind.Choice, Choices = [I18n.T("tools.connectivity.6", "6 连通"), I18n.T("tools.connectivity.26", "26 连通")], ChoiceDefault = 1 },
        ],
    };

    private ISliceToolContext? _context;
    private CancellationTokenSource? _cts;
    private int _generation;
    private bool _busy;

    public SliceToolDescriptor Descriptor => SharedDescriptor;

    public void Activate(ISliceToolContext context)
    {
        _context = context;
        CancelWork();
    }

    public void Deactivate()
    {
        CancelWork();
        _context = null;
    }

    public void HandlePointer(in SlicePointerEvent e)
    {
        if (e.Phase != SlicePointerPhase.Press)
            return;
        if (_busy)
        {
            CancelWork();
            return;
        }
        var context = _context;
        if (context is null || !context.TryGetActiveMaskBitmap(out var bitmap))
            return;

        var u = (int)Math.Floor(e.U);
        var v = (int)Math.Floor(e.V);
        if ((uint)u >= (uint)context.GetPlaneU(e.Plane) || (uint)v >= (uint)context.GetPlaneV(e.Plane))
            return;
        var (x, y, z) = SliceGeometry.WorldFromPlane(e.Plane, e.Index, u, v);
        if ((uint)x >= (uint)bitmap.SizeX || (uint)y >= (uint)bitmap.SizeY || (uint)z >= (uint)bitmap.SizeZ)
            return;
        if (!bitmap[x, y, z])
        {
            context.SetBusyStatus(I18n.T("tools.maskRegionGrow.noSeed", "请点击当前掩膜中已置位的体素"));
            return;
        }

        var connect26 = context.GetChoice("connectivity") == 1;
        var snapshot = BitmapCopy.Clone(bitmap);
        var generation = ++_generation;
        var cts = new CancellationTokenSource();
        _cts = cts;
        _busy = true;
        context.SetBusyStatus(I18n.T("tools.status.growing", "正在计算区域生长… 再次点击或按 Esc 取消"));

        Task.Run(() =>
        {
            try
            {
                var result = MaskRegionGrow.Grow(snapshot, x, y, z, connect26, cts.Token);
                context.Post(async () =>
                {
                    if (generation != _generation)
                        return;
                    EndWork();
                    try
                    {
                        await context.CreateMaskAsync(
                            $"区域生长 [{x}, {y}, {z}]",
                            result,
                            context.NextMaskColor,
                            I18n.T("tools.history.maskRegionGrow", "Mask region grow")).ConfigureAwait(true);
                        context.SetBusyStatus(I18n.T("tools.status.regionGrowDone", "区域生长完成，已创建新掩膜"));
                    }
                    catch (Exception ex)
                    {
                        context.SetBusyStatus(I18n.T("tools.status.failed", "操作失败: {0}", ex.Message));
                    }
                });
            }
            catch (OperationCanceledException)
            {
                context.Post(() =>
                {
                    if (generation == _generation)
                    {
                        EndWork();
                        context.SetBusyStatus(null);
                    }
                });
            }
            catch (Exception ex)
            {
                context.Post(() =>
                {
                    if (generation == _generation)
                    {
                        EndWork();
                        context.SetBusyStatus(I18n.T("tools.status.failed", "操作失败: {0}", ex.Message));
                    }
                });
            }
        }, cts.Token);
    }

    public void HandleKey(SliceToolKey key)
    {
        if (key == SliceToolKey.Escape)
            CancelWork();
    }

    private void CancelWork()
    {
        _generation++;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        if (_busy)
        {
            _busy = false;
            _context?.SetBusyStatus(null);
        }
    }

    private void EndWork()
    {
        _busy = false;
        _cts?.Dispose();
        _cts = null;
    }
}

/// <summary>
/// Local grayscale region grow based on the legacy magic wand: one seed, tolerance against the
/// seed value, optional slice-only or 3D depth window/whole-volume mode, 4/8 in-plane and 6/26
/// volumetric connectivity. A completed grow commits into the active mask as one undo step.
/// </summary>
internal sealed class LocalRegionGrowTool : ISliceTool
{
    public static readonly SliceToolDescriptor SharedDescriptor = new()
    {
        Id = "layeron.tools.magicwand",
        DisplayName = I18n.T("tools.localGrow.name", "局部区域生长"),
        Description = I18n.T("tools.localGrow.description", "单击种子按灰度容差生长；再次点击或 Esc 取消；写入当前掩膜"),
        Group = "retouch",
        Order = 80,
        Options =
        [
            new SliceToolOption { Id = "scope", Label = I18n.T("tools.option.scope", "范围"), Kind = SliceToolOptionKind.Choice, Choices = [I18n.T("tools.scope.slice", "切片内"), I18n.T("tools.scope.3d", "3D")], ChoiceDefault = 1 },
            new SliceToolOption { Id = "tolerance", Label = I18n.T("tools.option.tolerance", "容差 (%)"), Kind = SliceToolOptionKind.Number, Min = 0, Max = 100, Step = 1, NumberDefault = 5 },
            new SliceToolOption { Id = "connectivity", Label = I18n.T("tools.option.connectivity", "连通"), Kind = SliceToolOptionKind.Choice, Choices = [I18n.T("tools.connectivity.6", "6 连通"), I18n.T("tools.connectivity.26", "26 连通")], ChoiceDefault = 1 },
            new SliceToolOption { Id = "window", Label = I18n.T("tools.option.window", "深度窗口"), Kind = SliceToolOptionKind.Number, Min = 1, Max = 1024, Step = 1, NumberDefault = 16 },
            new SliceToolOption { Id = "whole", Label = I18n.T("tools.option.whole", "全卷"), Kind = SliceToolOptionKind.Toggle, ToggleDefault = false },
        ],
    };

    private ISliceToolContext? _context;
    private CancellationTokenSource? _cts;
    private int _generation;
    private bool _busy;

    public SliceToolDescriptor Descriptor => SharedDescriptor;

    public void Activate(ISliceToolContext context)
    {
        _context = context;
        CancelWork();
    }

    public void Deactivate()
    {
        CancelWork();
        _context = null;
    }

    public void HandlePointer(in SlicePointerEvent e)
    {
        if (e.Phase != SlicePointerPhase.Press)
            return;
        if (_busy)
        {
            CancelWork();
            return;
        }
        var context = _context;
        if (context is null || !context.CanEdit || context.ActiveMaskId is not { } maskId)
            return;

        var planeU = context.GetPlaneU(e.Plane);
        var planeV = context.GetPlaneV(e.Plane);
        var u = (int)Math.Floor(e.U);
        var v = (int)Math.Floor(e.V);
        if ((uint)u >= (uint)planeU || (uint)v >= (uint)planeV)
            return;

        var sliceMode = context.GetChoice("scope") == 0;
        var connectHigh = context.GetChoice("connectivity") == 1;
        var tolerance = context.GetNumber("tolerance") / 100.0 * context.GetIntensityMax();
        var window = context.GetToggle("whole") ? -1 : (int)context.GetNumber("window");
        var plane = e.Plane;
        var index = e.Index;
        var sliceCount = context.GetPlaneCount(plane);

        var generation = ++_generation;
        var cts = new CancellationTokenSource();
        _cts = cts;
        _busy = true;
        context.SetBusyStatus(I18n.T("tools.status.growing", "正在计算区域生长… 再次点击或按 Esc 取消"));

        Task.Run<IReadOnlyList<SliceRegion>>(() =>
        {
            if (sliceMode)
            {
                var slice = context.ReadSlice(plane, index);
                var region = FloodFill.Grow2D(slice, u, v, tolerance, connectHigh);
                return [new SliceRegion(index, region)];
            }

            return FloodFill.Grow3D(
                sliceIndex => context.ReadSlice(plane, sliceIndex),
                sliceCount,
                index,
                u,
                v,
                tolerance,
                connectHigh,
                window,
                cts.Token);
        }, cts.Token).ContinueWith(task => context.Post(() =>
        {
            if (generation != _generation)
                return;
            EndWork();
            if (task.IsCanceled)
            {
                context.SetBusyStatus(null);
                return;
            }
            if (task.IsFaulted)
            {
                context.SetBusyStatus(I18n.T("tools.status.failed", "操作失败: {0}", task.Exception?.GetBaseException().Message));
                return;
            }
            if (!context.CanEdit || context.ActiveMaskId != maskId)
            {
                context.SetBusyStatus(I18n.T("tools.status.targetChanged", "活动掩膜已变化，生长结果已丢弃"));
                return;
            }

            try
            {
                var mode = context.WriteMode;
                using var scope = context.BeginEdit(I18n.T("tools.edit.localGrow", "局部区域生长"));
                foreach (var sliceRegion in task.Result)
                    scope.Write(plane, sliceRegion.Index, sliceRegion.Region, mode);
                context.SetBusyStatus(null);
            }
            catch (Exception ex)
            {
                context.SetBusyStatus(I18n.T("tools.status.failed", "操作失败: {0}", ex.Message));
            }
        }), TaskScheduler.Default);
    }

    public void HandleKey(SliceToolKey key)
    {
        if (key == SliceToolKey.Escape)
            CancelWork();
    }

    private void CancelWork()
    {
        _generation++;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        if (_busy)
        {
            _busy = false;
            _context?.SetBusyStatus(null);
        }
    }

    private void EndWork()
    {
        _busy = false;
        _cts?.Dispose();
        _cts = null;
    }
}

/// <summary>Slice-side half of the global grow window: every click reports a freely placed seed.</summary>
internal sealed class GlobalGrowTool : ISliceTool
{
    public static readonly SliceToolDescriptor SharedDescriptor = new()
    {
        Id = "layeron.tools.globalgrow",
        DisplayName = I18n.T("tools.globalGrow.name", "全局区域生长"),
        Description = I18n.T("tools.globalGrow.description", "在切片上自由放置或移除种子，实时预览并集结果"),
        Group = "retouch",
        Order = 90,
    };

    private ISliceToolContext? _context;

    public SliceToolDescriptor Descriptor => SharedDescriptor;

    public void Activate(ISliceToolContext context) => _context = context;

    public void Deactivate() => _context = null;

    public void HandlePointer(in SlicePointerEvent e)
    {
        if (e.Phase != SlicePointerPhase.Press)
            return;
        var context = _context;
        if (context is null)
            return;
        var u = Math.Floor(e.U);
        var v = Math.Floor(e.V);
        if (u < -0.5 || v < -0.5 || u >= context.GetPlaneU(e.Plane) - 0.5 || v >= context.GetPlaneV(e.Plane) - 0.5)
            return;
        context.RequestGlobalSeed(e.Plane, e.Index, u, v);
    }

    public void HandleKey(SliceToolKey key)
    {
    }
}
