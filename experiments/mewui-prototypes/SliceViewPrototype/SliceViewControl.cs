using System.Numerics;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Rendering;

namespace Layeron.Prototypes.SliceView;

public readonly record struct VoxelSpacing(double X, double Y, double Z);

public sealed class SyntheticVolume
{
    public SyntheticVolume(int width, int height, int depth)
    {
        Width = width;
        Height = height;
        Depth = depth;
    }

    public int Width { get; }
    public int Height { get; }
    public int Depth { get; }

    /// <summary>Procedural 16-bit value (0..65535) at a voxel.</summary>
    public ushort GetValue(int x, int y, int z)
    {
        double nx = (x - Width * 0.5) / (Width * 0.5);
        double ny = (y - Height * 0.5) / (Height * 0.5);
        double nz = (z - Depth * 0.5) / (Depth * 0.5);

        // Background ramp.
        double v = 4000 + 3000 * (x / (double)Width);

        // Bright anisotropic ellipsoid ("bone").
        double d = nx * nx / 0.30 + ny * ny / 0.16 + nz * nz / 0.55;
        if (d < 1.0)
        {
            v += 50000 * Math.Pow(1.0 - d, 0.35);
        }

        // Dark cylinder / hole inside.
        double hole = Math.Pow(nx / 0.18, 2) + Math.Pow(ny / 0.18, 2);
        if (hole < 1.0 && Math.Abs(nz) < 0.85)
        {
            v -= 20000 * (1.0 - hole);
        }

        // A sharper high-density spot for curve contrast.
        double spot = Math.Pow((nx - 0.45) / 0.10, 2) + Math.Pow((ny - 0.35) / 0.10, 2) + Math.Pow(nz / 0.25, 2);
        if (spot < 1.0)
        {
            v += 20000 * (1.0 - spot);
        }

        return (ushort)Math.Clamp(v, 0, 65535);
    }
}

/// <summary>
/// Prototype slice view: 16-bit gray with a piecewise-linear mapping curve, physical or pixel-equal
/// rendering, a pixel-space-shaped brush onto a sparse mask, crosshair and pan/zoom.
/// </summary>
public sealed class SliceViewControl : FrameworkElement
{
    private const int BrushScreenRadius = 12;
    private const double ViewMargin = 28;

    private readonly SyntheticVolume _volume;
    private readonly VoxelSpacing _spacing;

    private WriteableBitmap? _bitmap;
    private IImage? _image;
    private readonly bool[][] _mask;

    private int _slice;
    private double _zoom = 1.0;
    private Vector2 _pan;
    private Vector2 _crosshair;
    private Point _mousePosition;
    private bool _panning;
    private bool _painting;
    private Point _lastPanPoint;
    private double _currentScaleX = 1.0;
    private double _currentScaleY = 1.0;
    private Rect _imageRect;

    public SliceViewControl(SyntheticVolume volume, VoxelSpacing spacing)
    {
        _volume = volume;
        _spacing = spacing;
        _mask = new bool[volume.Depth][];
        for (int z = 0; z < _mask.Length; z++)
        {
            _mask[z] = new bool[volume.Width * volume.Height];
        }

        _slice = volume.Depth / 2;
        _crosshair = new Vector2(volume.Width * 0.5f, volume.Height * 0.5f);
    }

    public event Action<string>? InfoChanged;

    public bool PhysicalMode
    {
        get;
        set
        {
            field = value;
            InvalidateVisual();
        }
    } = true;

    public bool CurveMode
    {
        get;
        set
        {
            field = value;
            RebuildBitmap();
            InvalidateVisual();
        }
    } = true;

    public string Describe()
    {
        return $"slice {_slice + 1}/{_volume.Depth} | {_volume.Width}x{_volume.Height} ushort | "
             + $"spacing {_spacing.X:0.00}/{_spacing.Y:0.00}/{_spacing.Z:0.00} mm | "
             + $"zoom {_zoom:0.00}x | {(_pan.LengthSquared() > 1 ? "panned" : "centered")}";
    }

    public void ResetView()
    {
        _zoom = 1.0;
        _pan = Vector2.Zero;
        InvalidateVisual();
    }

    protected override void OnRender(IGraphicsContext context)
    {
        base.OnRender(context);

        if (RenderSize.Width <= 0 || RenderSize.Height <= 0)
        {
            return;
        }

        EnsureBitmap();

        context.FillRectangle(new Rect(0, 0, RenderSize.Width, RenderSize.Height), Color.FromRgb(24, 24, 28));

        double physicalW = _volume.Width * (PhysicalMode ? _spacing.X : 1.0);
        double physicalH = _volume.Height * (PhysicalMode ? _spacing.Y : 1.0);
        double fit = Math.Min(
            (RenderSize.Width - ViewMargin * 2) / physicalW,
            (RenderSize.Height - ViewMargin * 2) / physicalH);
        double screenW = physicalW * fit * _zoom;
        double screenH = physicalH * fit * _zoom;
        _currentScaleX = screenW / _volume.Width;
        _currentScaleY = screenH / _volume.Height;

        double x = (RenderSize.Width - screenW) * 0.5 + _pan.X;
        double y = (RenderSize.Height - screenH) * 0.5 + _pan.Y;
        _imageRect = new Rect(x, y, screenW, screenH);

        if (_image is not null)
        {
            context.DrawImage(_image, _imageRect);
        }

        var gridColor = Color.FromArgb(140, 255, 255, 255);
        context.DrawRectangle(_imageRect, gridColor, 1);

        // Crosshair in voxel coordinates.
        double cx = _imageRect.X + (_crosshair.X + 0.5) * _currentScaleX;
        double cy = _imageRect.Y + (_crosshair.Y + 0.5) * _currentScaleY;
        var crossColor = Color.FromArgb(230, 255, 220, 80);
        if (cx >= _imageRect.X && cx <= _imageRect.Right)
        {
            context.DrawLine(new Point(cx, _imageRect.Y), new Point(cx, _imageRect.Bottom), crossColor, 1);
        }
        if (cy >= _imageRect.Y && cy <= _imageRect.Bottom)
        {
            context.DrawLine(new Point(_imageRect.X, cy), new Point(_imageRect.Right, cy), crossColor, 1);
        }

        // Brush ring: always a screen-space circle; the voxel footprint becomes an ellipse under
        // physical stretch, which is exactly the "screen-shape-preserving" brush behavior.
        var ringColor = Color.FromArgb(230, 255, 255, 255);
        context.DrawEllipse(
            new Rect(_mousePosition.X - BrushScreenRadius, _mousePosition.Y - BrushScreenRadius,
                BrushScreenRadius * 2, BrushScreenRadius * 2),
            ringColor, 1.5);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);

        if (e.ShiftKey)
        {
            double factor = Math.Exp(e.Delta.Y * 0.15);
            double newZoom = Math.Clamp(_zoom * factor, 0.2, 30.0);

            // Zoom around pointer.
            double dx = e.GetPosition(this).X - (RenderSize.Width * 0.5 + _pan.X);
            double dy = e.GetPosition(this).Y - (RenderSize.Height * 0.5 + _pan.Y);
            double applied = newZoom / _zoom;
            _pan.X = (float)(e.GetPosition(this).X - RenderSize.Width * 0.5 - dx * applied);
            _pan.Y = (float)(e.GetPosition(this).Y - RenderSize.Height * 0.5 - dy * applied);
            _zoom = newZoom;
        }
        else
        {
            int delta = e.Delta.Y > 0 ? -1 : 1;
            _slice = Math.Clamp(_slice + delta, 0, _volume.Depth - 1);
            RebuildBitmap();
            InfoChanged?.Invoke(Describe());
        }

        InvalidateVisual();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        var pos = e.GetPosition(this);

        if (e.Button == MouseButton.Right)
        {
            if (ScreenToVoxel(pos, out float vx, out float vy))
            {
                _crosshair = new Vector2(vx, vy);
                InvalidateVisual();
            }
            return;
        }

        if (e.Button != MouseButton.Left)
        {
            return;
        }

        if (e.ControlKey)
        {
            _painting = true;
            PaintAt(pos);
        }
        else
        {
            _panning = true;
            _lastPanPoint = pos;
        }

        if (FindVisualRoot() is Window window)
        {
            window.CaptureMouse(this);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _mousePosition = e.GetPosition(this);

        if (_panning)
        {
            var pos = _mousePosition;
            _pan.X += (float)(pos.X - _lastPanPoint.X);
            _pan.Y += (float)(pos.Y - _lastPanPoint.Y);
            _lastPanPoint = pos;
        }
        else if (_painting)
        {
            PaintAt(_mousePosition);
        }

        InvalidateVisual();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);

        if (e.Button == MouseButton.Left)
        {
            _panning = false;
            _painting = false;
        }

        if (FindVisualRoot() is Window window)
        {
            window.ReleaseMouseCapture();
        }
    }

    protected override void OnDispose()
    {
        base.OnDispose();
        _image?.Dispose();
        _image = null;
        _bitmap?.Dispose();
        _bitmap = null;
    }

    private void EnsureBitmap()
    {
        if (_bitmap is not null)
        {
            return;
        }

        _bitmap = new WriteableBitmap(_volume.Width, _volume.Height, clear: false, hasAlpha: false);
        _image = GetGraphicsFactory().CreateImageView(_bitmap);
        RebuildBitmap();
    }

    private void PaintAt(Point screenPos)
    {
        if (!ScreenToVoxel(screenPos, out float vx, out float vy))
        {
            return;
        }

        // Screen radius -> voxel extents. Under physical stretch the two scales differ, so a
        // screen circle is an ellipse in voxel space.
        double rx = BrushScreenRadius / Math.Max(_currentScaleX, 1e-6);
        double ry = BrushScreenRadius / Math.Max(_currentScaleY, 1e-6);

        int minX = Math.Max(0, (int)Math.Floor(vx - rx));
        int maxX = Math.Min(_volume.Width - 1, (int)Math.Ceiling(vx + rx));
        int minY = Math.Max(0, (int)Math.Floor(vy - ry));
        int maxY = Math.Min(_volume.Height - 1, (int)Math.Ceiling(vy + ry));
        bool[] plane = _mask[_slice];
        bool changed = false;

        for (int y = minY; y <= maxY; y++)
        {
            double ny = (y - vy) / ry;
            for (int x = minX; x <= maxX; x++)
            {
                double nx = (x - vx) / rx;
                if (nx * nx + ny * ny <= 1.0)
                {
                    int index = y * _volume.Width + x;
                    if (!plane[index])
                    {
                        plane[index] = true;
                        changed = true;
                    }
                }
            }
        }

        if (changed)
        {
            RebuildBitmap();
            InvalidateVisual();
        }
    }

    private bool ScreenToVoxel(Point screenPos, out float vx, out float vy)
    {
        vx = 0;
        vy = 0;
        if (_imageRect.Width <= 0 || _imageRect.Height <= 0)
        {
            return false;
        }

        double fx = (screenPos.X - _imageRect.X) / _currentScaleX;
        double fy = (screenPos.Y - _imageRect.Y) / _currentScaleY;
        if (fx < -0.5 || fy < -0.5 || fx > _volume.Width + 0.5 || fy > _volume.Height + 0.5)
        {
            return false;
        }

        vx = (float)fx;
        vy = (float)fy;
        return true;
    }

    private void RebuildBitmap()
    {
        if (_bitmap is null)
        {
            return;
        }

        using var ctx = _bitmap.LockForWrite();
        Span<uint> pixels = ctx.PixelsUInt32;
        int width = ctx.Width;
        int height = ctx.Height;
        bool[] plane = _mask[_slice];

        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            for (int x = 0; x < width; x++)
            {
                ushort raw = _volume.GetValue(x, y, _slice);
                double t = raw / 65535.0;
                double mapped = CurveMode ? EvaluateCurve(t) : t;
                int gray = (int)Math.Round(Math.Clamp(mapped, 0.0, 1.0) * 255.0);

                int r = gray;
                int g = gray;
                int b = gray;

                if (plane[row + x])
                {
                    // Composite a translucent mask color (orange) over gray.
                    r = (int)(gray * 0.45 + 255 * 0.55);
                    g = (int)(gray * 0.45 + 140 * 0.55);
                    b = (int)(gray * 0.45 + 30 * 0.55);
                }

                pixels[row + x] = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
            }
        }
    }

    /// <summary>Piecewise-linear mapping curve (kept simple for the prototype).</summary>
    private static double EvaluateCurve(double t)
    {
        ReadOnlySpan<(double X, double Y)> points =
        [
            (0.00, 0.00),
            (0.15, 0.02),
            (0.35, 0.18),
            (0.55, 0.62),
            (0.75, 0.92),
            (1.00, 1.00),
        ];

        for (int i = 1; i < points.Length; i++)
        {
            if (t <= points[i].X)
            {
                var a = points[i - 1];
                var b = points[i];
                double u = (t - a.X) / (b.X - a.X);
                return a.Y + (b.Y - a.Y) * u;
            }
        }

        return 1.0;
    }
}
