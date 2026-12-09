using Layeron.Plugin.Experimental;

namespace Layeron.Plugin.Experimental.Sample.Metrics;

/// <summary>
/// A contract published by the reloadable <c>sample.metrics</c> plugin.
/// <para>
/// Because its owner can be hot reloaded, this contract is hot updatable: an update rebuilds the
/// whole contract group, which is what lets a new <see cref="IMetricSink"/> identity replace the old
/// one without any plugin observing a stale type.
/// </para>
/// </summary>
[ExtensionPointId("experimental.sample.metrics")]
public interface IMetricSink
{
    string Id { get; }

    void OnMetric(MetricReading reading);
}

/// <summary>One reading a sink receives.</summary>
public sealed record MetricReading(string Name, double Value, string Source);
