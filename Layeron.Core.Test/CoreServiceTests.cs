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

    [TestMethod]
    public async Task Volume_service_snapshot_pair_stays_consistent_under_concurrent_updates()
    {
        var service = new VolumeService();
        var volumeA = new Big3DArray<byte>(2, 3, 4);
        var metadataA = new VolumeMetadata(2, 3, 4, PixelElementType.Byte, PhysicalSpacing.Unit);
        var volumeB = new Big3DArray<byte>(5, 6, 7);
        var metadataB = new VolumeMetadata(5, 6, 7, PixelElementType.Byte, PhysicalSpacing.Unit);

        var writer = Task.Run(() =>
        {
            for (var i = 0; i < 4000; i++)
            {
                switch (i % 3)
                {
                    case 0:
                        service.SetVolume(volumeA, metadataA);
                        break;
                    case 1:
                        service.SetVolume(volumeB, metadataB);
                        break;
                    default:
                        service.Clear();
                        break;
                }
            }
        });

        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 4000; i++)
            {
                if (service.TryGetSnapshot(out var volume, out var metadata))
                {
                    Assert.IsNotNull(volume);
                    Assert.IsNotNull(metadata);
                    Assert.AreEqual(volume.X, metadata.Width);
                    Assert.AreEqual(volume.Y, metadata.Height);
                    Assert.AreEqual(volume.Z, metadata.Depth);
                    Assert.AreEqual(volume.ElementType, metadata.ElementType);
                }
                else
                {
                    Assert.IsNull(metadata);
                }

                var singleVolume = service.Volume;
                if (singleVolume is not null)
                {
                    Assert.IsTrue(
                        (singleVolume.X == 2 && singleVolume.Y == 3 && singleVolume.Z == 4) ||
                        (singleVolume.X == 5 && singleVolume.Y == 6 && singleVolume.Z == 7));
                }

                var singleMetadata = service.Metadata;
                if (singleMetadata is not null)
                {
                    Assert.IsTrue(
                        (singleMetadata.Width == 2 && singleMetadata.Height == 3 && singleMetadata.Depth == 4) ||
                        (singleMetadata.Width == 5 && singleMetadata.Height == 6 && singleMetadata.Depth == 7));
                }
            }
        })).ToArray();

        await Task.WhenAll([writer, .. readers]);
    }

    [TestMethod]
    public async Task Session_service_concurrent_open_and_close_keeps_state_and_events_consistent()
    {
        var service = new SessionService();
        var events = new List<SessionChangedEventArgs>();
        var eventGate = new Lock();
        service.Changed += (_, args) =>
        {
            lock (eventGate)
                events.Add(args);
        };

        const int workerCount = 32;
        var openTasks = Enumerable.Range(0, workerCount)
            .Select(i => Task.Run(() => service.Open($@"C:\data\project{i}.layeron")))
            .ToArray();
        await Task.WhenAll(openTasks);

        Assert.IsNotNull(service.Current);
        Assert.AreEqual(workerCount, events.Count);
        Assert.AreEqual(1, events.Count(args => args.Kind == SessionChangeKind.Opened));
        Assert.AreEqual(workerCount - 1, events.Count(args => args.Kind == SessionChangeKind.Switched));
        Assert.IsTrue(events.All(args => args.Current is not null));
        Assert.IsTrue(events.Where(args => args.Kind == SessionChangeKind.Opened).All(args => args.Previous is null));
        Assert.IsTrue(events.Where(args => args.Kind == SessionChangeKind.Switched).All(args => args.Previous is not null));

        var closeTasks = Enumerable.Range(0, workerCount)
            .Select(_ => Task.Run(service.Close))
            .ToArray();
        await Task.WhenAll(closeTasks);

        Assert.IsNull(service.Current);
        Assert.AreEqual(workerCount + 1, events.Count);
        Assert.AreEqual(1, events.Count(args => args.Kind == SessionChangeKind.Closed));
        Assert.AreEqual(1, events.Count(args => args.Current is null));
        Assert.IsTrue(events.Single(args => args.Kind == SessionChangeKind.Closed).Previous is not null);
    }
}
