using Layeron.Plugin.Experimental;
using Layeron.Plugin.Experimental.Sample.Metrics;

namespace Layeron.Plugin.Experimental.Sample.Metrics.Reader;

/// <summary>
/// Reloadable consumer of the metrics contract. It also declares an <em>optional</em> dependency on
/// <c>sample.optional</c>, which is deliberately absent from this deployment: the plugin still loads
/// and reports that the probe found nothing.
/// </summary>
[Plugin("sample.metrics.reader")]
public sealed class SampleMetricsReaderPlugin : IPlugin
{
    private readonly IPluginContext _context;

    public SampleMetricsReaderPlugin(IPluginContext context) => _context = context;

    public void Activate()
    {
        var optional = _context.GetDependency("sample.optional");
        _context.Services.Log.Info(
            $"{_context.PluginId}:Activate optional.sample.optional=" +
            (optional is null ? "absent" : $"present@v{optional.Version}"));

        // The hub publishes the point, so the consumer contributes directly: there is nothing to look
        // up and no null to handle. If the hub had not published it, Contribute would say so.
        _context.Registry.Contribute<IMetricSink>(
            new ReaderSink(_context.PluginId, _context.Services.Log));

        _context.Registry.Track(new ActionDisposable(
            () => _context.Services.Log.Info($"{_context.PluginId}:Dispose")));
    }
}

internal sealed class ReaderSink(string pluginId, IPluginLog log) : IMetricSink
{
    public void OnMetric(MetricReading reading) =>
        log.Info($"{pluginId}:metric:{reading.Name}={reading.Value} from {reading.Source}");
}
