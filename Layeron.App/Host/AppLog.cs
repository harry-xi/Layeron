using Layeron.Plugin;

namespace Layeron.App.Host;

/// <summary>Minimal console logger for the host and plugins until the log window exists.</summary>
public sealed class AppLog : IPluginLog
{
    public void Debug(string message)
    {
        if (Environment.GetEnvironmentVariable("LAYERON_PLUGIN_DEBUG") == "1")
            Console.WriteLine($"[debug] {message}");
    }

    public void Info(string message) => Console.WriteLine($"[info] {message}");

    public void Warn(string message) => Console.WriteLine($"[warn] {message}");

    public void Error(string message, Exception? exception = null) =>
        Console.Error.WriteLine($"[error] {message}{(exception is null ? "" : $" ({exception.GetType().Name}: {exception.Message})")}");
}
