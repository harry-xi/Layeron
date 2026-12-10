using Layeron.Plugin.Experimental;
using Layeron.Plugin.Experimental.Sample.Metrics;

namespace Layeron.Plugin.Experimental.Sample.Metrics.Hub;

/// <summary>
/// Reloadable plugin that publishes the metrics contract and owns its extension point.
/// <para>
/// It is the anchor of an <em>updatable</em> contract subtree: reloading this plugin republishes
/// <c>Sample.Metrics.Api</c>, so the host tears down the whole subtree and rebuilds it from disk. A
/// consumer therefore never keeps a stale <see cref="IMetricSink"/> identity.
/// </para>
/// <para>
/// The point is never declared explicitly. This plugin publishes the contract, so contributing the
/// first sink creates the point implicitly - owned by this plugin, and destroyed together with it.
/// A consumer that depends on this plugin can contribute to the same point, but cannot create or
/// remove it.
/// </para>
/// </summary>
[Plugin("sample.metrics")]
public sealed class SampleMetricsPlugin : IPlugin
{
    private readonly IPluginContext _context;

    public SampleMetricsPlugin(IPluginContext context) => _context = context;

    public void Activate()
    {
        Record("Activate");

        // Creating the point is implicit: only the contract's publisher may do it, so the implicit
        // path and an explicit DefinePoint have exactly the same lifetime and ownership.
        _context.Registry.Contribute<IMetricSink>(new HubSink(_context.PluginId, _context.Services.Log));

        // Subscribing after the first contribution means this hub only welcomes sinks that arrive
        // later, which are the readers downstream of it.
        var point = _context.Registry.GetPoint<IMetricSink>()
            ?? throw new InvalidOperationException("The hub's own contribution must create the point.");

        // The contribution carries its owner, so the hub never asks a sink who it is.
        _context.Registry.Track(point.Subscribe(contribution =>
            contribution.Value.OnMetric(
                new MetricReading("welcome", 1.0, contribution.OwnerPluginId))));

        _context.Registry.Track(new ActionDisposable(() => Record("Dispose")));
    }

    private void Record(string @event) =>
        _context.Services.Log.Info($"{_context.PluginId}:{@event}");
}

/// <summary>
/// The publisher's own sink, so the point exists as soon as the hub is activated. It also shows that
/// a publisher is just another contributor: the registry records its owner like any other.
/// </summary>
internal sealed class HubSink(string pluginId, IPluginLog log) : IMetricSink
{
    public void OnMetric(MetricReading reading) =>
        log.Info($"{pluginId}:metric:{reading.Name}={reading.Value} from {reading.Source}");
}
