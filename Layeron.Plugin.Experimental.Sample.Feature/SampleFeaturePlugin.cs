using Layeron.Plugin.Experimental;
using Layeron.Plugin.Experimental.Sample.Actions;

namespace Layeron.Plugin.Experimental.Sample.Feature;

/// <summary>
/// Reloadable sample. It contributes a live observer to the point published by sample.app, so the
/// app can call into this plugin and the observer can call back through the reply callback.
/// </summary>
[Plugin("sample.feature")]
public sealed class SampleFeaturePlugin : IPlugin
{
    private readonly IPluginContext _context;

    public SampleFeaturePlugin(IPluginContext context) => _context = context;

    public void Activate()
    {
        Record("Activate");

        // The application plugin published the point, so a plain contribution is enough: there is no
        // point to look up and no null to handle.
        _context.Registry.Contribute<ISampleObserver>(
            new FeatureObserver(_context.PluginId, _context.Services.Log));

        // A view is something the host displays. The plugin creates it, the host owns it, and it is
        // gone as soon as this plugin unloads.
        _context.Registry.Contribute<IPluginView>(new FeatureView(_context.PluginId));

        _context.Registry.Track(new ActionDisposable(() => Record("Dispose")));
    }

    private void Record(string @event) =>
        _context.Services.Log.Info($"{_context.PluginId}:{@event}");
}

internal sealed class FeatureObserver(string pluginId, IPluginLog log) : ISampleObserver
{
    public void OnMessage(SampleMessage message, Action<string> reply)
    {
        log.Info($"{pluginId}:receive:{message.Sequence}:{message.From}:{message.Text}");

        if (message.From == "sample.app")
            reply($"feature-ack {message.Text}");
    }
}

/// <summary>
/// The plugin's own view. <see cref="CreateView"/> returns an object created inside the plugin's
/// load context, which is exactly what "the plugin brings its own window" means: the host never has
/// to know the plugin's widget type, and dropping the object releases the plugin's types with it.
/// </summary>
internal sealed class FeatureView(string pluginId) : IPluginView
{
    public string Title => "Feature window";

    public object CreateView() => new FeatureViewContent(pluginId);
}

internal sealed class FeatureViewContent(string pluginId)
{
    public override string ToString() => $"content of {pluginId}";
}
