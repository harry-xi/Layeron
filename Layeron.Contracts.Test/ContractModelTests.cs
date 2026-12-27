using Microsoft.VisualStudio.TestTools.UnitTesting;
using Layeron.Big3DArray;
using Layeron.Contracts;

namespace Layeron.Contracts.Test;

[TestClass]
public sealed class ContractModelTests
{
    [TestMethod]
    public void Linear_curve_maps_identity_and_clamps()
    {
        Assert.AreEqual(0.0, DisplayCurve.Linear.Evaluate(-1.0), 1e-12);
        Assert.AreEqual(0.25, DisplayCurve.Linear.Evaluate(0.25), 1e-12);
        Assert.AreEqual(1.0, DisplayCurve.Linear.Evaluate(2.0), 1e-12);
    }

    [TestMethod]
    public void Piecewise_curve_interpolates_control_points()
    {
        var curve = DisplayCurve.Default;

        Assert.AreEqual(0.0, curve.Evaluate(0.0), 1e-12);
        Assert.AreEqual(0.02, curve.Evaluate(0.15), 1e-12);
        Assert.AreEqual(0.18 + (0.62 - 0.18) / 2.0, curve.Evaluate(0.45), 1e-12);
        Assert.AreEqual(1.0, curve.Evaluate(1.0), 1e-12);
    }

    [TestMethod]
    public void Curve_rejects_invalid_control_points()
    {
        Assert.Throws<ArgumentException>(() =>
            _ = new DisplayCurve([new DisplayCurvePoint(0, 0)]));
        Assert.Throws<ArgumentException>(() =>
            _ = new DisplayCurve([
                new DisplayCurvePoint(0.5, 0),
                new DisplayCurvePoint(0.5, 1),
            ]));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            _ = new DisplayCurve([
                new DisplayCurvePoint(0, 0),
                new DisplayCurvePoint(1.2, 1),
            ]));
        // A grayscale mapping may stay flat but must never decrease as intensity increases.
        Assert.Throws<ArgumentException>(() =>
            _ = new DisplayCurve([
                new DisplayCurvePoint(0, 0),
                new DisplayCurvePoint(0.4, 0.6),
                new DisplayCurvePoint(0.7, 0.5),
                new DisplayCurvePoint(1, 1),
            ]));
    }

    [TestMethod]
    public void Physical_spacing_reports_anisotropy_and_minimum()
    {
        var spacing = new PhysicalSpacing(0.6, 0.9, 2.5);

        Assert.IsFalse(spacing.IsIsotropic);
        Assert.IsTrue(spacing.IsPositiveFinite);
        Assert.AreEqual(0.6, spacing.Min, 1e-12);
        Assert.IsTrue(PhysicalSpacing.Unit.IsIsotropic);
    }

    [TestMethod]
    public void Volume_metadata_reports_dimensions_and_voxel_count()
    {
        var metadata = new VolumeMetadata(10, 20, 30, PixelElementType.UInt16, PhysicalSpacing.Unit);

        Assert.AreEqual(6000L, metadata.VoxelCount);
        Assert.AreEqual(PixelElementType.UInt16, metadata.ElementType);
    }
}
