using Microsoft.VisualStudio.TestTools.UnitTesting;
using Layeron.Big3DArray;
using Layeron.Contracts;
using Layeron.Core.Masks;

namespace Layeron.Core.Test;

[TestClass]
public sealed class MaskServiceTests
{
    private const int DimX = 4;
    private const int DimY = 3;
    private const int DimZ = 2;

    [TestMethod]
    public async Task Open_loads_only_visible_masks_and_hidden_loads_on_demand()
    {
        var store = new FakeStore();
        store.Add("Visible", visible: true);
        var hidden = store.Add("Hidden", visible: false);
        using var service = new MaskService();

        await service.OpenAsync(store);

        var masks = service.Masks;
        Assert.AreEqual(2, masks.Count);
        Assert.IsTrue(masks[0].IsLoaded);
        Assert.AreEqual(MaskLoadState.Loaded, masks[0].State);
        Assert.IsFalse(masks[1].IsLoaded);
        Assert.AreEqual(MaskLoadState.Unloaded, masks[1].State);
        Assert.AreEqual(1, store.LoadCount);

        var bitmap = await service.GetBitmapAsync(hidden.Id);
        Assert.AreEqual(MaskLoadState.Loaded, masks[1].State);
        Assert.AreEqual(2, store.LoadCount);
        Assert.AreEqual(DimX, bitmap.SizeX);
        Assert.AreEqual(DimY, bitmap.SizeY);
        Assert.AreEqual(DimZ, bitmap.SizeZ);
    }

    [TestMethod]
    public async Task EnsureLoadedAsync_is_single_flight_and_returns_same_bitmap()
    {
        var store = new FakeStore();
        var record = store.Add("Hidden", visible: false);
        store.LoadGate = new ManualResetEventSlim(false);
        using var service = new MaskService();
        await service.OpenAsync(store);
        var mask = service.Masks.Single();

        var first = mask.EnsureLoadedAsync();
        var second = mask.EnsureLoadedAsync();
        Assert.IsTrue(store.LoadStarted.Wait(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(1, store.LoadCount);
        Assert.IsTrue(mask.IsLoading);
        Assert.AreEqual(MaskLoadState.Unloaded, mask.State);

        store.LoadGate.Set();
        var results = await Task.WhenAll(first, second);

        Assert.AreSame(results[0], results[1]);
        Assert.IsTrue(mask.IsLoaded);
        Assert.IsFalse(mask.IsLoading);
        Assert.AreEqual(MaskLoadState.Loaded, mask.State);
        Assert.AreEqual(1, store.LoadCount);

        var third = await mask.EnsureLoadedAsync();
        Assert.AreSame(results[0], third);
        Assert.AreEqual(1, store.LoadCount);
        _ = record;
    }

    [TestMethod]
    public async Task Caller_cancellation_does_not_abort_shared_load()
    {
        var store = new FakeStore();
        store.Add("Hidden", visible: false);
        store.LoadGate = new ManualResetEventSlim(false);
        using var service = new MaskService();
        await service.OpenAsync(store);
        var mask = service.Masks.Single();

        using var cts = new CancellationTokenSource();
        var canceledWait = mask.EnsureLoadedAsync(cts.Token);
        Assert.IsTrue(store.LoadStarted.Wait(TimeSpan.FromSeconds(5)));
        cts.Cancel();
        await Assert.ThrowsAsync<TaskCanceledException>(() => canceledWait);

        Assert.IsFalse(mask.IsLoaded);
        Assert.IsTrue(mask.IsLoading);
        store.LoadGate.Set();

        var bitmap = await mask.EnsureLoadedAsync();
        Assert.IsTrue(mask.IsLoaded);
        Assert.IsNotNull(bitmap);
        Assert.AreEqual(1, store.LoadCount);
    }

    [TestMethod]
    public async Task Load_failure_returns_to_unloaded_and_can_retry()
    {
        var store = new FakeStore();
        store.Add("Hidden", visible: false);
        store.FailNextLoad = true;
        using var service = new MaskService();
        await service.OpenAsync(store);
        var mask = service.Masks.Single();

        await Assert.ThrowsAsync<InvalidDataException>(() => mask.EnsureLoadedAsync());
        Assert.AreEqual(MaskLoadState.Unloaded, mask.State);
        Assert.IsFalse(mask.IsLoading);
        Assert.AreEqual(1, store.LoadCount);

        var bitmap = await mask.EnsureLoadedAsync();
        Assert.IsTrue(mask.IsLoaded);
        Assert.IsNotNull(bitmap);
        Assert.AreEqual(2, store.LoadCount);
    }

    [TestMethod]
    public async Task Crud_persists_metadata_and_new_visible_mask_is_loaded_empty()
    {
        var store = new FakeStore();
        using var service = new MaskService();
        await service.OpenAsync(store);
        Assert.IsTrue(service.HasProject);

        var created = await service.CreateAsync("  New Mask  ", unchecked((int)0x66FF0000), visible: true);
        Assert.AreEqual("New Mask", created.Name);
        Assert.IsTrue(created.IsVisible);
        Assert.IsTrue(created.IsLoaded);
        Assert.AreEqual(unchecked((int)0x66FF0000), created.ColorArgb);
        Assert.AreEqual(0, store.LoadCount);

        var hidden = await service.CreateAsync("Hidden", colorArgb: null, visible: false);
        Assert.IsFalse(hidden.IsLoaded);
        Assert.AreEqual(MaskLoadState.Unloaded, hidden.State);

        await service.RenameAsync(created.Id, "Renamed");
        Assert.AreEqual("Renamed", created.Name);
        Assert.AreEqual("Renamed", store.Get(created.Id).Name);

        await service.SetColorAsync(created.Id, unchecked((int)0x80AABBCC));
        Assert.AreEqual(unchecked((int)0x80AABBCC), created.ColorArgb);
        Assert.AreEqual(unchecked((int)0x80AABBCC), store.Get(created.Id).ColorArgb);

        await service.SetVisibleAsync(hidden.Id, true);
        Assert.IsTrue(hidden.IsVisible);
        Assert.IsTrue(hidden.IsLoaded);
        Assert.AreEqual(1, store.LoadCount);

        await service.SetVisibleAsync(hidden.Id, false);
        Assert.IsFalse(hidden.IsVisible);
        Assert.IsTrue(hidden.IsLoaded); // hiding does not unload an already loaded bitmap

        await service.DeleteAsync(hidden.Id);
        Assert.AreEqual(1, service.Masks.Count);
        Assert.IsFalse(store.Records.Any(record => record.Id == hidden.Id));
        Assert.AreEqual(1, store.DeletedCount);

        service.Close();
        Assert.IsFalse(service.HasProject);
        Assert.AreEqual(0, service.Masks.Count);
    }

    [TestMethod]
    public async Task Showing_a_mask_rolls_back_visibility_when_loading_fails()
    {
        var store = new FakeStore();
        var record = store.Add("Hidden", visible: false);
        using var service = new MaskService();
        await service.OpenAsync(store);
        var mask = service.Masks.Single();

        store.FailNextLoad = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => service.SetVisibleAsync(record.Id, true));

        Assert.IsFalse(mask.IsVisible);
        Assert.IsFalse(mask.IsLoaded);
        Assert.IsFalse(store.Get(record.Id).Visible);
    }

    [TestMethod]
    public void Rejects_blank_names()
    {
        using var service = new MaskService();
        Assert.ThrowsAsync<ArgumentException>(() => service.CreateAsync("   "));
        Assert.ThrowsAsync<ArgumentException>(() => service.RenameAsync(1, ""));
        Assert.ThrowsAsync<InvalidOperationException>(() => service.GetBitmapAsync(1));
    }

    private sealed class FakeStore : IMaskStore
    {
        private long _nextId = 1;
        private readonly List<MaskRecord> _records = [];

        public List<MaskRecord> Records => _records;
        public int LoadCount;
        public int DeletedCount;
        public int SaveCount;
        public bool FailNextLoad;
        public ManualResetEventSlim? LoadGate;
        public ManualResetEventSlim LoadStarted { get; } = new(false);

        public MaskRecord Add(string name, bool visible, int? colorArgb = null)
        {
            var record = new MaskRecord(
                _nextId++,
                name,
                DimX,
                DimY,
                DimZ,
                1,
                1,
                1,
                64,
                colorArgb,
                visible);
            _records.Add(record);
            return record;
        }

        public MaskRecord Get(long id) => _records.Single(record => record.Id == id);

        public IReadOnlyList<MaskRecord> ReadMasks() => _records.ToArray();

        public MaskRecord CreateMask(string name, int? colorArgb, bool visible) =>
            Add(name, visible, colorArgb);

        public void RenameMask(long id, string name) => Replace(id, Get(id) with { Name = name });

        public void SetMaskVisible(long id, bool visible) => Replace(id, Get(id) with { Visible = visible });

        public void SetMaskColor(long id, int? colorArgb) => Replace(id, Get(id) with { ColorArgb = colorArgb });

        public void DeleteMask(long id)
        {
            _records.RemoveAll(record => record.Id == id);
            DeletedCount++;
        }

        public Big3DBitMap LoadMask(long id, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref LoadCount);
            var record = Get(id);
            LoadStarted.Set();
            LoadGate?.Wait(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (FailNextLoad)
            {
                FailNextLoad = false;
                throw new InvalidDataException("Simulated load failure.");
            }

            return new Big3DBitMap(record.DimX, record.DimY, record.DimZ);
        }

        public void SaveMaskBlocks(
            long id,
            IReadOnlyCollection<int> blockIndices,
            Big3DBitMap bitmap,
            CancellationToken cancellationToken = default)
        {
            SaveCount++;
        }

        private void Replace(long id, MaskRecord updated)
        {
            var index = _records.FindIndex(record => record.Id == id);
            if (index < 0)
                throw new KeyNotFoundException();
            _records[index] = updated;
        }
    }
}
