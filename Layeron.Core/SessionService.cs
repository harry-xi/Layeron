using Layeron.Contracts;

namespace Layeron.Core;

/// <summary>Minimal in-process session service: one active project, open/close/switch events.</summary>
public sealed class SessionService : ISessionService
{
    public SessionInfo? Current { get; private set; }

    public event EventHandler<SessionChangedEventArgs>? Changed;

    public void Open(string projectPath) => Open(SessionInfo.FromPath(projectPath));

    public void Open(SessionInfo session)
    {
        ArgumentNullException.ThrowIfNull(session);

        var previous = Current;
        Current = session;

        var kind = previous is null ? SessionChangeKind.Opened : SessionChangeKind.Switched;
        Changed?.Invoke(this, new SessionChangedEventArgs(kind, session, previous));
    }

    public void Close()
    {
        var previous = Current;
        if (previous is null)
            return;

        Current = null;
        Changed?.Invoke(this, new SessionChangedEventArgs(SessionChangeKind.Closed, null, previous));
    }
}
