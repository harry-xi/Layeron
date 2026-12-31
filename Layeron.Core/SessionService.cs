using Layeron.Contracts;

namespace Layeron.Core;

/// <summary>Minimal in-process session service: one active project, open/close/switch events.</summary>
public sealed class SessionService : ISessionService
{
    private readonly Lock _gate = new();
    private SessionInfo? _current;

    public SessionInfo? Current
    {
        get
        {
            lock (_gate)
                return _current;
        }
    }

    public event EventHandler<SessionChangedEventArgs>? Changed;

    public void Open(string projectPath) => Open(SessionInfo.FromPath(projectPath));

    public void Open(SessionInfo session)
    {
        ArgumentNullException.ThrowIfNull(session);

        SessionChangedEventArgs args;
        lock (_gate)
        {
            var previous = _current;
            _current = session;
            var kind = previous is null ? SessionChangeKind.Opened : SessionChangeKind.Switched;
            args = new SessionChangedEventArgs(kind, session, previous);
        }

        Changed?.Invoke(this, args);
    }

    public void Close()
    {
        SessionChangedEventArgs args;
        lock (_gate)
        {
            var previous = _current;
            if (previous is null)
                return;

            _current = null;
            args = new SessionChangedEventArgs(SessionChangeKind.Closed, null, previous);
        }

        Changed?.Invoke(this, args);
    }
}
