using Layeron.Big3DArray;
using Layeron.Contracts;
using Layeron.Localization;

namespace Layeron.App.ViewModels;

public enum SliceOrientation
{
    Axial,
    Coronal,
    Sagittal
}

/// <summary>
/// Shared state of the three orthogonal slice views: the active volume, the 3D crosshair (which also
/// defines the displayed slice for each orientation), and display settings.
/// </summary>
public sealed class SliceViewerState : IDisposable
{
    private readonly IVolumeService _volumeService;
    private readonly int[] _coords = new int[3];

    private ReadonlyBig3DArray? _volume;
    private VolumeMetadata? _metadata;

    public SliceViewerState(IVolumeService volumeService)
    {
        _volumeService = volumeService ?? throw new ArgumentNullException(nameof(volumeService));
        _volumeService.VolumeChanged += OnVolumeChanged;
        ApplyVolume(notify: false);
    }

    /// <summary>Raised when the visible slice content, crosshair, zoom or display settings change.</summary>
    public event EventHandler? Changed;

    public ReadonlyBig3DArray? Volume => _volume;

    public VolumeMetadata? Metadata => _metadata;

    public bool HasVolume => _volume is not null && _metadata is not null;

    public int X => _coords[0];

    public int Y => _coords[1];

    public int Z => _coords[2];

    public DisplayCurve Curve { get; private set; } = DisplayCurve.Default;

    public bool CurveMode { get; private set; } = true;

    public bool PhysicalMode { get; private set; } = true;

    public static (int WidthAxis, int HeightAxis, int SliceAxis) Axes(SliceOrientation orientation) => orientation switch
    {
        SliceOrientation.Axial => (0, 1, 2),
        SliceOrientation.Coronal => (0, 2, 1),
        SliceOrientation.Sagittal => (1, 2, 0),
        _ => throw new ArgumentOutOfRangeException(nameof(orientation))
    };

    public static string OrientationName(SliceOrientation orientation) => orientation switch
    {
        SliceOrientation.Axial => I18n.T("slice.orientation.axial", "Axial (XY)"),
        SliceOrientation.Coronal => I18n.T("slice.orientation.coronal", "Coronal (XZ)"),
        SliceOrientation.Sagittal => I18n.T("slice.orientation.sagittal", "Sagittal (YZ)"),
        _ => orientation.ToString()
    };

    public int PlaneWidth(SliceOrientation orientation)
    {
        var (widthAxis, _, _) = Axes(orientation);
        return Dimension(widthAxis);
    }

    public int PlaneHeight(SliceOrientation orientation)
    {
        var (_, heightAxis, _) = Axes(orientation);
        return Dimension(heightAxis);
    }

    public int DimensionOf(SliceOrientation orientation)
    {
        var (_, _, sliceAxis) = Axes(orientation);
        return Dimension(sliceAxis);
    }

    public int PlaneSlice(SliceOrientation orientation)
    {
        var (_, _, sliceAxis) = Axes(orientation);
        return _coords[sliceAxis];
    }

    public int PlaneCrosshairX(SliceOrientation orientation)
    {
        var (widthAxis, _, _) = Axes(orientation);
        return _coords[widthAxis];
    }

    public int PlaneCrosshairY(SliceOrientation orientation)
    {
        var (_, heightAxis, _) = Axes(orientation);
        return _coords[heightAxis];
    }

    public double PlaneSpacingX(SliceOrientation orientation)
    {
        var (widthAxis, _, _) = Axes(orientation);
        return SpacingComponent(widthAxis);
    }

    public double PlaneSpacingY(SliceOrientation orientation)
    {
        var (_, heightAxis, _) = Axes(orientation);
        return SpacingComponent(heightAxis);
    }

    public void SetPhysicalMode(bool value)
    {
        if (PhysicalMode == value)
            return;
        PhysicalMode = value;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetCurveMode(bool value)
    {
        if (CurveMode == value)
            return;
        CurveMode = value;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetCurve(DisplayCurve curve)
    {
        Curve = curve ?? throw new ArgumentNullException(nameof(curve));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void MoveSlice(SliceOrientation orientation, int delta)
    {
        if (!HasVolume || delta == 0)
            return;

        var (_, _, sliceAxis) = Axes(orientation);
        var next = Math.Clamp(_coords[sliceAxis] + delta, 0, Dimension(sliceAxis) - 1);
        if (next == _coords[sliceAxis])
            return;
        _coords[sliceAxis] = next;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetPlaneCrosshair(SliceOrientation orientation, int planeX, int planeY)
    {
        if (!HasVolume)
            return;

        var (widthAxis, heightAxis, _) = Axes(orientation);
        var x = Math.Clamp(planeX, 0, Dimension(widthAxis) - 1);
        var y = Math.Clamp(planeY, 0, Dimension(heightAxis) - 1);
        if (_coords[widthAxis] == x && _coords[heightAxis] == y)
            return;

        _coords[widthAxis] = x;
        _coords[heightAxis] = y;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        _volumeService.VolumeChanged -= OnVolumeChanged;
    }

    private void OnVolumeChanged(object? sender, EventArgs e) => ApplyVolume(notify: true);

    private void ApplyVolume(bool notify)
    {
        _volume = _volumeService.Volume;
        _metadata = _volumeService.Metadata;

        if (_volume is not null)
        {
            _coords[0] = _volume.X / 2;
            _coords[1] = _volume.Y / 2;
            _coords[2] = _volume.Z / 2;
        }
        else
        {
            _coords[0] = _coords[1] = _coords[2] = 0;
        }

        if (notify)
            Changed?.Invoke(this, EventArgs.Empty);
    }

    private int Dimension(int axis) => _volume switch
    {
        null => 0,
        _ => axis switch { 0 => _volume.X, 1 => _volume.Y, _ => _volume.Z }
    };

    private double SpacingComponent(int axis)
    {
        if (_metadata is null)
            return 1.0;

        var spacing = _metadata.Spacing;
        return axis switch { 0 => spacing.X, 1 => spacing.Y, _ => spacing.Z };
    }
}
