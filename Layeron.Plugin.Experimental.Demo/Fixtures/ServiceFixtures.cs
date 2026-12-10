namespace Layeron.Plugin.Experimental;

// Fixtures for the capability-slot shape: one host-carried contract, one or more providers, and a
// consumer that reads the single value. The contract lives in the host assembly on purpose, so the
// host is its publisher and is the only party allowed to declare the point.

/// <summary>
/// A host capability. Host-carried (<see cref="PluginDescriptor.HostSourceId"/> is its publisher),
/// so a plugin can provide an implementation but can never own or create the point.
/// </summary>
internal interface IHostClock
{
    string Name { get; }
}

internal sealed class HostClock(string name) : IHostClock
{
    public string Name { get; } = name;
}

/// <summary>
/// Provides the host capability. <paramref name="single"/> selects the capability-slot path; the
/// collection path is only used to prove that mixing the two is rejected.
/// </summary>
internal sealed class ClockProviderPlugin(IPluginContext context, string name, bool single) : IPlugin
{
    public void Activate()
    {
        if (single)
            context.Registry.Provide<IHostClock>(new HostClock(name));
        else
            context.Registry.Contribute<IHostClock>(new HostClock(name));
    }
}

/// <summary>Reads the host capability as a single value, which is the whole point of the slot.</summary>
internal sealed class ClockReaderPlugin(IPluginContext context, ScenarioHost trace) : IPlugin
{
    public void Activate()
    {
        var required = context.Registry.Require<IHostClock>();
        var optional = context.Registry.TryGet<IHostClock>();

        trace.Record(context.PluginId, $"clock:{required.Name}:{optional?.Name ?? "null"}");
    }
}

/// <summary>
/// Defensive fixture: a non-publisher tries to create a point implicitly. The host is the contract's
/// publisher, so the contribution must fail instead of owning a point the plugin cannot remove.
/// </summary>
internal sealed class RogueClockPlugin(IPluginContext context) : IPlugin
{
    public void Activate() =>
        context.Registry.Contribute<IHostClock>(new HostClock(context.PluginId));
}
