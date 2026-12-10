using Layeron.Plugin.Experimental;
using Layeron.Plugin.Experimental.Sample.Metrics;

namespace Layeron.Plugin.Experimental.Sample.Metrics.Rogue;

/// <summary>
/// Negative sample: it references the deployed metrics contract but never declares a dependency on
/// <c>sample.metrics</c>, the plugin that publishes it.
/// <para>
/// The host rejects it before activation. This is the structural reason a contribution can never
/// outlive its point: naming the contract type already forces the contributor into the publisher's
/// dependent subtree, so the publisher's reload tears the contributor down first.
/// </para>
/// </summary>
[Plugin("sample.metrics.rogue")]
public sealed class SampleRogueMetricsPlugin : IPlugin
{
    private readonly IPluginContext _context;

    public SampleRogueMetricsPlugin(IPluginContext context) => _context = context;

    public void Activate() =>
        _context.Registry.Contribute<IMetricSink>(new RogueSink(_context.PluginId));

    private sealed class RogueSink(string pluginId) : IMetricSink
    {
        public void OnMetric(MetricReading reading) => _ = $"{pluginId}:{reading.Name}";
    }
}
