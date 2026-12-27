using System.Diagnostics;
using Aprillz.MewUI;
using Aprillz.MewUI.Diagnostics;
using Layeron.App.ViewModels;

namespace Layeron.App;

/// <summary>
/// UI-thread slice paging benchmark. Each iteration starts the total stopwatch before changing the
/// shared slice index (which synchronously rebuilds the affected slice bitmap), then stops on the
/// next Window.FrameRendered event. Total time therefore covers state handling + bitmap rebuild +
/// layout/render/present for one slice switch.
/// </summary>
public sealed class SliceFrameBenchmark
{
    private const int WarmupFrames = 5;

    private readonly LayeronWindow _window;
    private readonly SliceViewerState _state;
    private readonly int _frames;
    private readonly bool _randomJumps;
    private readonly Random _random = new(20261225);
    private readonly Stopwatch _totalWatch = new();
    private readonly Stopwatch _frameWaitWatch = new();
    private readonly List<double> _totalTimes = [];
    private readonly List<double> _rebuildTimes = [];
    private readonly List<double> _frameWaitTimes = [];
    private readonly List<int> _jumpDistances = [];
    private readonly List<FramePerformanceStats> _frameStats = [];
    private int _remaining;
    private int _warmupLeft = WarmupFrames;
    private int _direction = 1;
    private bool _waiting;
    private Action? _completed;

    public SliceFrameBenchmark(LayeronWindow window, SliceViewerState state, int frames = 60, bool randomJumps = false)
    {
        _window = window;
        _state = state;
        _frames = Math.Max(1, frames);
        _randomJumps = randomJumps;
    }

    public void Run(Action? completed = null)
    {
        _completed = completed;
        _remaining = _frames;
        _warmupLeft = WarmupFrames;
        // Keep the measured window on top and active so the render loop is not occluded/throttled.
        _window.Topmost = true;
        _window.ShowActivated = true;
        _window.FrameRendered += OnFrameRendered;
        _window.FirstFrameRendered += BeginAfterWarmup;
    }

    private void BeginAfterWarmup()
    {
        _window.FirstFrameRendered -= BeginAfterWarmup;
        _window.Topmost = true;
        _window.Activate();

        // Give the window a moment to become the foreground window before measuring.
        var settle = new DispatcherTimer(TimeSpan.FromMilliseconds(1000));
        settle.Tick += () =>
        {
            settle.Stop();
            settle.Dispose();
            _window.Topmost = true;
            _window.Activate();
            BeginNext();
        };
        settle.Start();
    }

    private void BeginNext()
    {
        var slice = _state.PlaneSlice(SliceOrientation.Axial);
        var depth = _state.DimensionOf(SliceOrientation.Axial);
        int delta;

        if (_randomJumps)
        {
            // Jump at least half the volume depth away, in the opposite half.
            int half = depth / 2;
            int target = slice < half
                ? _random.Next(Math.Min(depth - 1, slice + half), depth)
                : _random.Next(0, Math.Max(1, slice - half + 1));
            delta = target - slice;
        }
        else
        {
            if (slice >= depth - 1)
                _direction = -1;
            else if (slice <= 0)
                _direction = 1;
            delta = _direction;
        }

        var rebuild = Stopwatch.StartNew();
        _totalWatch.Restart();
        _state.MoveSlice(SliceOrientation.Axial, delta);
        rebuild.Stop();
        _frameWaitWatch.Restart();
        if (_warmupLeft == 0)
        {
            _rebuildTimes.Add(rebuild.Elapsed.TotalMilliseconds);
            _jumpDistances.Add(Math.Abs(delta));
        }

        _waiting = true;
    }

    private void OnFrameRendered()
    {
        if (!_waiting)
            return;

        _waiting = false;
        _frameWaitWatch.Stop();
        _totalWatch.Stop();

        if (_warmupLeft > 0)
        {
            _warmupLeft--;
            BeginNext();
            return;
        }

        _totalTimes.Add(_totalWatch.Elapsed.TotalMilliseconds);
        _frameWaitTimes.Add(_frameWaitWatch.Elapsed.TotalMilliseconds);
        var stats = _window.LastFramePerformanceStats;
        if (!stats.IsEmpty)
            _frameStats.Add(stats);

        _remaining--;
        if (_remaining > 0)
            BeginNext();
        else
            Finish();
    }

    private void Finish()
    {
        _window.FrameRendered -= OnFrameRendered;

        static double Percentile(List<double> values, double q)
        {
            var sorted = values.OrderBy(v => v).ToArray();
            if (sorted.Length == 0)
                return 0;
            var index = Math.Clamp((int)Math.Ceiling(q * sorted.Length) - 1, 0, sorted.Length - 1);
            return sorted[index];
        }

        Console.WriteLine(
            $"BENCH slices={_totalTimes.Count} mode={(_randomJumps ? "random-far" : "sequential")} " +
            $"(warmup={WarmupFrames} discarded, avgJump={_jumpDistances.Average():F0}, minJump={_jumpDistances.Min()})");
        Console.WriteLine(
            $"  slice switch -> frame presented ms: avg={_totalTimes.Average():F2} " +
            $"p50={Percentile(_totalTimes, 0.5):F2} p95={Percentile(_totalTimes, 0.95):F2} " +
            $"min={_totalTimes.Min():F2} max={_totalTimes.Max():F2}");
        Console.WriteLine(
            $"  slice bitmap rebuild cpu ms: avg={_rebuildTimes.Average():F2} " +
            $"p50={Percentile(_rebuildTimes, 0.5):F2} p95={Percentile(_rebuildTimes, 0.95):F2}");
        Console.WriteLine(
            $"  remainder until FrameRendered ms: avg={_frameWaitTimes.Average():F2} " +
            $"p50={Percentile(_frameWaitTimes, 0.5):F2} p95={Percentile(_frameWaitTimes, 0.95):F2}");

        if (_frameStats.Count > 0)
        {
            Console.WriteLine(
                $"  MewUI frame stats ms (n={_frameStats.Count}): frameAvg={_frameStats.Average(s => s.FrameMs):F2} " +
                $"renderBodyAvg={_frameStats.Average(s => s.RenderBodyMs):F2} " +
                $"layoutAvg={_frameStats.Average(s => s.LayoutMs):F2} " +
                $"presentAvg={_frameStats.Average(s => s.PresentMs):F2}");
        }
        else
        {
            Console.WriteLine("  MewUI frame stats: unavailable in this build");
        }

        Console.Out.Flush();
        _completed?.Invoke();
    }
}
