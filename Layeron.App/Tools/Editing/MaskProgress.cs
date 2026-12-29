using System;
using System.Threading;

namespace Layeron.App.Tools.Editing;

/// <summary>
/// Throttles progress callbacks of the block-parallel mask operations.
/// <para>
/// A boolean operation walks thousands of 64³ blocks, and a clip copies them, so reporting every
/// step would post thousands of UI messages and cost more than the work itself. A report is sent
/// only when the fraction gained at least one permille and at least <see cref="IntervalMs"/> passed
/// since the previous one; the final call is always sent by <see cref="Complete"/>. All members are
/// safe to call from several worker threads.
/// </para>
/// </summary>
internal sealed class MaskProgressCounter
{
    private const int IntervalMs = 40;

    private readonly Action<double>? _report;
    private readonly long _total;
    private long _done;
    private long _lastReportTicks;
    private long _lastPermille = -1;

    public MaskProgressCounter(long total, Action<double>? report)
    {
        _total = total;
        _report = report;
    }

    /// <summary>Marks one unit of work done and reports the fraction when the throttle allows it.</summary>
    public void Advance()
    {
        var done = Interlocked.Increment(ref _done);
        if (_report is null)
            return;

        var fraction = _total <= 0 ? 1.0 : Math.Min(1.0, done / (double)_total);
        var permille = (long)(fraction * 1000);
        if (permille == Interlocked.Read(ref _lastPermille))
            return;

        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastReportTicks);
        if (now - last < IntervalMs)
            return;
        if (Interlocked.CompareExchange(ref _lastReportTicks, now, last) != last)
            return;

        Interlocked.Exchange(ref _lastPermille, permille);
        _report(fraction);
    }

    /// <summary>Reports completion exactly once, whatever the throttle did before.</summary>
    public void Complete()
    {
        Interlocked.Exchange(ref _lastPermille, 1000);
        _report?.Invoke(1.0);
    }
}
