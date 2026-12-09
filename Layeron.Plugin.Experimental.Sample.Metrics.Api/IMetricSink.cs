using Layeron.Plugin.Experimental;

namespace Layeron.Plugin.Experimental.Sample.Metrics;

/// <summary>
/// A contract published by the reloadable <c>sample.metrics</c> plugin.
/// <para>
/// Because its owner can be hot reloaded, this contract is hot updatable: an update rebuilds the
/// whole contract group, which is what lets a new <see cref="IMetricSink"/> identity replace the old
/// one without any plugin observing a stale type.
/// </para>
/// <para>
/// Like every contract, it has no id member: the registry records which plugin contributed a sink,
/// and that owner is what the hub attributes a reading to.
/// </para>
/// </summary>
[ExtensionPointId("experimental.sample.metrics")]
public interface IMetricSink
{
    void OnMetric(MetricReading reading);
}

/// <summary>One reading a sink receives.</summary>
public sealed record MetricReading(string Name, double Value, string Source);
