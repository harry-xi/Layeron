using Microsoft.VisualStudio.TestTools.UnitTesting;
using Layeron.Big3DArray;
using Layeron.Contracts;
using Layeron.Core;

namespace Layeron.Core.Test;

[TestClass]
public sealed class CoreServiceTests
{
    [TestMethod]
    public void Session_service_tracks_open_switch_and_close()
    {
        var service = new SessionService();
        var events = new List<SessionChangedEventArgs>();
        service.Changed += (_, args) => events.Add(args);

        service.Open(@"C:\data\first.layeron");
        service.Open(@"C:\data\second.layeron");
        service.Close();
        service.Close();

        Assert.AreEqual(3, events.Count);
        Assert.AreEqual(SessionChangeKind.Opened, events[0].Kind);
        Assert.AreEqual("first", events[0].Current!.Name);
        Assert.AreEqual(SessionChangeKind.Switched, events[1].Kind);
        Assert.AreEqual("second", events[1].Current!.Name);
        Assert.AreEqual("first", events[1].Previous!.Name);
        Assert.AreEqual(SessionChangeKind.Closed, events[2].Kind);
        Assert.IsNull(events[2].Current);
        Assert.IsNull(service.Current);
    }

    [TestMethod]
    public void Volume_service_sets_replaces_and_clears_with_events()
    {
        var service = new VolumeService();
        var events = 0;
        service.VolumeChanged += (_, _) => events++;

        var volume = new Big3DArray<byte>(4, 3, 2);
        volume[1, 2, 1] = 42;
        var metadata = new VolumeMetadata(4, 3, 2, PixelElementType.Byte, new PhysicalSpacing(0.5, 0.5, 1.0), "mm");

        service.SetVolume(volume, metadata);

        Assert.AreSame(volume, service.Volume);
        Assert.AreSame(metadata, service.Metadata);
        Assert.AreEqual(1, events);

        service.Clear();
        Assert.IsNull(service.Volume);
        Assert.IsNull(service.Metadata);
        Assert.AreEqual(2, events);

        service.Clear();
        Assert.AreEqual(2, events);
    }

    [TestMethod]
    public void Volume_service_rejects_mismatched_metadata()
    {
        var service = new VolumeService();
        var volume = new Big3DArray<byte>(4, 3, 2);

        Assert.Throws<ArgumentException>(() => service.SetVolume(
            volume,
            new VolumeMetadata(4, 3, 3, PixelElementType.Byte, PhysicalSpacing.Unit)));
        Assert.Throws<ArgumentException>(() => service.SetVolume(
            volume,
            new VolumeMetadata(4, 3, 2, PixelElementType.UInt16, PhysicalSpacing.Unit)));
        Assert.Throws<ArgumentOutOfRangeException>(() => service.SetVolume(
            volume,
            new VolumeMetadata(4, 3, 2, PixelElementType.Byte, new PhysicalSpacing(0, 1, 1))));
    }
}
