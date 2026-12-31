using Layeron.Big3DArray;
using Layeron.Contracts;

namespace Layeron.Core.Masks;

/// <summary>
/// Owns the in-memory mask objects of the active project. Opening reads all mask metadata and
/// loads only masks whose persisted display state is visible; hidden masks stay Unloaded until a
/// consumer calls <see cref="GetBitmapAsync"/> or <see cref="IMask.EnsureLoadedAsync"/>.
/// </summary>
public sealed class MaskService : IMaskService, IDisposable
{
    private readonly Lock _gate = new();
    private readonly List<Mask> _masks = [];
    private readonly Dictionary<long, HashSet<int>> _dirtyBlocks = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly SemaphoreSlim _openGate = new(1, 1);
    private Task _lastSave = Task.CompletedTask;
    private IMaskStore? _store;
    private bool _disposed;

    public IReadOnlyList<IMask> Masks
    {
        get
        {
            lock (_gate)
                return _masks.Cast<IMask>().ToArray();
        }
    }

    public bool HasProject
    {
        get
        {
            lock (_gate)
                return _store is not null;
        }
    }

    public event EventHandler? Changed;
    public event EventHandler<MaskContentChangedEventArgs>? ContentChanged;

    public async Task OpenAsync(IMaskStore store, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Serialize the whole open sequence (including Close and visible-mask loading) so a
        // concurrent Open cannot dispose or clear masks installed by another Open.
        await _openGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Close();

            var records = await Task.Run(store.ReadMasks, cancellationToken).ConfigureAwait(false);
            var masks = records
                .Select(record => new Mask(record, token => store.LoadMask(record.Id, token)))
                .ToList();

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _store = store;
                _masks.Clear();
                _masks.AddRange(masks);
            }

            foreach (var mask in masks)
            {
                mask.Changed += OnMaskChanged;
                mask.ContentChanged += OnMaskContentChanged;
            }
            RaiseChanged();

            try
            {
                foreach (var mask in masks.Where(mask => mask.IsVisible))
                    await mask.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                Close();
                throw;
            }
        }
        finally
        {
            _openGate.Release();
        }
    }

    public async Task<IMask> CreateAsync(
        string name,
        int? colorArgb = null,
        bool visible = true,
        CancellationToken cancellationToken = default)
    {
        var normalizedName = NormalizeName(name);
        var store = RequireStore();
        var record = await Task.Run(
            () => store.CreateMask(normalizedName, colorArgb, visible),
            cancellationToken).ConfigureAwait(false);

        // A brand-new visible mask is an empty bitmap, which is cheap to create directly and is
        // already the complete content of the mask. Hidden new masks remain Unloaded.
        var initial = visible ? new Big3DBitMap(record.DimX, record.DimY, record.DimZ) : null;
        var mask = new Mask(record, token => store.LoadMask(record.Id, token), initial);
        lock (_gate)
        {
            if (!ReferenceEquals(_store, store))
                throw new ObjectDisposedException(nameof(MaskService), "The project was closed while creating a mask.");
            _masks.Add(mask);
        }

        mask.Changed += OnMaskChanged;
        mask.ContentChanged += OnMaskContentChanged;
        RaiseChanged();
        return mask;
    }

    /// <summary>
    /// Creates a new mask whose complete content is <paramref name="bitmap"/> and persists it in one
    /// step. Used by threshold, region-grow and other whole-volume producers.
    /// </summary>
    public async Task<Mask> CreateFromBitmapAsync(
        string name,
        Big3DBitMap bitmap,
        int? colorArgb = null,
        bool visible = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        var normalizedName = NormalizeName(name);
        var store = RequireStore();
        var record = await Task.Run(
            () => store.CreateMask(normalizedName, colorArgb, visible),
            cancellationToken).ConfigureAwait(false);
        if (!bitmap.MatchesDimensions(record.DimX, record.DimY, record.DimZ))
        {
            try
            {
                store.DeleteMask(record.Id);
            }
            catch
            {
                // Preserve the dimension mismatch as the primary failure.
            }
            throw new ArgumentException("Bitmap dimensions do not match the project volume.", nameof(bitmap));
        }

        var mask = new Mask(record, token => store.LoadMask(record.Id, token), bitmap);
        lock (_gate)
        {
            if (!ReferenceEquals(_store, store))
                throw new ObjectDisposedException(nameof(MaskService), "The project was closed while creating a mask.");
            _masks.Add(mask);
            _dirtyBlocks[record.Id] = Enumerable.Range(0, bitmap.BlocksX * bitmap.BlocksY * bitmap.BlocksZ).ToHashSet();
        }

        mask.Changed += OnMaskChanged;
        mask.ContentChanged += OnMaskContentChanged;
        RaiseChanged();
        return mask;
    }

    public bool HasMask(long id)
    {
        lock (_gate)
            return _masks.Any(mask => mask.Id == id);
    }

    public bool TryGetLoadedBitmap(long id, out Big3DBitMap bitmap)
    {
        lock (_gate)
        {
            var mask = _masks.FirstOrDefault(candidate => candidate.Id == id);
            if (mask?.LoadedBitmap is { } loaded)
            {
                bitmap = loaded;
                return true;
            }
        }

        bitmap = null!;
        return false;
    }

    /// <summary>Raises the content-changed notification without touching persistence.</summary>
    public void NotifyContentChanged(long id) => NotifyContentChangedCore(id, null);

    public void NotifyContentChanged(long id, MaskContentBounds bounds) =>
        NotifyContentChangedCore(id, bounds);

    private void NotifyContentChangedCore(long id, MaskContentBounds? bounds)
    {
        Mask mask;
        lock (_gate)
            mask = _masks.FirstOrDefault(candidate => candidate.Id == id)
                ?? throw new KeyNotFoundException($"Mask {id} was not found.");
        mask.NotifyContentChanged(bounds);
    }

    public bool HasDirtyBlocks
    {
        get
        {
            lock (_gate)
                return _dirtyBlocks.Values.Any(blocks => blocks.Count > 0);
        }
    }

    /// <summary>
    /// Marks edited blocks dirty. SQLite is deliberately not touched here: edits stay in memory until
    /// an explicit save, autosave or project close flushes the dirty set.
    /// </summary>
    public Task SaveBlocksAsync(long id, IReadOnlyCollection<int> blockIndices, CancellationToken cancellationToken = default)
    {
        if (blockIndices.Count == 0)
            return Task.CompletedTask;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_masks.Any(candidate => candidate.Id == id))
                throw new KeyNotFoundException($"Mask {id} was not found.");
            if (!_dirtyBlocks.TryGetValue(id, out var dirty))
                _dirtyBlocks[id] = dirty = [];
            foreach (var block in blockIndices)
                dirty.Add(block);
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Writes the current dirty blocks to SQLite. Block words are snapshotted on the calling thread
    /// (the UI thread) before the background write so later edits cannot race the snapshot. New
    /// edits made after the snapshot simply mark those blocks dirty again for the next save.
    /// </summary>
    public Task SaveDirtyAsync(CancellationToken cancellationToken = default)
    {
        IMaskStore? store;
        var snapshots = new List<(long Id, int[] Blocks, Big3DBitMap Snapshot)>();
        Task previous;
        Task saveTask;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            store = _store;
            if (store is null)
                return GetIdleSaveTaskUnsafe();

            var words = new ulong[Big3DBitMap.BlockWordCount];
            foreach (var (id, dirty) in _dirtyBlocks)
            {
                if (dirty.Count == 0)
                    continue;
                var mask = _masks.FirstOrDefault(candidate => candidate.Id == id);
                var live = mask?.LoadedBitmap;
                if (live is null)
                    continue;

                var blocks = dirty.ToArray();
                dirty.Clear();
                var snapshot = new Big3DBitMap(live.SizeX, live.SizeY, live.SizeZ);
                foreach (var blockIndex in blocks)
                {
                    MaskBlockIndexing.Decode(live, blockIndex, out var bx, out var by, out var bz);
                    live.CopyBlockPacked(bx, by, bz, words);
                    snapshot.SetBlockPacked(bx, by, bz, words);
                }
                snapshots.Add((id, blocks, snapshot));
            }

            if (snapshots.Count == 0)
                return GetIdleSaveTaskUnsafe();

            previous = _lastSave;
            saveTask = Task.Run(async () =>
            {
                await _saveGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    try
                    {
                        await previous.ConfigureAwait(false);
                    }
                    catch
                    {
                        // A failed earlier save must not prevent the current dirty snapshot from writing.
                    }

                    foreach (var snapshot in snapshots)
                        store.SaveMaskBlocks(snapshot.Id, snapshot.Blocks, snapshot.Snapshot, cancellationToken);
                }
                catch
                {
                    // Put unsaved blocks back so the next explicit save/autosave can retry them.
                    lock (_gate)
                    {
                        if (!_disposed)
                        {
                            foreach (var snapshot in snapshots)
                            {
                                if (!_masks.Any(candidate => candidate.Id == snapshot.Id))
                                    continue;
                                if (!_dirtyBlocks.TryGetValue(snapshot.Id, out var dirty))
                                    _dirtyBlocks[snapshot.Id] = dirty = [];
                                foreach (var block in snapshot.Blocks)
                                    dirty.Add(block);
                            }
                        }
                    }
                    throw;
                }
                finally
                {
                    _saveGate.Release();
                }
            }, CancellationToken.None);
            _lastSave = saveTask;

            // Observe background-save failures so a faulted task never surfaces as an
            // UnobservedTaskException, while awaiters of saveTask still receive the exception.
            _ = saveTask.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        return saveTask;
    }

    /// <summary>
    /// Returns the last save task only when awaiting it is meaningful: a successful task or one
    /// still in flight. A stale faulted/canceled task is not rethrown to a later idle save call.
    /// Must be called while holding <see cref="_gate"/>.
    /// </summary>
    private Task GetIdleSaveTaskUnsafe() =>
        _lastSave.IsCompletedSuccessfully || !_lastSave.IsCompleted ? _lastSave : Task.CompletedTask;

    /// <summary>Flushes every dirty mask block and waits for the queued SQLite writes to finish.</summary>
    public async Task FlushSavesAsync(CancellationToken cancellationToken = default)
    {
        var save = SaveDirtyAsync(cancellationToken);
        await save.ConfigureAwait(false);
    }

    /// <summary>Applies the before or after side of a block edit and marks the touched blocks dirty.</summary>
    public async Task ApplyBlockEditAsync(MaskBlockEdit edit, bool useAfter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(edit);
        Big3DBitMap bitmap;
        lock (_gate)
        {
            var mask = _masks.FirstOrDefault(candidate => candidate.Id == edit.MaskId)
                ?? throw new KeyNotFoundException($"Mask {edit.MaskId} was not found.");
            bitmap = mask.LoadedBitmap
                ?? throw new InvalidOperationException($"Mask {edit.MaskId} is not loaded.");
        }

        var words = new ulong[Big3DBitMap.BlockWordCount];
        foreach (var delta in edit.Blocks)
        {
            var source = useAfter ? delta.After : delta.Before;
            if (source.Length != words.Length)
                throw new InvalidDataException("Mask block delta has an unexpected word count.");
            MaskBlockIndexing.Decode(bitmap, delta.BlockIndex, out var bx, out var by, out var bz);
            source.CopyTo(words, 0);
            bitmap.SetBlockPacked(bx, by, bz, words);
        }

        NotifyContentChanged(edit.MaskId);
        await SaveBlocksAsync(edit.MaskId, edit.Blocks.Select(delta => delta.BlockIndex).ToArray(), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task RenameAsync(long id, string name, CancellationToken cancellationToken = default)
    {
        var normalizedName = NormalizeName(name);
        var store = RequireStore();
        var mask = FindMask(id);
        await Task.Run(() => store.RenameMask(id, normalizedName), cancellationToken).ConfigureAwait(false);
        mask.UpdateName(normalizedName);
    }

    public async Task SetVisibleAsync(long id, bool visible, CancellationToken cancellationToken = default)
    {
        var store = RequireStore();
        var mask = FindMask(id);
        await Task.Run(() => store.SetMaskVisible(id, visible), cancellationToken).ConfigureAwait(false);
        mask.UpdateVisible(visible);

        if (!visible)
            return;

        try
        {
            await mask.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Keep the displayed state and database consistent when loading a newly shown mask fails.
            try
            {
                await Task.Run(() => store.SetMaskVisible(id, false), CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Preserve the original load failure.
            }

            mask.UpdateVisible(false);
            throw;
        }
    }

    public async Task SetColorAsync(long id, int colorArgb, CancellationToken cancellationToken = default)
    {
        var store = RequireStore();
        var mask = FindMask(id);
        await Task.Run(() => store.SetMaskColor(id, colorArgb), cancellationToken).ConfigureAwait(false);
        mask.UpdateColor(colorArgb);
    }

    public async Task DeleteAsync(long id, CancellationToken cancellationToken = default)
    {
        var store = RequireStore();
        var mask = FindMask(id);
        await Task.Run(() => store.DeleteMask(id), cancellationToken).ConfigureAwait(false);

        lock (_gate)
        {
            _masks.Remove(mask);
            _dirtyBlocks.Remove(id);
        }

        mask.Changed -= OnMaskChanged;
        mask.ContentChanged -= OnMaskContentChanged;
        mask.Dispose();
        RaiseChanged();
    }

    public async Task<Big3DBitMap> GetBitmapAsync(long id, CancellationToken cancellationToken = default) =>
        await FindMask(id).EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>Unbinds the active project and releases every mask object and in-flight load.</summary>
    public void Close()
    {
        List<Mask> masks;
        lock (_gate)
        {
            masks = [.. _masks];
            _masks.Clear();
            _dirtyBlocks.Clear();
            _store = null;
        }

        foreach (var mask in masks)
        {
            mask.Changed -= OnMaskChanged;
            mask.ContentChanged -= OnMaskContentChanged;
            mask.Dispose();
        }

        if (masks.Count > 0)
            RaiseChanged();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        Close();
    }

    private IMaskStore RequireStore()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _store ?? throw new InvalidOperationException("No project is open.");
        }
    }

    private Mask FindMask(long id)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _masks.FirstOrDefault(mask => mask.Id == id)
                ?? throw new KeyNotFoundException($"Mask {id} was not found.");
        }
    }

    private static string NormalizeName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var trimmed = name.Trim();
        if (trimmed.Length == 0)
            throw new ArgumentException("Mask name cannot be empty.", nameof(name));
        return trimmed;
    }

    private void OnMaskChanged(object? sender, EventArgs e) => RaiseChanged();

    private void OnMaskContentChanged(object? sender, MaskContentChangedEventArgs e) =>
        ContentChanged?.Invoke(this, e);

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
