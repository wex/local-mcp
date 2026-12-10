namespace LocalMcp.Core.Contracts;

/// <summary>
/// Settings of the Streamable HTTP transport (SPEC 4.1): off by default, and when on it
/// listens on <c>127.0.0.1</c> and <c>[::1]</c> only, on <see cref="Port"/>.
/// </summary>
public sealed record HttpTransportOptions
{
    public const int DefaultPort = 47821;

    /// <summary>Lowest port the app accepts; below it are well-known ports.</summary>
    public const int MinPort = 1024;

    public const int MaxPort = 65535;

    /// <summary>Path of the MCP endpoint, e.g. <c>http://127.0.0.1:47821/mcp</c>.</summary>
    public const string EndpointPath = "/mcp";

    public static readonly TimeSpan MinIdleTimeout = TimeSpan.FromMinutes(1);

    public static readonly TimeSpan MaxIdleTimeout = TimeSpan.FromHours(24);

    /// <summary>Whether the app listens for HTTP clients at all. Off by default.</summary>
    public bool Enabled { get; init; }

    public int Port { get; init; } = DefaultPort;

    /// <summary>A session with no request for this long ends (its workspace goes with it).</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>The endpoint URL a client uses, on the IPv4 loopback address.</summary>
    public string EndpointUrl => $"http://127.0.0.1:{Port}{EndpointPath}";

    /// <summary>Problems with the values, one sentence each; empty when they are valid.</summary>
    public IReadOnlyList<string> Check()
    {
        var errors = new List<string>();
        if (Port is < MinPort or > MaxPort)
        {
            errors.Add($"The port must be between {MinPort} and {MaxPort}.");
        }

        if (IdleTimeout < MinIdleTimeout || IdleTimeout > MaxIdleTimeout)
        {
            errors.Add("The idle timeout must be between 1 minute and 24 hours.");
        }

        return errors;
    }
}

/// <summary>
/// The stored HTTP transport settings (Clients page). Implemented in Core/Clients on a JSON
/// file under <c>AppPaths.SettingsDirectory</c>.
/// </summary>
public interface IHttpTransportSettings
{
    /// <summary>The stored settings, or the defaults (off) when there are none or the file is unusable.</summary>
    HttpTransportOptions Current { get; }

    /// <summary>Why the stored file is not in use, or null. The file is then left unchanged.</summary>
    string? Problem { get; }

    /// <summary>Validates and stores; invalid values fail with <see cref="ErrorCode.Usage"/>.</summary>
    Task SaveAsync(HttpTransportOptions options, CancellationToken cancellationToken = default);

    /// <summary>Raised after a successful save.</summary>
    event EventHandler? Changed;
}

/// <summary>
/// A client token as the app shows it: never the token value itself, which exists only in
/// <see cref="NewClientToken"/> at creation.
/// </summary>
/// <param name="Id">Stable id; also the identity an HTTP session is bound to.</param>
/// <param name="Label">The client's name; it becomes the session's client label (SPEC 4.1, 7.3).</param>
/// <param name="CreatedAt">When the token was created.</param>
/// <param name="LastUsedAt">When a request last presented it (to the minute), or null.</param>
public sealed record ClientToken(Guid Id, string Label, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt);

/// <summary>
/// A token just created: <see cref="Value"/> is shown to the user once and never stored.
/// <see cref="ToString"/> leaves the value out.
/// </summary>
public sealed class NewClientToken
{
    public NewClientToken(ClientToken token, string value)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentException.ThrowIfNullOrEmpty(value);
        Token = token;
        Value = value;
    }

    public ClientToken Token { get; }

    /// <summary>The bearer token. Shown once; only a hash of it is kept.</summary>
    public string Value { get; }

    public override string ToString() => $"{Token} (value hidden)";
}

/// <summary>
/// Per-client bearer tokens for the HTTP transport, created and revoked on the Clients page.
/// Implemented in Core/Clients: only a hash of each token is kept, in a DPAPI-protected file
/// (current user) under <c>AppPaths.SettingsDirectory</c>; verification compares in constant
/// time. A token value never appears in messages, logs or <c>ToString()</c>.
/// </summary>
/// <remarks>Every member throws <see cref="PlatformNotSupportedException"/> off Windows.</remarks>
public interface IClientTokenStore
{
    /// <summary>All tokens, oldest first.</summary>
    Task<IReadOnlyList<ClientToken>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a token for <paramref name="label"/>. Fails with <see cref="ErrorCode.Usage"/>
    /// on an invalid label (<see cref="ClientTokenLabels.Check"/>) or one already in use.
    /// </summary>
    Task<NewClientToken> CreateAsync(string label, CancellationToken cancellationToken = default);

    /// <summary>Removes the token; requests presenting it are refused from then on. Unknown ids are ignored.</summary>
    Task RevokeAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the token <paramref name="presented"/> belongs to, or null. Records the use
    /// (<see cref="ClientToken.LastUsedAt"/>).
    /// </summary>
    Task<ClientToken?> VerifyAsync(string presented, CancellationToken cancellationToken = default);

    /// <summary>Raised after a token is created or revoked, and when a last-used time is saved.</summary>
    event EventHandler? Changed;
}

/// <summary>
/// Token labels: the client label rules of <see cref="BridgeHandshake"/> ([A-Za-z0-9._-], at
/// most 64 characters), checked instead of sanitised, so the label the user typed is the one
/// the activity log shows.
/// </summary>
public static class ClientTokenLabels
{
    /// <summary>Why <paramref name="label"/> is not valid, or null when it is.</summary>
    public static string? Check(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return "Enter a name for the client.";
        }

        if (label.Length > BridgeHandshake.MaxLabelLength)
        {
            return $"The name can have at most {BridgeHandshake.MaxLabelLength} characters.";
        }

        if (BridgeHandshake.SanitizeLabel(label) != label || label == BridgeHandshake.UnknownClient)
        {
            return "Use only letters A-Z, digits, '.', '_' and '-' in the name, for example vscode or my-agent.";
        }

        return null;
    }
}
