using System.Collections.Concurrent;
using Layeron.Big3DArray;
using Layeron.Core.Masks;

namespace Layeron.App.Tools.Editing;

/// <summary>
/// Background writer for one brush/eraser stroke. The UI snapshots the affected mask blocks once
/// at press, then only appends disc samples and draws previews. A dedicated low-priority thread
/// applies the samples to a private working copy; the UI receives one block-diff edit at release
/// and applies it to the live mask in a single short step.
/// </summary>
internal sealed class BrushStrokeWriter : IDisposable
{
    private readonly long _maskId;
    private readonly string _description;
    private readonly Big3DBitMap _work;
    private readonly Dictionary<int, ulong[]> _before = new();
    private readonly List<int> _blockOrder = [];
    private readonly ConcurrentQueue<(double U, double V)> _pending = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<MaskBlockEdit?> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _thread;
    private readonly SlicePlane _plane;
    private readonly int _sliceIndex;
    private readonly double _radius;
    private readonly int _depth;
    private readonly MaskWriteMode _mode;
    private int _finishRequested;
    private int _cancelled;

    public BrushStrokeWriter(
        long maskId,
        Big3DBitMap live,
        SlicePlane plane,
        int sliceIndex,
        double radius,
        int depth,
        MaskWriteMode mode,
        string description)
    {
        _maskId = maskId;
        _description = description;
        _plane = plane;
        _sliceIndex = sliceIndex;
        _radius = radius;
        _depth = Math.Max(0, depth);
        _mode = mode;
        _work = new Big3DBitMap(live.SizeX, live.SizeY, live.SizeZ);

        var count = plane switch
        {
            SlicePlane.XY => live.SizeZ,
            SlicePlane.XZ => live.SizeY,
            _ => live.SizeX,
        };
        var first = Math.Max(0, sliceIndex - _depth);
        var last = Math.Min(count - 1, sliceIndex + _depth);
        var words = new ulong[Big3DBitMap.BlockWordCount];
        for (var slice = first; slice <= last; slice++)
            CaptureSliceBlocks(live, plane, slice, words);

        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "Layeron mask stroke writer",
            Priority = ThreadPriority.BelowNormal,
        };
        _thread.Start();
    }

    public void Enqueue(IReadOnlyList<(double U, double V)> centers)
    {
        if (centers.Count == 0 || Volatile.Read(ref _cancelled) != 0 || Volatile.Read(ref _finishRequested) != 0)
            return;
        foreach (var center in centers)
            _pending.Enqueue(center);
        try
        {
            _signal.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public Task<MaskBlockEdit?> FinishAsync()
    {
        Interlocked.Exchange(ref _finishRequested, 1);
        try
        {
            _signal.Release();
        }
        catch (ObjectDisposedException)
        {
        }
        return _completion.Task;
    }

    public void Cancel()
    {
        if (Interlocked.Exchange(ref _cancelled, 1) != 0)
            return;
        _cts.Cancel();
        try
        {
            _signal.Release();
        }
        catch (ObjectDisposedException)
        {
        }
        _completion.TrySetCanceled();
    }

    private void CaptureSliceBlocks(Big3DBitMap live, SlicePlane plane, int slice, ulong[] words)
    {
        const int edge = Big3DBitMap.BlockEdge;
        void Capture(int bx, int by, int bz)
        {
            var blockIndex = bx + live.BlocksX * (by + live.BlocksY * bz);
            if (_before.ContainsKey(blockIndex))
                return;
            live.CopyBlockPacked(bx, by, bz, words);
            _before[blockIndex] = (ulong[])words.Clone();
            _work.SetBlockPacked(bx, by, bz, words);
            _blockOrder.Add(blockIndex);
        }

        switch (plane)
        {
            case SlicePlane.XY:
            {
                var bz = slice / edge;
                for (var bx = 0; bx < live.BlocksX; bx++)
                for (var by = 0; by < live.BlocksY; by++)
                    Capture(bx, by, bz);
                break;
            }
            case SlicePlane.XZ:
            {
                var by = slice / edge;
                for (var bx = 0; bx < live.BlocksX; bx++)
                for (var bz = 0; bz < live.BlocksZ; bz++)
                    Capture(bx, by, bz);
                break;
            }
            default:
            {
                var bx = slice / edge;
                for (var by = 0; by < live.BlocksY; by++)
                for (var bz = 0; bz < live.BlocksZ; bz++)
                    Capture(bx, by, bz);
                break;
            }
        }
    }

    private void Run()
    {
        try
        {
            while (true)
            {
                _signal.Wait(_cts.Token);
                DrainAndApply();
                if (Volatile.Read(ref _finishRequested) != 0)
                {
                    DrainAndApply();
                    break;
                }
            }

            var words = new ulong[Big3DBitMap.BlockWordCount];
            var deltas = new List<MaskBlockDelta>();
            foreach (var blockIndex in _blockOrder)
            {
                DecodeBlock(blockIndex, out var bx, out var by, out var bz);
                _work.CopyBlockPacked(bx, by, bz, words);
                var before = _before[blockIndex];
                if (before.AsSpan().SequenceEqual(words))
                    continue;
                deltas.Add(new MaskBlockDelta(blockIndex, before, (ulong[])words.Clone()));
            }

            _completion.TrySetResult(deltas.Count == 0 ? null : new MaskBlockEdit(_maskId, _description, deltas));
        }
        catch (OperationCanceledException)
        {
            _completion.TrySetCanceled();
        }
        catch (Exception ex)
        {
            _completion.TrySetException(ex);
        }
    }

    private void DrainAndApply()
    {
        var batch = new List<(double U, double V)>();
        while (_pending.TryDequeue(out var center))
            batch.Add(center);
        if (batch.Count > 0)
            ApplyBatch(batch);
    }

    private void ApplyBatch(IReadOnlyList<(double U, double V)> centers)
    {
        var count = _plane switch
        {
            SlicePlane.XY => _work.SizeZ,
            SlicePlane.XZ => _work.SizeY,
            _ => _work.SizeX,
        };
        var first = Math.Max(0, _sliceIndex - _depth);
        var last = Math.Min(count - 1, _sliceIndex + _depth);
        var set = _mode == MaskWriteMode.Set;
        var r2 = _radius * _radius;
        const double epsilon = 1e-9;

        for (var sliceIndex = first; sliceIndex <= last; sliceIndex++)
        {
            var slice = _plane switch
            {
                SlicePlane.XY => _work.GetXYSlice(sliceIndex),
                SlicePlane.XZ => _work.GetXZSlice(sliceIndex),
                _ => _work.GetYZSlice(sliceIndex),
            };
            var height = slice.GetLength(0);
            var width = slice.GetLength(1);

            foreach (var (u, v) in centers)
            {
                if (!double.IsFinite(u) || !double.IsFinite(v) || !double.IsFinite(_radius))
                    continue;
                if (_radius <= 0)
                {
                    var px = (int)Math.Floor(u);
                    var py = (int)Math.Floor(v);
                    if ((uint)px < (uint)width && (uint)py < (uint)height)
                        slice[py, px] = set;
                    continue;
                }

                var x0 = Math.Max(0, (int)Math.Ceiling(u - _radius - epsilon));
                var x1 = Math.Min(width - 1, (int)Math.Floor(u + _radius + epsilon));
                var y0 = Math.Max(0, (int)Math.Ceiling(v - _radius - epsilon));
                var y1 = Math.Min(height - 1, (int)Math.Floor(v + _radius + epsilon));
                if (x0 > x1 || y0 > y1)
                    continue;
                for (var y = y0; y <= y1; y++)
                {
                    var dy = y - v;
                    var dy2 = dy * dy;
                    for (var x = x0; x <= x1; x++)
                    {
                        var dx = x - u;
                        if (dx * dx + dy2 <= r2 + epsilon)
                            slice[y, x] = set;
                    }
                }
            }

            switch (_plane)
            {
                case SlicePlane.XY:
                    _work.SetXYSlice(sliceIndex, slice);
                    break;
                case SlicePlane.XZ:
                    _work.SetXZSlice(sliceIndex, slice);
                    break;
                default:
                    _work.SetYZSlice(sliceIndex, slice);
                    break;
            }
        }
    }

    private void DecodeBlock(int blockIndex, out int bx, out int by, out int bz)
    {
        bz = blockIndex / (_work.BlocksX * _work.BlocksY);
        var rest = blockIndex - bz * _work.BlocksX * _work.BlocksY;
        by = rest / _work.BlocksX;
        bx = rest - by * _work.BlocksX;
    }

    public void Dispose()
    {
        Cancel();
        _cts.Dispose();
        _signal.Dispose();
    }
}
