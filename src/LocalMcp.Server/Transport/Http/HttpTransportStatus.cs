namespace LocalMcp.Server.Transport.Http;

/// <summary>What the HTTP listener is doing.</summary>
public enum HttpTransportState
{
    /// <summary>HTTP is turned off in the settings (the default).</summary>
    Off,

    /// <summary>Listening on the loopback addresses.</summary>
    Listening,

    /// <summary>Turned on, but the listener could not start (for example the port is in use).</summary>
    Failed,
}

/// <summary>The HTTP listener's state, for the Clients page. Thread-safe.</summary>
public sealed class HttpTransportStatus
{
    private readonly Lock _lock = new();
    private (HttpTransportState State, string? EndpointUrl, string Message) _value =
        (HttpTransportState.Off, null, "HTTP is off.");

    /// <summary>Raised after the state changes, on the thread that changed it.</summary>
    public event EventHandler? Changed;

    public HttpTransportState State
    {
        get
        {
            lock (_lock)
            {
                return _value.State;
            }
        }
    }

    /// <summary>The endpoint while listening, otherwise null.</summary>
    public string? EndpointUrl
    {
        get
        {
            lock (_lock)
            {
                return _value.EndpointUrl;
            }
        }
    }

    /// <summary>One sentence for the user.</summary>
    public string Message
    {
        get
        {
            lock (_lock)
            {
                return _value.Message;
            }
        }
    }

    internal void Set(HttpTransportState state, string? endpointUrl, string message)
    {
        lock (_lock)
        {
            if (_value == (state, endpointUrl, message))
            {
                return;
            }

            _value = (state, endpointUrl, message);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
