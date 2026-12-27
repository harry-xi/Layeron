namespace Layeron.Contracts;

/// <summary>The currently open project session. One SQLite project file maps to one session.</summary>
public sealed record SessionInfo(string ProjectPath, string Name)
{
    public static SessionInfo FromPath(string projectPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        return new SessionInfo(projectPath, Path.GetFileNameWithoutExtension(projectPath));
    }
}

public enum SessionChangeKind
{
    Opened,
    Closed,
    Switched
}

public sealed class SessionChangedEventArgs(
    SessionChangeKind kind,
    SessionInfo? current,
    SessionInfo? previous) : EventArgs
{
    public SessionChangeKind Kind { get; } = kind;

    public SessionInfo? Current { get; } = current;

    public SessionInfo? Previous { get; } = previous;
}

/// <summary>
/// Tracks the active session and notifies listeners when it opens, closes or switches to another
/// project.
/// </summary>
public interface ISessionService
{
    SessionInfo? Current { get; }

    event EventHandler<SessionChangedEventArgs>? Changed;
}
