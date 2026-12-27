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

    public async Task OpenAsync(IMaskStore store, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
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
            mask.Changed += OnMaskChanged;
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
        RaiseChanged();
        return mask;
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
            _masks.Remove(mask);

        mask.Changed -= OnMaskChanged;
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
            _store = null;
        }

        foreach (var mask in masks)
        {
            mask.Changed -= OnMaskChanged;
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

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
