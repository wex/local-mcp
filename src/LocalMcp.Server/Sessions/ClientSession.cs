using LocalMcp.Core.Contracts;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Sessions;

/// <summary>
/// One MCP session: one bridge connection on the pipe, or one Streamable HTTP session
/// (SPEC 4.1). Registered as a scoped
/// service; each connection gets its own DI scope, so tools receive the session of the
/// connection they are called on by declaring a <see cref="ClientSession"/> parameter, and
/// other components can keep per-session state in scoped services that are disposed when
/// the connection ends.
/// </summary>
public sealed class ClientSession
{
    private string _clientLabel = BridgeHandshake.UnknownClient;
    private volatile string? _clientName;
    private McpServer? _server;

    public ClientSession(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ConnectedAt = timeProvider.GetUtcNow();
    }

    /// <summary>Unique id of this session (32 hex digits).</summary>
    public string SessionId { get; } = Guid.NewGuid().ToString("N");

    public DateTimeOffset ConnectedAt { get; }

    /// <summary>
    /// The label the bridge sent in its handshake (<c>--client</c>), display only; or, for an
    /// HTTP session, the label of the client token that authenticated it.
    /// </summary>
    public string ClientLabel => _clientLabel;

    /// <summary>Whether <see cref="ClientLabel"/> comes from a verified client token (HTTP) rather than the bridge's own claim.</summary>
    public bool IsAuthenticated { get; private set; }

    /// <summary>How the session reached the app.</summary>
    public ClientOrigin Origin { get; private set; } = ClientOrigin.Pipe;

    /// <summary>
    /// The verified client the session belongs to: a client token's id (local HTTP or remote)
    /// or an OAuth client's id. Null for the pipe. A remote client's policy is keyed by it.
    /// </summary>
    public Guid? PrincipalId { get; private set; }

    /// <summary>The <c>clientInfo.name</c> the MCP client reported, once known; null before that.</summary>
    public string? ClientName => _clientName ?? _server?.ClientInfo?.Name;

    /// <summary>
    /// The name shown for this session in the activity log and approval prompts: the bridge
    /// label, or the MCP client name when the bridge sent no label.
    /// </summary>
    public string DisplayName =>
        _clientLabel == BridgeHandshake.UnknownClient && ClientName is { } name
            ? BridgeHandshake.SanitizeLabel(name)
            : _clientLabel;

    internal void Initialize(SessionIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        _clientLabel = BridgeHandshake.SanitizeLabel(identity.ClientLabel);
        IsAuthenticated = identity.PrincipalId is not null;
        Origin = identity.Origin;
        PrincipalId = identity.PrincipalId;
    }

    /// <summary>The session's server; its <c>clientInfo</c> is known once the client has initialized.</summary>
    internal void Attach(McpServer server) => _server = server;

    /// <summary>The session's server once attached (for tests).</summary>
    internal McpServer? Server => _server;

    /// <summary>Records the client's reported name the first time it is known.</summary>
    internal void ObserveClientInfo(Implementation? clientInfo)
    {
        if (_clientName is null && !string.IsNullOrWhiteSpace(clientInfo?.Name))
        {
            _clientName = clientInfo.Name;
        }
    }

    public override string ToString() => $"{DisplayName} ({SessionId})";
}
