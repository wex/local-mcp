using LocalMcp.Core.Contracts;

namespace LocalMcp.Server.Sessions;

/// <summary>
/// Who a session belongs to, known before its server starts: the transport fills it from the
/// bridge handshake (pipe) or from the verified credential (HTTP, remote).
/// </summary>
/// <param name="ClientLabel">The bridge's self-declared label, or the label of the verified client.</param>
/// <param name="Origin">How the session reached the app.</param>
/// <param name="PrincipalId">The verified client (token or OAuth client id); null for the pipe, whose label is only a claim.</param>
public sealed record SessionIdentity(string ClientLabel, ClientOrigin Origin, Guid? PrincipalId)
{
    /// <summary>A pipe session with the bridge's label.</summary>
    public static SessionIdentity Pipe(string clientLabel) => new(clientLabel, ClientOrigin.Pipe, null);
}
