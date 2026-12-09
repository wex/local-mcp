using LocalMcp.Core.Contracts;

namespace LocalMcp.Server.Transport;

/// <summary>Settings of the named pipe listener. Register an instance before the service modules run to override them (tests use a unique pipe name).</summary>
public sealed record PipeServerOptions
{
    /// <summary>Pipe name without the <c>\\.\pipe\</c> prefix. Defaults to <see cref="WellKnownNames.PipeNameForCurrentUser"/>.</summary>
    public string PipeName { get; init; } = WellKnownNames.PipeNameForCurrentUser();

    /// <summary>How long a new connection may take to send the bridge handshake line.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(10);
}
