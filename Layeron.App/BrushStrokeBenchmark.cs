using System.Diagnostics;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Layeron.App.Controls;
using Layeron.App.Tools.Editing;
using Layeron.App.ViewModels;
using Layeron.Core.Masks;

namespace Layeron.App;

/// <summary>
/// UI-thread brush stroke benchmark. Drives one horizontal stroke through the real tool host on
/// the axial view, timing both the synchronous pointer handling (preview rasterization + slice
/// bitmap rebuilds) and the time until the resulting frame is presented.
/// </summary>
public sealed class BrushStrokeBenchmark
{
    private const int WarmupMoves = 3;

    private readonly MainWindow _app;
    private readonly MaskService _maskService;
    private readonly int _moves;
    private readonly Stopwatch _handleWatch = new();
    private readonly Stopwatch _totalWatch = new();
    private readonly List<double> _handleTimes = [];
    private readonly List<double> _totalTimes = [];
    private readonly double _step = double.TryParse(Environment.GetEnvironmentVariable("LAYERON_BENCH_STEP"), out var step) ? step : 4;
    private readonly double _radius = double.TryParse(Environment.GetEnvironmentVariable("LAYERON_BENCH_RADIUS"), out var radius) ? radius : 3;
    private readonly double _depth = double.TryParse(Environment.GetEnvironmentVariable("LAYERON_BENCH_DEPTH"), out var depth) ? depth : 0;
    private readonly double _streamIntervalMs =
        double.TryParse(Environment.GetEnvironmentVariable("LAYERON_BENCH_STREAM_MS"), out var streamMs) ? streamMs : 0;
    private readonly List<double> _queueLatencies = [];
    private readonly List<double> _frameIntervals = [];
    private long _streamStart;
    private long _lastStreamFrame;
    private int _streamHandled;
    private double _pressMs;
    private double _releaseMs;
    private double _burstMs;
    private double _commitMs;
    private int _remaining;
    private int _warmupLeft = WarmupMoves;
    private double _u = 100;
    private double _v = 100;
    private double _uDirection = 1;
    private SliceViewControl? _axialView;
    private bool _simulateRealMouse;
    private int _moveIndex;
    private bool _waiting;
    private Action? _completed;

    public BrushStrokeBenchmark(MainWindow app, MaskService maskService, int moves = 40)
    {
        _app = app;
        _maskService = maskService;
        _moves = Math.Max(1, moves);
    }

    public void Run(Action? completed = null)
    {
        _completed = completed;
        _remaining = _moves;
        _app.Window.Topmost = true;
        _app.Window.ShowActivated = true;
        if (Environment.GetEnvironmentVariable("LAYERON_BENCH_MAXIMIZE") == "1")
            _app.Window.WindowState = WindowState.Maximized;

        // The caller has already opened the project on the UI thread. Let the window settle and
        // become active for a moment before driving the stroke.
        var settle = new DispatcherTimer(TimeSpan.FromMilliseconds(500));
        settle.Tick += () =>
        {
            settle.Stop();
            settle.Dispose();
            OnWindowReady();
        };
        settle.Start();
    }

    private async void OnWindowReady()
    {
        _app.Window.Topmost = true;
        _app.Window.Activate();

        if (!_maskService.HasProject || _app.State.Volume is null)
        {
            Console.WriteLine("BRUSH setup failed: no project is open.");
            _completed?.Invoke();
            return;
        }
        var mask = await _maskService.CreateAsync("BrushBench", unchecked((int)0x80FF0000), visible: true)
            .ConfigureAwait(true);
        if (Environment.GetEnvironmentVariable("LAYERON_BENCH_FILL") == "1")
        {
            var volume = _app.State.Volume!;
            var bitmap = await _maskService.GetBitmapAsync(mask.Id).ConfigureAwait(true);
            var x = _app.State.X;
            var y = _app.State.Y;
            var z = _app.State.Z;

            var xy = new bool[volume.Y, volume.X];
            for (var yy = 0; yy < volume.Y; yy++)
            for (var xx = 0; xx < volume.X; xx++)
                xy[yy, xx] = yy < 80 || yy > 140;
            bitmap.SetXYSlice(z, xy);
            var xz = new bool[volume.Z, volume.X];
            for (var zz = 0; zz < volume.Z; zz++)
            for (var xx = 0; xx < volume.X; xx++)
                xz[zz, xx] = true;
            bitmap.SetXZSlice(y, xz);
            var yz = new bool[volume.Z, volume.Y];
            for (var zz = 0; zz < volume.Z; zz++)
            for (var yy = 0; yy < volume.Y; yy++)
                yz[zz, yy] = true;
            bitmap.SetYZSlice(x, yz);

            _maskService.NotifyContentChanged(mask.Id);
        }
        _app.MaskEditing.SetActiveMask(mask.Id);
        _app.ToolHost.ActivateTool("layeron.tools.brush");
        _app.ToolHost.SetOption("layeron.tools.brush", "radius", _radius);
        _app.ToolHost.SetOption("layeron.tools.brush", "depth", _depth);
        _axialView = FindAxialView(_app.Window);
        _simulateRealMouse = Environment.GetEnvironmentVariable("LAYERON_BENCH_REAL_MOUSE") == "1";

        var settle = new DispatcherTimer(TimeSpan.FromMilliseconds(500));
        settle.Tick += () =>
        {
            settle.Stop();
            settle.Dispose();
            _app.Window.Topmost = true;
            _app.Window.Activate();
            BeginStroke();
        };
        settle.Start();
    }

    private void BeginStroke()
    {
        var pressWatch = Stopwatch.StartNew();
        _app.ToolHost.HandlePointer(
            SliceOrientation.Axial,
            SlicePointerPhase.Press,
            _u,
            _v,
            SliceKeyModifiers.None,
            0);
        pressWatch.Stop();
        _pressMs = pressWatch.Elapsed.TotalMilliseconds;
        var firstMove = new DispatcherTimer(TimeSpan.FromMilliseconds(100));
        firstMove.Tick += () =>
        {
            firstMove.Stop();
            firstMove.Dispose();
            if (_streamIntervalMs > 0)
                StartStream();
            else
            {
                _app.Window.FrameRendered += OnFrameRendered;
                BeginNextMove();
            }
        };
        firstMove.Start();
    }

    private void StartStream()
    {
        _streamStart = Stopwatch.GetTimestamp();
        _lastStreamFrame = 0;
        _streamHandled = 0;
        _app.Window.FrameRendered += OnStreamFrameRendered;

        var count = _moves + WarmupMoves;
        var intervalTicks = (long)(_streamIntervalMs / 1000.0 * Stopwatch.Frequency);
        var dispatcher = Application.Current?.Dispatcher ?? throw new InvalidOperationException("Benchmark requires a running application.");
        var thread = new Thread(() =>
        {
            var origin = Stopwatch.GetTimestamp();
            for (var i = 0; i < count; i++)
            {
                var target = origin + intervalTicks * (i + 1);
                while (Stopwatch.GetTimestamp() < target)
                    Thread.Sleep(0);
                var posted = Stopwatch.GetTimestamp();
                var index = i;
                dispatcher.BeginInvoke(() => OnStreamMove(index, posted));
            }
        })
        {
            IsBackground = true,
            Name = "Brush benchmark pointer producer",
        };
        thread.Start();
    }

    private void AdvanceU(double step)
    {
        var maxU = Math.Max(0, (_app.State.Volume?.X ?? 512) - 8);
        if (_u + _uDirection * step > maxU)
            _uDirection = -1;
        else if (_u + _uDirection * step < 8)
            _uDirection = 1;
        _u += _uDirection * step;
    }

    private static SliceViewControl? FindAxialView(Element root)
    {
        SliceViewControl? found = null;
        VisualTree.Visit(root, element =>
        {
            if (element is SliceViewControl view && view.Orientation == SliceOrientation.Axial)
                found = view;
        });
        return found;
    }

    private void OnStreamMove(int index, long posted)
    {
        var begin = Stopwatch.GetTimestamp();
        var queueMs = (begin - posted) * 1000.0 / Stopwatch.Frequency;
        AdvanceU(_step);
        _handleWatch.Restart();
        _app.ToolHost.HandlePointer(
            SliceOrientation.Axial,
            SlicePointerPhase.Move,
            _u,
            _v,
            SliceKeyModifiers.None,
            0);
        if (_simulateRealMouse)
            _axialView?.InvalidateVisual();
        _handleWatch.Stop();

        if (index >= WarmupMoves)
        {
            _queueLatencies.Add(queueMs);
            _handleTimes.Add(_handleWatch.Elapsed.TotalMilliseconds);
        }

        _streamHandled++;
        if (_streamHandled == _moves + WarmupMoves)
        {
            var settle = new DispatcherTimer(TimeSpan.FromMilliseconds(100));
            settle.Tick += () =>
            {
                settle.Stop();
                settle.Dispose();
                _app.Window.FrameRendered -= OnStreamFrameRendered;
                CompleteStream();
            };
            settle.Start();
        }
    }

    private void OnStreamFrameRendered()
    {
        var now = Stopwatch.GetTimestamp();
        if (_lastStreamFrame != 0)
            _frameIntervals.Add((now - _lastStreamFrame) * 1000.0 / Stopwatch.Frequency);
        _lastStreamFrame = now;
    }

    private void BeginNextMove()
    {
        _moveIndex++;
        AdvanceU(_step);
        _handleWatch.Restart();
        _totalWatch.Restart();
        _app.ToolHost.HandlePointer(
            SliceOrientation.Axial,
            SlicePointerPhase.Move,
            _u,
            _v,
            SliceKeyModifiers.None,
            0);
        _handleWatch.Stop();

        if (_warmupLeft == 0)
            _handleTimes.Add(_handleWatch.Elapsed.TotalMilliseconds);
        _waiting = true;
    }

    private void OnFrameRendered()
    {
        if (!_waiting)
            return;
        _waiting = false;
        _totalWatch.Stop();

        if (_warmupLeft > 0)
        {
            _warmupLeft--;
            BeginNextMove();
            return;
        }

        _totalTimes.Add(_totalWatch.Elapsed.TotalMilliseconds);
        _remaining--;
        if (_remaining > 0)
            BeginNextMove();
        else
            Finish();
    }

    private async void CompleteStream()
    {
        var releaseWatch = Stopwatch.StartNew();
        _app.ToolHost.HandlePointer(
            SliceOrientation.Axial,
            SlicePointerPhase.Release,
            _u,
            _v,
            SliceKeyModifiers.None,
            0);
        releaseWatch.Stop();
        _releaseMs = releaseWatch.Elapsed.TotalMilliseconds;

        var commitWatch = Stopwatch.StartNew();
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnHistoryChanged(object? sender, EventArgs e)
        {
            if (_app.MaskEditing.CanUndo)
                completion.TrySetResult(true);
        }
        _app.MaskEditing.HistoryChanged += OnHistoryChanged;
        if (_app.MaskEditing.CanUndo)
            completion.TrySetResult(true);
        else
            await completion.Task.ConfigureAwait(true);
        commitWatch.Stop();
        _app.MaskEditing.HistoryChanged -= OnHistoryChanged;
        _commitMs = commitWatch.Elapsed.TotalMilliseconds;

        static double Percentile(List<double> values, double q)
        {
            var sorted = values.OrderBy(v => v).ToArray();
            if (sorted.Length == 0)
                return 0;
            var index = Math.Clamp((int)Math.Ceiling(q * sorted.Length) - 1, 0, sorted.Length - 1);
            return sorted[index];
        }

        var elapsedMs = (Stopwatch.GetTimestamp() - _streamStart) * 1000.0 / Stopwatch.Frequency;
        Console.WriteLine(
            $"BRUSH-STREAM moves={_queueLatencies.Count} interval={_streamIntervalMs:F1}ms radius={_radius} depth={_depth} step={_step} " +
            $"(warmup={WarmupMoves} discarded)");
        Console.WriteLine(
            $"  press handling cpu ms: {_pressMs:F2}; release handling cpu ms: {_releaseMs:F2}; " +
            $"release -> history commit ms: {_commitMs:F2}");
        Console.WriteLine(
            $"  queue latency post->handled ms: avg={_queueLatencies.Average():F2} " +
            $"p50={Percentile(_queueLatencies, 0.5):F2} p95={Percentile(_queueLatencies, 0.95):F2} " +
            $"max={_queueLatencies.Max():F2}");
        Console.WriteLine(
            $"  pointer move handling cpu ms: avg={_handleTimes.Average():F2} " +
            $"p50={Percentile(_handleTimes, 0.5):F2} p95={Percentile(_handleTimes, 0.95):F2} " +
            $"max={_handleTimes.Max():F2}");
        Console.WriteLine(
            $"  frames rendered during stream={_frameIntervals.Count + 1} " +
            $"avgInterval={(_frameIntervals.Count > 0 ? _frameIntervals.Average() : 0):F2}ms " +
            $"p95Interval={Percentile(_frameIntervals, 0.95):F2}ms " +
            $"streamElapsed={elapsedMs:F1}ms");
        Console.WriteLine();
        Console.Out.Flush();
        _completed?.Invoke();
    }

    private async void Finish()
    {
        _app.Window.FrameRendered -= OnFrameRendered;

        // Measure the worst case where many pointer moves arrive back-to-back before a frame can run.
        const int burstMoves = 100;
        var burstWatch = Stopwatch.StartNew();
        for (var i = 0; i < burstMoves; i++)
        {
            AdvanceU(2);
            _app.ToolHost.HandlePointer(
                SliceOrientation.Axial,
                SlicePointerPhase.Move,
                _u,
                _v,
                SliceKeyModifiers.None,
                0);
        }
        burstWatch.Stop();
        _burstMs = burstWatch.Elapsed.TotalMilliseconds;

        var releaseWatch = Stopwatch.StartNew();
        _app.ToolHost.HandlePointer(
            SliceOrientation.Axial,
            SlicePointerPhase.Release,
            _u,
            _v,
            SliceKeyModifiers.None,
            0);
        releaseWatch.Stop();
        _releaseMs = releaseWatch.Elapsed.TotalMilliseconds;

        var commitWatch = Stopwatch.StartNew();
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnHistoryChanged(object? sender, EventArgs e)
        {
            if (_app.MaskEditing.CanUndo)
                completion.TrySetResult(true);
        }
        _app.MaskEditing.HistoryChanged += OnHistoryChanged;
        if (_app.MaskEditing.CanUndo)
            completion.TrySetResult(true);
        else
            await completion.Task.ConfigureAwait(true);
        commitWatch.Stop();
        _app.MaskEditing.HistoryChanged -= OnHistoryChanged;
        _commitMs = commitWatch.Elapsed.TotalMilliseconds;

        static double Percentile(List<double> values, double q)
        {
            var sorted = values.OrderBy(v => v).ToArray();
            if (sorted.Length == 0)
                return 0;
            var index = Math.Clamp((int)Math.Ceiling(q * sorted.Length) - 1, 0, sorted.Length - 1);
            return sorted[index];
        }

        Console.WriteLine(
            $"BRUSH moves={_totalTimes.Count} radius={_radius} depth={_depth} step={_step} " +
            $"(warmup={WarmupMoves} discarded)");
        Console.WriteLine(
            $"  press handling cpu ms: {_pressMs:F2}; release handling cpu ms: {_releaseMs:F2}; " +
            $"release -> history commit ms: {_commitMs:F2}");
        Console.WriteLine(
            $"  pointer move handling cpu ms: avg={_handleTimes.Average():F2} " +
            $"p50={Percentile(_handleTimes, 0.5):F2} p95={Percentile(_handleTimes, 0.95):F2} " +
            $"min={_handleTimes.Min():F2} max={_handleTimes.Max():F2}");
        Console.WriteLine(
            $"  pointer move -> frame presented ms: avg={_totalTimes.Average():F2} " +
            $"p50={Percentile(_totalTimes, 0.5):F2} p95={Percentile(_totalTimes, 0.95):F2} " +
            $"min={_totalTimes.Min():F2} max={_totalTimes.Max():F2}");
        Console.WriteLine(
            $"  burst {burstMoves} moves handling cpu ms: total={_burstMs:F2} avg={_burstMs / burstMoves:F2}");

        Console.WriteLine();
        Console.Out.Flush();
        _completed?.Invoke();
    }
}
