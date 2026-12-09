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
/// </summary>
[Plugin("sample.metrics")]
public sealed class SampleMetricsPlugin : IPlugin
{
    private readonly IPluginContext _context;

    public SampleMetricsPlugin(IPluginContext context) => _context = context;

    public void Activate()
    {
        Record("Activate");

        var point = _context.Registry.DefinePoint<IMetricSink>(displayName: "Sample metric sinks");

        // The contribution carries its owner, so the hub never asks a sink who it is.
        _context.Registry.Track(point.Subscribe(contribution =>
            contribution.Value.OnMetric(
                new MetricReading("welcome", 1.0, contribution.OwnerPluginId))));

        _context.Registry.Track(new ActionDisposable(() => Record("Dispose")));
    }

    private void Record(string @event) =>
        _context.Services.Log.Info($"{_context.PluginId}:{@event}");
}
