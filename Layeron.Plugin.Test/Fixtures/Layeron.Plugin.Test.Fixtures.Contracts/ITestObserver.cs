using Layeron.Plugin;

namespace Layeron.Plugin.Test.Fixtures.Contracts;

[ExtensionPointId("layeron.test.observers")]
public interface ITestObserver
{
    void Observe(string message);
}
