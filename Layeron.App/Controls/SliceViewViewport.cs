using System.Numerics;
using Aprillz.MewUI;

namespace Layeron.App.Controls;

/// <summary>
/// Pan/zoom state of one slice view. <see cref="Zoom"/> is relative to the fit-to-view scale (1.0
/// means the whole image fills the viewport as far as its aspect ratio allows, touching the limiting
/// axis with no viewport margin). <see cref="TryAutoFit"/> is the auto-fill policy: as long as the
/// view has not been zoomed in past the fit limit (<see cref="Zoom"/> &gt; 1), first display,
/// render-mode switches and viewport size changes reset it to the fitted view; a zoomed-in view
/// keeps its zoom and pan.
/// </summary>
public sealed class SliceViewViewport
{
    public const double MinZoom = 0.2;
    public const double MaxZoom = 30.0;

    // Wheel arithmetic can leave a zoom a hair above 1.0; do not treat that as a deliberate zoom-in.
    private const double FitEpsilon = 1e-6;

    public double Zoom { get; private set; } = 1.0;

    public Vector2 Pan { get; private set; } = Vector2.Zero;

    /// <summary>True when the image is zoomed beyond the size that fits completely inside the viewport.</summary>
    public bool IsZoomedBeyondFit => Zoom > 1.0 + FitEpsilon;

    /// <summary>True when the view is showing the fitted framing (zoom 1 and no pan offset).</summary>
    public bool IsFitted =>
        !IsZoomedBeyondFit &&
        Math.Abs(Zoom - 1.0) <= FitEpsilon &&
        Pan == Vector2.Zero;

    /// <summary>
    /// Auto-fill if the view has not been zoomed beyond the fit limit: resets zoom to the fitted
    /// scale and clears pan. Returns true when the view changed.
    /// </summary>
    public bool TryAutoFit()
    {
        if (IsZoomedBeyondFit)
            return false;

        var changed = Math.Abs(Zoom - 1.0) > FitEpsilon || Pan != Vector2.Zero;
        Zoom = 1.0;
        Pan = Vector2.Zero;
        return changed;
    }

    /// <summary>Unconditionally returns to the fitted view.</summary>
    public void Reset()
    {
        Zoom = 1.0;
        Pan = Vector2.Zero;
    }

    public void PanBy(double deltaX, double deltaY)
    {
        Pan = new Vector2(Pan.X + (float)deltaX, Pan.Y + (float)deltaY);
    }

    /// <summary>
    /// Zooms by <paramref name="factor"/> around <paramref name="pointer"/> (view coordinates) so the
    /// image point under the pointer stays put.
    /// </summary>
    public void ZoomAt(double factor, Point pointer, double viewWidth, double viewHeight)
    {
        if (!double.IsFinite(factor) || factor <= 0 || viewWidth <= 0 || viewHeight <= 0)
            return;

        var newZoom = Math.Clamp(Zoom * factor, MinZoom, MaxZoom);
        var applied = newZoom / Math.Max(Zoom, 1e-9);
        var dx = pointer.X - (viewWidth * 0.5 + Pan.X);
        var dy = pointer.Y - (viewHeight * 0.5 + Pan.Y);
        Pan = new Vector2(
            (float)(pointer.X - viewWidth * 0.5 - dx * applied),
            (float)(pointer.Y - viewHeight * 0.5 - dy * applied));
        Zoom = newZoom;
    }
}
