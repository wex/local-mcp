using System.Collections.Concurrent;

namespace LocalMcp.Server.Sessions;

/// <summary>The sessions currently connected, for display in the app. Thread-safe.</summary>
public sealed class SessionRegistry
{
    private readonly ConcurrentDictionary<string, ClientSession> _sessions = new(StringComparer.Ordinal);

    /// <summary>Raised after a session connects or disconnects, on the connection's thread.</summary>
    public event EventHandler? Changed;

    /// <summary>Connected sessions, oldest first.</summary>
    public IReadOnlyList<ClientSession> Current =>
        _sessions.Values.OrderBy(s => s.ConnectedAt).ThenBy(s => s.SessionId, StringComparer.Ordinal).ToList();

    internal void Add(ClientSession session)
    {
        _sessions[session.SessionId] = session;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal void Remove(ClientSession session)
    {
        if (_sessions.TryRemove(session.SessionId, out _))
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
