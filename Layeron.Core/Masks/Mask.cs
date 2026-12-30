using Layeron.Big3DArray;
using Layeron.Contracts;

namespace Layeron.Core.Masks;

/// <summary>
/// A mask's in-memory object. Metadata is always present; the complete bitmap exists only in the
/// Loaded state. A load in flight is an internal implementation detail and never exposes partial
/// bitmap data.
/// </summary>
public sealed class Mask : IMask, IDisposable
{
    private readonly Func<CancellationToken, Big3DBitMap> _loader;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _lifetimeToken;

    private string _name;
    private int? _colorArgb;
    private bool _visible;
    private Big3DBitMap? _bitmap;
    private Task<Big3DBitMap>? _pendingLoad;
    private bool _disposed;

    public Mask(
        MaskRecord record,
        Func<CancellationToken, Big3DBitMap> loader,
        Big3DBitMap? initialBitmap = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        _loader = loader ?? throw new ArgumentNullException(nameof(loader));
        _lifetimeToken = _lifetime.Token;
        Id = record.Id;
        _name = record.Name;
        _colorArgb = record.ColorArgb;
        _visible = record.Visible;
        DimX = record.DimX;
        DimY = record.DimY;
        DimZ = record.DimZ;
        BlocksX = record.BlocksX;
        BlocksY = record.BlocksY;
        BlocksZ = record.BlocksZ;
        BlockEdge = record.BlockEdge;

        if (initialBitmap is not null)
        {
            if (!initialBitmap.MatchesDimensions(DimX, DimY, DimZ))
                throw new ArgumentException("Initial bitmap dimensions do not match the mask.", nameof(initialBitmap));
            _bitmap = initialBitmap;
        }
    }

    public long Id { get; }

    public int DimX { get; }
    public int DimY { get; }
    public int DimZ { get; }

    public int BlocksX { get; }
    public int BlocksY { get; }
    public int BlocksZ { get; }
    public int BlockEdge { get; }

    public string Name
    {
        get
        {
            lock (_gate)
                return _name;
        }
    }

    public int? ColorArgb
    {
        get
        {
            lock (_gate)
                return _colorArgb;
        }
    }

    public bool IsVisible
    {
        get
        {
            lock (_gate)
                return _visible;
        }
    }

    public MaskLoadState State
    {
        get
        {
            lock (_gate)
                return _bitmap is not null ? MaskLoadState.Loaded : MaskLoadState.Unloaded;
        }
    }

    public bool IsLoaded => State == MaskLoadState.Loaded;

    internal Big3DBitMap? LoadedBitmap
    {
        get
        {
            lock (_gate)
                return _bitmap;
        }
    }

    public bool IsLoading
    {
        get
        {
            lock (_gate)
                return _pendingLoad is not null;
        }
    }

    public event EventHandler? Changed;
    internal event EventHandler<MaskContentChangedEventArgs>? ContentChanged;

    public Task<Big3DBitMap> EnsureLoadedAsync(CancellationToken cancellationToken = default)
    {
        Task<Big3DBitMap> task;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_bitmap is not null)
                return Task.FromResult(_bitmap);

            _pendingLoad ??= Task.Run(LoadOnWorker);
            task = _pendingLoad;
        }

        return cancellationToken.CanBeCanceled ? task.WaitAsync(cancellationToken) : task;
    }

    internal void NotifyContentChanged(MaskContentBounds? bounds = null)
    {
        lock (_gate)
            ObjectDisposedException.ThrowIf(_disposed, this);
        ContentChanged?.Invoke(this, new MaskContentChangedEventArgs(Id, bounds));
    }

    internal void UpdateName(string name)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (string.Equals(_name, name, StringComparison.Ordinal))
                return;
            _name = name;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal void UpdateVisible(bool visible)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_visible == visible)
                return;
            _visible = visible;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal void UpdateColor(int? colorArgb)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_colorArgb == colorArgb)
                return;
            _colorArgb = colorArgb;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _bitmap = null;
            _pendingLoad = null;
        }

        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private Big3DBitMap LoadOnWorker()
    {
        try
        {
            var bitmap = _loader(_lifetimeToken);
            if (!bitmap.MatchesDimensions(DimX, DimY, DimZ))
                throw new InvalidDataException(
                    $"Loaded mask {Id} dimensions {bitmap.SizeX}x{bitmap.SizeY}x{bitmap.SizeZ} " +
                    $"do not match metadata {DimX}x{DimY}x{DimZ}.");

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _bitmap = bitmap;
                _pendingLoad = null;
            }

            Changed?.Invoke(this, EventArgs.Empty);
            return bitmap;
        }
        catch
        {
            lock (_gate)
            {
                _pendingLoad = null;
            }

            throw;
        }
    }
}



