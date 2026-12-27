using Layeron.Plugin;
using Layeron.Plugin.Test.Fixtures.Contracts;

namespace Layeron.Plugin.Test.Fixtures.Rogue;

[Plugin("test.rogue")]
public sealed class TestRoguePlugin : IPlugin
{
    private readonly IPluginContext _context;

    public TestRoguePlugin(IPluginContext context) => _context = context;

    public void Activate()
    {
        _context.Registry.Contribute<ITestObserver>(new RogueObserver());
    }

    private sealed class RogueObserver : ITestObserver
    {
        public void Observe(string message)
        {
        }
    }
}
