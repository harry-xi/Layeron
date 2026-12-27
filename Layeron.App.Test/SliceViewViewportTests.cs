using Aprillz.MewUI;
using Layeron.App.Controls;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Layeron.App.Test;

[TestClass]
public sealed class SliceViewViewportTests
{
    [TestMethod]
    public void Auto_fit_resets_fitted_views_but_preserves_zoomed_in_views()
    {
        var viewport = new SliceViewViewport();
        Assert.IsTrue(viewport.IsFitted);
        Assert.IsFalse(viewport.TryAutoFit());

        // Panning at fit zoom puts the image off-center; the next auto-fit trigger recenters it.
        viewport.PanBy(24, -12);
        Assert.IsFalse(viewport.IsFitted);
        Assert.IsTrue(viewport.TryAutoFit());
        Assert.IsTrue(viewport.IsFitted);
        Assert.IsFalse(viewport.IsZoomedBeyondFit);

        // Zooming out still leaves the whole image inside the viewport, so auto-fit fills it again.
        viewport.ZoomAt(0.5, new Point(120, 180), 400, 400);
        Assert.IsTrue(viewport.Zoom < 1.0);
        Assert.IsFalse(viewport.IsZoomedBeyondFit);
        Assert.IsTrue(viewport.TryAutoFit());
        Assert.AreEqual(1.0, viewport.Zoom);
        Assert.IsTrue(viewport.IsFitted);

        // Zooming in past the fit limit is a deliberate inspection view: auto-fit leaves it alone.
        viewport.ZoomAt(2.0, new Point(120, 180), 400, 400);
        Assert.IsTrue(viewport.IsZoomedBeyondFit);
        var zoom = viewport.Zoom;
        var pan = viewport.Pan;
        Assert.IsFalse(viewport.TryAutoFit());
        Assert.AreEqual(zoom, viewport.Zoom);
        Assert.AreEqual(pan, viewport.Pan);

        // Zooming back down below the fit limit makes it eligible for auto-fit again.
        viewport.ZoomAt(0.2, new Point(120, 180), 400, 400);
        Assert.IsFalse(viewport.IsZoomedBeyondFit);
        Assert.IsTrue(viewport.TryAutoFit());
        Assert.AreEqual(1.0, viewport.Zoom);
        Assert.IsTrue(viewport.IsFitted);

        viewport.ZoomAt(3.0, new Point(200, 200), 400, 400);
        viewport.Reset();
        Assert.IsTrue(viewport.IsFitted);
        Assert.IsTrue(viewport.TryAutoFit() == false);
    }

    [TestMethod]
    public void Zoom_at_keeps_the_image_point_under_the_pointer()
    {
        var viewport = new SliceViewViewport();
        // At zoom 1 with no pan, image center is view center (200, 200). Zoom 2x around (100, 200).
        viewport.ZoomAt(2.0, new Point(100, 200), 400, 400);

        Assert.AreEqual(2.0, viewport.Zoom, 1e-9);
        // The pointer's image point is 100 px left of the image center; at 2x the image center must
        // sit 200 px right of the pointer, i.e. at view x=300 -> pan = 300 - 200 = 100.
        Assert.AreEqual(100.0, viewport.Pan.X, 1e-4);
        Assert.AreEqual(0.0, viewport.Pan.Y, 1e-4);

        // Invalid factors or sizes do nothing.
        var zoom = viewport.Zoom;
        var pan = viewport.Pan;
        viewport.ZoomAt(double.NaN, new Point(0, 0), 400, 400);
        viewport.ZoomAt(0, new Point(0, 0), 400, 400);
        viewport.ZoomAt(2, new Point(0, 0), 0, 400);
        Assert.AreEqual(zoom, viewport.Zoom);
        Assert.AreEqual(pan, viewport.Pan);
    }
}
