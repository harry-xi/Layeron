using Microsoft.VisualStudio.TestTools.UnitTesting;
using Layeron.App.ViewModels;
using Layeron.Big3DArray;
using Layeron.Contracts;
using Layeron.Core;
using Layeron.Storage.Sqlite;

namespace Layeron.App.Test;

[TestClass]
public sealed class SliceViewerStateTests
{
    private static (VolumeService Service, SliceViewerState State, Big3DArray<byte> Volume) CreateLoaded()
    {
        var service = new VolumeService();
        var state = new SliceViewerState(service);
        var volume = new Big3DArray<byte>(10, 20, 30);
        var metadata = new VolumeMetadata(
            10, 20, 30, PixelElementType.Byte, new PhysicalSpacing(0.5, 0.8, 2.0), "mm");
        service.SetVolume(volume, metadata);
        return (service, state, volume);
    }

    [TestMethod]
    public void Loading_volume_centers_crosshair_and_notifies()
    {
        var (_, state, _) = CreateLoaded();
        using var _state = state;

        Assert.IsTrue(state.HasVolume);
        Assert.AreEqual(5, state.X);
        Assert.AreEqual(10, state.Y);
        Assert.AreEqual(15, state.Z);
    }

    [TestMethod]
    public void Orthogonal_planes_have_expected_axes_and_shared_crosshair()
    {
        var (_, state, _) = CreateLoaded();
        using var _state = state;

        Assert.AreEqual(10, state.PlaneWidth(SliceOrientation.Axial));
        Assert.AreEqual(20, state.PlaneHeight(SliceOrientation.Axial));
        Assert.AreEqual(30, state.DimensionOf(SliceOrientation.Axial));
        Assert.AreEqual(0.5, state.PlaneSpacingX(SliceOrientation.Axial));
        Assert.AreEqual(0.8, state.PlaneSpacingY(SliceOrientation.Axial));

        Assert.AreEqual(10, state.PlaneWidth(SliceOrientation.Coronal));
        Assert.AreEqual(30, state.PlaneHeight(SliceOrientation.Coronal));
        Assert.AreEqual(20, state.DimensionOf(SliceOrientation.Coronal));
        Assert.AreEqual(0.5, state.PlaneSpacingX(SliceOrientation.Coronal));
        Assert.AreEqual(2.0, state.PlaneSpacingY(SliceOrientation.Coronal));

        Assert.AreEqual(20, state.PlaneWidth(SliceOrientation.Sagittal));
        Assert.AreEqual(30, state.PlaneHeight(SliceOrientation.Sagittal));
        Assert.AreEqual(10, state.DimensionOf(SliceOrientation.Sagittal));
        Assert.AreEqual(0.8, state.PlaneSpacingX(SliceOrientation.Sagittal));
        Assert.AreEqual(2.0, state.PlaneSpacingY(SliceOrientation.Sagittal));

        state.SetPlaneCrosshair(SliceOrientation.Axial, 2, 3);
        Assert.AreEqual((2, 3, 15), (state.X, state.Y, state.Z));

        state.SetPlaneCrosshair(SliceOrientation.Coronal, 4, 6);
        Assert.AreEqual((4, 3, 6), (state.X, state.Y, state.Z));

        state.SetPlaneCrosshair(SliceOrientation.Sagittal, 7, 8);
        Assert.AreEqual((4, 7, 8), (state.X, state.Y, state.Z));

        state.MoveSlice(SliceOrientation.Axial, 2);
        Assert.AreEqual((4, 7, 10), (state.X, state.Y, state.Z));
        state.MoveSlice(SliceOrientation.Coronal, 1);
        Assert.AreEqual((4, 8, 10), (state.X, state.Y, state.Z));
        state.MoveSlice(SliceOrientation.Sagittal, -3);
        Assert.AreEqual((1, 8, 10), (state.X, state.Y, state.Z));
    }

    [TestMethod]
    public void Sqlite_project_flows_into_volume_service_and_slice_state()
    {
        var directory = Path.Combine(Path.GetTempPath(), "layeron-app-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "project.layeron");
            var source = new Big3DArray<ushort>(4, 3, 2);
            source[1, 2, 1] = 65000;
            var metadata = new VolumeMetadata(
                4, 3, 2, PixelElementType.UInt16, new PhysicalSpacing(0.7, 0.7, 1.4), "mm");
            SqliteProjectWriter.CreateVolumeProject(path, source, metadata);

            using var project = SqliteProject.OpenReadOnly(path);
            var loaded = project.LoadVolume();
            var readMetadata = project.ReadVolumeMetadata();

            var service = new VolumeService();
            using var state = new SliceViewerState(service);
            service.SetVolume(loaded, readMetadata);

            Assert.IsTrue(state.HasVolume);
            Assert.AreEqual(2, state.X);
            Assert.AreEqual(1, state.Y);
            Assert.AreEqual(1, state.Z);
            Assert.AreEqual(metadata, state.Metadata);
            Assert.AreEqual(65000, ((ReadonlyBig3DArray<ushort>)state.Volume!)[1, 2, 1]);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
