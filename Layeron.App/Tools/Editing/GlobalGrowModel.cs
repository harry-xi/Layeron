using Layeron.Localization;
using Layeron.App.Tools.Geometry;
using Layeron.Big3DArray;
using Layeron.Core.Masks;

namespace Layeron.App.Tools.Editing;

public sealed class GlobalGrowSeed
{
    internal GlobalGrowSeed(int id, SlicePlane plane, int index, double u, double v, int x, int y, int z, double value)
    {
        Id = id;
        Plane = plane;
        Index = index;
        U = u;
        V = v;
        X = x;
        Y = y;
        Z = z;
        Value = value;
    }

    public int Id { get; }
    public SlicePlane Plane { get; }
    public int Index { get; }
    public double U { get; }
    public double V { get; }
    public int X { get; }
    public int Y { get; }
    public int Z { get; }
    public double Value { get; }
    internal Big3DBitMap? Result { get; set; }
}

/// <summary>
/// Multiple-seed global grow session: freely placed seeds, per-seed cached results, union preview,
/// latest-wins cancellation and confirm-to-new-mask. Owned by the UI thread.
/// </summary>
public sealed class GlobalGrowModel : IDisposable
{
    private readonly SliceToolHost _host;
    private readonly MaskEditingController _controller;
    private readonly ReadonlyBig3DArray _volume;
    private readonly int _maskColor;
    private readonly List<GlobalGrowSeed> _seeds = [];
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _debounceCts;
    private int _generation;
    private int _nextSeedId;
    private Big3DBitMap? _preview;
    private bool _previewValid;
    private bool _busy;
    private bool _disposed;
    private string _status = "";
    private double _tolerancePercent = 5;
    private bool _connect26 = true;

    public GlobalGrowModel(SliceToolHost host, MaskEditingController controller, ReadonlyBig3DArray volume)
    {
        _host = host;
        _controller = controller;
        _volume = volume;
        _maskColor = controller.NextMaskColor;
        _host.GlobalSeedRequested += OnSeedRequested;
        _status = I18n.T("globalGrow.status.placeSeeds", "Click slices to place seeds.");
    }

    public event EventHandler? Changed;

    public IReadOnlyList<GlobalGrowSeed> Seeds => _seeds;

    public double TolerancePercent
    {
        get => _tolerancePercent;
        set
        {
            var clamped = Math.Clamp(value, 0, 100);
            if (Math.Abs(clamped - _tolerancePercent) < 1e-9)
                return;
            _tolerancePercent = clamped;
            InvalidateResultsAndRecompute();
        }
    }

    public bool Connect26
    {
        get => _connect26;
        set
        {
            if (_connect26 == value)
                return;
            _connect26 = value;
            InvalidateResultsAndRecompute();
        }
    }

    public bool IsBusy => _busy;

    public bool CanConfirm => !_busy && _previewValid && _preview is not null && _seeds.Count > 0;

    public Big3DBitMap? Preview => _preview;

    public string Status => _status;

    public void AddSeed(SlicePlane plane, int index, double u, double v)
    {
        if (_disposed)
            return;
        var iu = (int)Math.Floor(u);
        var iv = (int)Math.Floor(v);
        var (x, y, z) = SliceGeometry.WorldFromPlane(plane, index, iu, iv);
        if ((uint)x >= (uint)_volume.X || (uint)y >= (uint)_volume.Y || (uint)z >= (uint)_volume.Z)
            return;
        if (_seeds.Any(seed => seed.X == x && seed.Y == y && seed.Z == z))
        {
            SetStatus(I18n.T("globalGrow.status.duplicate", "This voxel already has a seed."));
            return;
        }

        var value = _volume switch
        {
            ReadonlyBig3DArray<byte> v8 => v8[x, y, z],
            ReadonlyBig3DArray<ushort> v16 => v16[x, y, z],
            _ => 0.0,
        };
        _seeds.Add(new GlobalGrowSeed(++_nextSeedId, plane, index, iu, iv, x, y, z, value));
        SyncMarkers();
        Recompute();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void RemoveSeed(GlobalGrowSeed seed)
    {
        if (_disposed || !_seeds.Remove(seed))
            return;
        SyncMarkers();
        Recompute();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void ClearSeeds()
    {
        if (_seeds.Count == 0)
            return;
        _seeds.Clear();
        SyncMarkers();
        Recompute();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task<bool> ConfirmAsync()
    {
        if (!CanConfirm || _preview is null)
            return false;
        var bitmap = BitmapCopy.Clone(_preview);
        var count = _seeds.Count;
        var name = $"全局区域生长 [{count} 种子]";
        try
        {
            SetBusy(true, I18n.T("globalGrow.status.creating", "Creating mask..."));
            await _controller.CreateMaskAsync(
                name,
                bitmap,
                _maskColor,
                I18n.T("globalGrow.history", "Global region grow ({0} seeds)", count)).ConfigureAwait(true);
            ResetSession();
            return true;
        }
        catch (Exception ex)
        {
            SetBusy(false, I18n.T("tools.status.failed", "操作失败: {0}", ex.Message));
            return false;
        }
    }

    public void ResetSession()
    {
        _generation++;
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        _debounceCts = null;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _seeds.Clear();
        _preview = null;
        _previewValid = false;
        _busy = false;
        _nextSeedId = 0;
        _host.SetSeedMarkers([]);
        _host.SetExternalPreview("globalgrow", null);
        SetStatus(I18n.T("globalGrow.status.placeSeeds", "Click slices to place seeds."));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnSeedRequested(SlicePlane plane, int index, double u, double v) =>
        AddSeed(plane, index, u, v);

    private void InvalidateResultsAndRecompute()
    {
        foreach (var seed in _seeds)
            seed.Result = null;
        // Continuous numeric edits are coalesced; the previous preview stays visible but cannot be
        // confirmed until the newest parameter value has finished computing.
        ScheduleRecompute(60);
    }

    private void SyncMarkers()
    {
        _host.SetSeedMarkers(_seeds
            .Select((seed, index) => new SeedMarker(seed.Plane, seed.Index, new SlicePoint(seed.U, seed.V), index + 1))
            .ToArray());
    }

    private void ScheduleRecompute(int delayMs)
    {
        _generation++;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _debounceCts = cts;
        var token = cts.Token;
        var generation = _generation;
        _busy = false;
        _previewValid = false;
        _status = I18n.T("globalGrow.status.growing", "Growing regions...");
        _host.SetBusyStatus(_status);
        Changed?.Invoke(this, EventArgs.Empty);

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                if (token.IsCancellationRequested)
                    return;
                _host.Post(() =>
                {
                    if (!_disposed && generation == _generation && !token.IsCancellationRequested)
                        StartRecompute();
                });
            }
            catch (OperationCanceledException)
            {
            }
        }, token);
    }

    private void Recompute()
    {
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        _debounceCts = null;
        StartRecompute();
    }

    private void StartRecompute()
    {
        _generation++;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _previewValid = false;

        if (_seeds.Count == 0)
        {
            _preview = null;
            _host.SetExternalPreview("globalgrow", null);
            SetBusy(false, I18n.T("globalGrow.status.placeSeeds", "Click slices to place seeds."));
            Changed?.Invoke(this, EventArgs.Empty);
            return;
        }

        var generation = _generation;
        var cts = new CancellationTokenSource();
        _cts = cts;
        var token = cts.Token;
        var tolerance = _tolerancePercent / 100.0 * (_volume.ElementType == PixelElementType.Byte ? 255.0 : 65535.0);
        var connect26 = _connect26;
        var pending = _seeds.Where(seed => seed.Result is null).ToArray();
        SetBusy(true, I18n.T("globalGrow.status.growing", "Growing regions..."));

        Task.Factory.StartNew(() =>
        {
            try
            {
                // Growing is CPU-heavy: run it on a low-priority worker so painting, window dragging
                // and toolbar interactions on the UI thread keep priority.
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            }
            catch
            {
            }

            var computed = new List<(GlobalGrowSeed Seed, Big3DBitMap Result)>(pending.Length);
            foreach (var seed in pending)
            {
                token.ThrowIfCancellationRequested();
                var result = GlobalGrowEngine.GrowSeed(
                    _volume, seed.X, seed.Y, seed.Z, tolerance, connect26, token);
                computed.Add((seed, result));
            }
            return computed;
        }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default).ContinueWith(task => _host.Post(() =>
        {
            if (_disposed || generation != _generation)
                return;
            if (task.IsCanceled)
                return;
            if (task.IsFaulted)
            {
                SetBusy(false, I18n.T("tools.status.failed", "操作失败: {0}", task.Exception?.GetBaseException().Message));
                Changed?.Invoke(this, EventArgs.Empty);
                return;
            }

            foreach (var (seed, result) in task.Result)
                seed.Result = result;

            var results = _seeds.Where(seed => seed.Result is not null).Select(seed => seed.Result!).ToArray();
            var combined = GlobalGrowEngine.Union(results, _volume.X, _volume.Y, _volume.Z, token);
            _preview = combined;
            _previewValid = true;
            _host.SetExternalPreview("globalgrow", combined, _maskColor);
            SetBusy(false, I18n.T("globalGrow.status.ready", "{0} seeds · union preview", _seeds.Count));
            Changed?.Invoke(this, EventArgs.Empty);
        }), TaskScheduler.Default);
    }

    private void SetBusy(bool busy, string status)
    {
        _busy = busy;
        _status = status;
        _host.SetBusyStatus(busy ? status : null);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void SetStatus(string status)
    {
        _status = status;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _generation++;
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        _debounceCts = null;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _host.GlobalSeedRequested -= OnSeedRequested;
        _host.SetSeedMarkers([]);
        _host.SetExternalPreview("globalgrow", null);
        _host.SetBusyStatus(null);
    }
}
