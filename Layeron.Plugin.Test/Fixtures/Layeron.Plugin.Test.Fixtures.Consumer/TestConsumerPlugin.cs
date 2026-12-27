using Layeron.Plugin;
using Layeron.Plugin.Test.Fixtures.Contracts;

namespace Layeron.Plugin.Test.Fixtures.Consumer;

[Plugin("test.consumer")]
public sealed class TestConsumerPlugin : IPlugin
{
    private readonly IPluginContext _context;

    public TestConsumerPlugin(IPluginContext context) => _context = context;

    public void Activate()
    {
        _context.Registry.Contribute<ITestObserver>(new ConsumerObserver());
        _context.Registry.Track(new ActionDisposable(() => _context.Log.Info("test.consumer:Dispose")));
    }

    private sealed class ConsumerObserver : ITestObserver
    {
        public void Observe(string message)
        {
        }
    }
}
