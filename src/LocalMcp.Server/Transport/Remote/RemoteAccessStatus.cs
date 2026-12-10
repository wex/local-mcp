namespace LocalMcp.Server.Transport.Remote;

/// <summary>What the remote listener is doing.</summary>
public enum RemoteAccessState
{
    /// <summary>Remote access is turned off in the settings (the default), or was switched off.</summary>
    Off,

    /// <summary>Listening on the loopback addresses for the tunnel.</summary>
    Listening,

    /// <summary>Turned on, but the listener could not start (for example the port is in use).</summary>
    Failed,
}

/// <summary>The remote listener's state, for the Clients page and the tray. Thread-safe.</summary>
public sealed class RemoteAccessStatus
{
    private readonly Lock _lock = new();
    private Snapshot _value = new(RemoteAccessState.Off, null, null, "Remote access is off.", null);

    /// <summary>Raised after the state changes, on the thread that changed it.</summary>
    public event EventHandler? Changed;

    public RemoteAccessState State => Read().State;

    /// <summary>The public MCP endpoint (the tunnel's URL + <c>/mcp</c>) while listening, otherwise null.</summary>
    public string? PublicEndpointUrl => Read().PublicEndpointUrl;

    /// <summary>The loopback address the tunnel must point at while listening, e.g. <c>http://127.0.0.1:47822</c>; otherwise null.</summary>
    public string? LocalUrl => Read().LocalUrl;

    /// <summary>One sentence for the user.</summary>
    public string Message => Read().Message;

    /// <summary>
    /// When the lock after a burst of failed authentications ends, or null when not locked.
    /// Set when a lock starts; read <see cref="IsLocked"/> to know whether it still holds.
    /// </summary>
    public DateTimeOffset? LockedUntil => Read().LockedUntil;

    /// <summary>Whether the listener refuses every request now because of failed authentications.</summary>
    public bool IsLocked(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        return LockedUntil is { } until && time.GetUtcNow() < until;
    }

    internal void Set(RemoteAccessState state, string? publicEndpointUrl, string? localUrl, string message)
    {
        if (Update(v => v with { State = state, PublicEndpointUrl = publicEndpointUrl, LocalUrl = localUrl, Message = message }))
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    internal void SetLockedUntil(DateTimeOffset? lockedUntil)
    {
        if (Update(v => v with { LockedUntil = lockedUntil }))
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private Snapshot Read()
    {
        lock (_lock)
        {
            return _value;
        }
    }

    private bool Update(Func<Snapshot, Snapshot> change)
    {
        lock (_lock)
        {
            var next = change(_value);
            if (next == _value)
            {
                return false;
            }

            _value = next;
            return true;
        }
    }

    private sealed record Snapshot(RemoteAccessState State, string? PublicEndpointUrl, string? LocalUrl, string Message, DateTimeOffset? LockedUntil);
}
