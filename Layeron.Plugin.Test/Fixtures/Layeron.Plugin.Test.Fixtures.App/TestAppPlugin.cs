using Layeron.Plugin;
using Layeron.Plugin.Test.Fixtures.Contracts;

namespace Layeron.Plugin.Test.Fixtures.App;

[Plugin("test.app")]
public sealed class TestAppPlugin : IApplicationPlugin
{
    private readonly IPluginContext _context;

    public TestAppPlugin(IPluginContext context) => _context = context;

    public void OnLoad()
    {
    }

    public void Activate()
    {
        _context.Registry.DefinePoint<ITestObserver>(displayName: "Test observers");
        _context.Registry.Contribute<ITestObserver>(new AppObserver());
        _context.Registry.Track(new ActionDisposable(() => _context.Log.Info("test.app:Dispose")));
    }

    public void OnEnable()
    {
    }

    public void OnHostShutdown()
    {
    }

    private sealed class AppObserver : ITestObserver
    {
        public void Observe(string message)
        {
        }
    }
}
