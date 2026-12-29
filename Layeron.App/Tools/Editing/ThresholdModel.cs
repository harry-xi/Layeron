using Layeron.Big3DArray;
using Layeron.Core.Masks;
using Layeron.Localization;

namespace Layeron.App.Tools.Editing;

/// <summary>
/// Threshold window state: integer raw gray bounds, full-volume histogram for display, always-on
/// current-slice previews and confirm-to-new-mask. Preview only scans the three displayed slices;
/// the whole-volume mask is built asynchronously only when the user confirms.
/// </summary>
public sealed class ThresholdModel : IDisposable
{
    private readonly SliceToolHost _host;
    private readonly MaskEditingController _controller;
    private readonly int _maskColor;
    private readonly ReadonlyBig3DArray _volume;
    private CancellationTokenSource? _previewCts;
    private CancellationTokenSource? _debounceCts;
    private CancellationTokenSource? _histogramCts;
    private CancellationTokenSource? _confirmCts;
    private int _generation;
    private int _low;
    private int _high;
    private long[]? _histogram;
    private IReadOnlyList<SlicePreview>? _slicePreviews;
    private (int Z, int Y, int X) _previewSlices = (-1, -1, -1);
    private bool _busy;
    private bool _previewPending;
    private bool _previewDirty;
    private bool _disposed;
    private string _status = "";

    public ThresholdModel(SliceToolHost host, MaskEditingController controller, ReadonlyBig3DArray volume)
    {
        _host = host;
        _controller = controller;
        _volume = volume;
        _maskColor = controller.NextMaskColor;
        MaxValue = volume.ElementType == PixelElementType.Byte ? 255 : 65535;
        _high = MaxValue;
        _status = I18n.T("threshold.status.ready", "Ready");
        _host.State.Changed += OnStateChanged;
        LoadHistogram();
        StartPreview();
    }

    public event EventHandler? Changed;

    public int MaxValue { get; }

    public int Low => _low;

    public int High => _high;

    public long[]? Histogram => _histogram;

    public bool IsBusy => _busy;

    public bool CanConfirm => !_busy && _slicePreviews is not null;

    public IReadOnlyList<SlicePreview>? SlicePreviews => _slicePreviews;

    public string Status => _status;

    public void SetRange(int low, int high)
    {
        var nextLow = Math.Clamp(low, 0, MaxValue);
        var nextHigh = Math.Clamp(high, 0, MaxValue);
        if (nextLow > nextHigh)
            (nextLow, nextHigh) = (nextHigh, nextLow);
        if (_low == nextLow && _high == nextHigh)
            return;
        _low = nextLow;
        _high = nextHigh;
        SchedulePreview();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetLow(int value)
    {
        var next = Math.Clamp(value, 0, MaxValue);
        if (next > _high)
            _high = next;
        if (_low == next)
            return;
        _low = next;
        SchedulePreview();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetHigh(int value)
    {
        var next = Math.Clamp(value, 0, MaxValue);
        if (next < _low)
            _low = next;
        if (_high == next)
            return;
        _high = next;
        SchedulePreview();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task<bool> ConfirmAsync()
    {
        if (!CanConfirm)
            return false;

        var low = _low;
        var high = _high;
        _confirmCts?.Cancel();
        _confirmCts?.Dispose();
        _confirmCts = new CancellationTokenSource();
        var token = _confirmCts.Token;
        try
        {
            _busy = true;
            _status = I18n.T("threshold.status.creating", "Creating mask...");
            Changed?.Invoke(this, EventArgs.Empty);

            // The full-volume mask is built on a worker; the UI only receives the finished bitmap.
            var bitmap = await Task.Run(() => ThresholdEngine.CreateMask(_volume, low, high, token), token)
                .ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            await _controller.CreateMaskAsync(
                $"阈值 [{low}, {high}]",
                bitmap,
                _maskColor,
                I18n.T("threshold.history", "Threshold [{0}, {1}]", low, high)).ConfigureAwait(true);
            ResetSession();
            return true;
        }
        catch (OperationCanceledException)
        {
            _busy = false;
            Changed?.Invoke(this, EventArgs.Empty);
            return false;
        }
        catch (Exception ex)
        {
            _busy = false;
            _status = I18n.T("tools.status.failed", "操作失败: {0}", ex.Message);
            Changed?.Invoke(this, EventArgs.Empty);
            return false;
        }
    }

    public void ResetSession()
    {
        _generation++;
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        _debounceCts = null;
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;
        _confirmCts?.Cancel();
        _confirmCts?.Dispose();
        _confirmCts = null;
        _slicePreviews = null;
        _busy = false;
        _previewPending = false;
        _previewDirty = false;
        _host.SetSlicePreview("threshold", null);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        var state = _host.State;
        if (!state.HasVolume)
            return;
        var current = (state.Z, state.Y, state.X);
        if (current == _previewSlices && !_previewDirty)
            return;
        StartPreview();
    }

    private void LoadHistogram()
    {
        _histogramCts = new CancellationTokenSource();
        var token = _histogramCts.Token;
        Task.Run(() => VolumeHistogram.Compute(_volume, token), token)
            .ContinueWith(task => _host.Post(() =>
            {
                if (_disposed || task.IsCanceled || task.IsFaulted)
                    return;
                _histogram = task.Result;
                Changed?.Invoke(this, EventArgs.Empty);
            }), TaskScheduler.Default);
    }

    /// <summary>
    /// Coalesces continuous handle/numeric changes so the UI thread is not flooded with one
    /// background job and one preview swap per mouse move. The previous preview stays visible until
    /// the newest request finishes.
    /// </summary>
    private void SchedulePreview(int delayMs = 30)
    {
        _previewDirty = true;
        _status = I18n.T("threshold.status.computing", "Computing preview...");
        Changed?.Invoke(this, EventArgs.Empty);
        if (_previewPending || _busy)
            return;

        _previewPending = true;
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _debounceCts = cts;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                if (delayMs > 0)
                    await Task.Delay(delayMs, token).ConfigureAwait(false);
                if (token.IsCancellationRequested)
                    return;
                _host.Post(() =>
                {
                    if (_disposed || token.IsCancellationRequested)
                        return;
                    _previewPending = false;
                    StartPreview();
                });
            }
            catch (OperationCanceledException)
            {
            }
        }, token);
    }

    private void StartPreview()
    {
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        _debounceCts = null;
        _previewPending = false;
        _previewDirty = false;

        var generation = ++_generation;
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        var cts = new CancellationTokenSource();
        _previewCts = cts;
        var token = cts.Token;
        var low = _low;
        var high = _high;
        var state = _host.State;
        var z = state.Z;
        var y = state.Y;
        var x = state.X;
        _previewSlices = (z, y, x);
        _busy = true;
        _status = I18n.T("threshold.status.computing", "Computing preview...");
        Changed?.Invoke(this, EventArgs.Empty);

        Task.Run(() =>
        {
            var previews = new List<SlicePreview>(3);
            if (_volume.Z > 0)
                previews.Add(new SlicePreview(SlicePlane.XY, z, ThresholdSlicePreview.Create(_volume, SlicePlane.XY, z, low, high, token), _maskColor));
            if (_volume.Y > 0)
                previews.Add(new SlicePreview(SlicePlane.XZ, y, ThresholdSlicePreview.Create(_volume, SlicePlane.XZ, y, low, high, token), _maskColor));
            if (_volume.X > 0)
                previews.Add(new SlicePreview(SlicePlane.YZ, x, ThresholdSlicePreview.Create(_volume, SlicePlane.YZ, x, low, high, token), _maskColor));
            return (IReadOnlyList<SlicePreview>)previews;
        }, token).ContinueWith(task => _host.Post(() =>
        {
            if (_disposed || generation != _generation)
                return;
            _busy = false;
            if (task.IsCanceled)
                return;
            if (task.IsFaulted)
            {
                _status = I18n.T("tools.status.failed", "操作失败: {0}", task.Exception?.GetBaseException().Message);
            }
            else
            {
                _slicePreviews = task.Result;
                _host.SetSlicePreview("threshold", _slicePreviews);
                _status = I18n.T("threshold.status.ready", "Ready");
            }
            Changed?.Invoke(this, EventArgs.Empty);

            // Trailing update: edits made while this job was running are picked up next without
            // canceling this job or spawning one per mouse move.
            var latest = _host.State;
            if (!_disposed && (_previewDirty || low != _low || high != _high || _previewSlices != (latest.Z, latest.Y, latest.X)))
                SchedulePreview(15);
        }), TaskScheduler.Default);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _generation++;
        _previewPending = false;
        _previewDirty = false;
        _host.State.Changed -= OnStateChanged;
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _histogramCts?.Cancel();
        _histogramCts?.Dispose();
        _confirmCts?.Cancel();
        _confirmCts?.Dispose();
        _host.SetSlicePreview("threshold", null);
    }
}
