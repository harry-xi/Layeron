using System;
using Layeron.App.Masks;
using Layeron.App.Tools;
using Layeron.Big3DArray;
using Layeron.Plugin.Abstractions;

namespace Layeron.App.Tools.BuiltIn;

/// <summary>
/// Picks the seed of a region grow: pressing on a set voxel of the active mask stores that voxel as
/// the session's seed and marks it on the slice. The grow itself runs from the mask tools panel,
/// which owns the connectivity option, the progress bar and the result layer, so this tool stays a
/// single click with no background work.
/// <para>
/// Like the built-in brush and magic wand, the tool never owns the mask: it reads the active layer
/// through the tool context and writes only the seed selection.
/// </para>
/// </summary>
public sealed class MaskRegionGrowTool : ISliceTool
{
    public static readonly SliceToolDescriptor SharedDescriptor = new()
    {
        Id = "layeron.tools.regiongrow",
        DisplayName = "区域生长",
        Description = "单击掩膜体素选择种子，然后在「掩膜工具」面板点击生长",
        Group = "region",
        Order = 60,
        Cursor = SliceCursor.Crosshair
    };

    private ISliceToolContext? _context;

    public SliceToolDescriptor Descriptor => SharedDescriptor;

    public void Activate(ISliceToolContext context) => _context = context;

    public void Deactivate()
    {
        _context = null;
    }

    public void HandlePointer(in SlicePointerEvent e)
    {
        if (e.Phase != SlicePointerPhase.Press)
            return;

        var context = _context;
        if (context is not SliceToolContext host || !context.CanEdit)
            return;

        if (!TryGetSeed(e, context, out var x, out var y, out var z))
            return;

        var layer = host.ActiveMask;
        if (layer?.Bitmap is not { } bitmap)
            return;

        if ((uint)x >= (uint)bitmap.SizeX || (uint)y >= (uint)bitmap.SizeY || (uint)z >= (uint)bitmap.SizeZ)
            return;

        if (!bitmap[x, y, z])
        {
            // A click on an empty voxel is not a seed: say nothing, but do not move the marker, so a
            // stray click cannot make the panel show a seed that would grow nothing.
            Layeron.App.Logging.Log.Debug("Tools",
                "Region grow seed ({X}, {Y}, {Z}) is not set in '{Layer}'", x, y, z, layer.Name);
            return;
        }

        host.SetMaskSeed(new MaskSeed(x, y, z, layer));

        // Mark the chosen voxel on the slice the click came from. The panel owns the actual grow, so
        // this marker is the whole visual feedback of the click.
        context.SetOverlay(new SliceOverlay
        {
            Plane = e.Plane,
            Index = e.Index,
            Points = [new SlicePoint(Math.Floor(e.U) + 0.5, Math.Floor(e.V) + 0.5)]
        });
    }

    public void HandleKey(SliceToolKey key)
    {
        if (key != SliceToolKey.Escape)
            return;

        if (_context is SliceToolContext host)
            host.ClearMaskSeed();

        _context?.SetOverlay(null);
    }

    private static bool TryGetSeed(in SlicePointerEvent e, ISliceToolContext context, out int x, out int y, out int z)
    {
        // The click is clamped to the plane before it becomes a voxel: a pointer just outside the
        // image would otherwise wrap into the neighbouring slice's edge column.
        var u = (int)Math.Floor(e.U);
        var v = (int)Math.Floor(e.V);
        var planeU = context.GetPlaneU(e.Plane);
        var planeV = context.GetPlaneV(e.Plane);

        if ((uint)u >= (uint)planeU || (uint)v >= (uint)planeV)
        {
            (x, y, z) = (-1, -1, -1);
            return false;
        }

        (x, y, z) = e.Plane switch
        {
            SlicePlane.XY => (u, v, e.Index),
            SlicePlane.XZ => (u, e.Index, v),
            SlicePlane.YZ => (e.Index, u, v),
            _ => (-1, -1, -1)
        };

        return true;
    }
}
