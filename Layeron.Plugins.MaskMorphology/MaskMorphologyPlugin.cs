using Layeron.Plugin.Abstractions;

namespace Layeron.Plugins.MaskMorphology;

/// <summary>
/// Contributes a tool panel that applies binary morphology to mask layers - dilate, erode, open and
/// close. The algorithms themselves have no UI dependency, so they can also be used by scripts or
/// other plugins.
/// <para>
/// Region growing is not part of this plugin: it is a mask tool of the host application, where the
/// seed is picked on a slice and the grow is started from the mask tools panel.
/// </para>
/// </summary>
[Plugin("layeron.maskmorphology")]
public sealed class MaskMorphologyPlugin : IPlugin
{
    public void Activate(IPluginContext context)
    {
        var services = context.Services;

        context.Registry.AddTool(new ToolContribution
        {
            Id = "morphology",
            Title = "掩膜形态学",
            PreferredDock = DockHint.Right,
            ContentFactory = () => new MaskMorphologyView(services)
        });
    }
}
