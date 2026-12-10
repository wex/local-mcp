using LocalMcp.Core.Localization;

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
            errors.Add(CoreText.Message("Settings.PortRange", MinPort, MaxPort));
        }

        if (IdleTimeout < MinIdleTimeout || IdleTimeout > MaxIdleTimeout)
        {
            errors.Add(CoreText.Message("Settings.IdleTimeoutRange"));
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
/// <param name="Kind">Which listener accepts it; tokens created before Wave 5 are local.</param>
public sealed record ClientToken(Guid Id, string Label, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt, ClientTokenKind Kind = ClientTokenKind.Local);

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

    /// <summary>
    /// Creates a token of <paramref name="kind"/>; otherwise like
    /// <see cref="CreateAsync(string, CancellationToken)"/> (which creates a local one). Labels
    /// are unique across both kinds.
    /// </summary>
    Task<NewClientToken> CreateAsync(string label, ClientTokenKind kind, CancellationToken cancellationToken = default);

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
            return CoreText.Message("Label.Empty");
        }

        if (label.Length > BridgeHandshake.MaxLabelLength)
        {
            return CoreText.Message("Label.TooLong", BridgeHandshake.MaxLabelLength);
        }

        if (BridgeHandshake.SanitizeLabel(label) != label || label == BridgeHandshake.UnknownClient)
        {
            return CoreText.Message("Label.BadCharacters");
        }

        return null;
    }
}

// ---------------------------------------------------------------------------------------
// Remote (cloud) clients, Wave 5 (docs/decisions/0001-cloud-clients.md).
// ---------------------------------------------------------------------------------------

/// <summary>How a session reached the app. Recorded in the activity log and shown in approval prompts.</summary>
public enum ClientOrigin
{
    /// <summary>The stdio bridge over the named pipe (SPEC 4.1).</summary>
    Pipe,

    /// <summary>Streamable HTTP on the local loopback port, with a local client token (WP 4A).</summary>
    Http,

    /// <summary>A cloud client through a tunnel to the remote listener (decision 0001).</summary>
    Remote,
}

/// <summary>Which listener a client token is for. Tokens never cross: each listener refuses the other kind.</summary>
public enum ClientTokenKind
{
    /// <summary>The local HTTP port (WP 4A).</summary>
    Local,

    /// <summary>The remote listener (decision 0001, phase 1).</summary>
    Remote,
}

/// <summary>
/// Settings of the remote listener (decision 0001, 4.3): a second loopback listener that a
/// tunnel the user runs points at. Off by default; never bound to anything but
/// <c>127.0.0.1</c> and <c>[::1]</c>.
/// </summary>
public sealed record RemoteAccessOptions
{
    public const int DefaultPort = 47822;

    /// <summary>Whether the remote listener runs. Turning it off is the kill switch: it stops the listener and ends every remote session.</summary>
    public bool Enabled { get; init; }

    public int Port { get; init; } = DefaultPort;

    /// <summary>
    /// The public HTTPS base URL the tunnel gives, e.g. <c>https://abc-47822.euw.devtunnels.ms</c>,
    /// without a path. Required to enable remote access: it is the allowed <c>Host</c> and the
    /// base of the OAuth <c>resource</c> and <c>issuer</c>.
    /// </summary>
    public string? PublicBaseUrl { get; init; }

    /// <summary>
    /// Extra <c>Host</c> values accepted on the remote listener, for tunnels that rewrite the
    /// header (e.g. <c>localhost:47822</c> for Dev Tunnels). Empty by default.
    /// </summary>
    public IReadOnlyList<string> AllowedHostRewrites { get; init; } = [];

    /// <summary>A remote client's app session ends after this long without a request.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(30);

    public const int DefaultMaxFailedAuth = 10;
    public const int MinMaxFailedAuth = 3;
    public const int MaxMaxFailedAuth = 1000;
    public static readonly TimeSpan DefaultFailedAuthWindow = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MinFailedAuthWindow = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MaxFailedAuthWindow = TimeSpan.FromHours(1);
    public static readonly TimeSpan DefaultLockDuration = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MinLockDuration = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxLockDuration = TimeSpan.FromHours(24);

    /// <summary>Most entries in <see cref="ExtraRedirectHosts"/>.</summary>
    public const int MaxExtraRedirectHosts = 20;

    /// <summary>
    /// The failed-authentication lockout (decision 0001, 4.3; PLAN 7e): this many wrong
    /// credentials within <see cref="FailedAuthWindow"/> lock the whole remote listener for
    /// <see cref="LockDuration"/>.
    /// </summary>
    public int MaxFailedAuth { get; init; } = DefaultMaxFailedAuth;

    /// <summary>See <see cref="MaxFailedAuth"/>.</summary>
    public TimeSpan FailedAuthWindow { get; init; } = DefaultFailedAuthWindow;

    /// <summary>See <see cref="MaxFailedAuth"/>.</summary>
    public TimeSpan LockDuration { get; init; } = DefaultLockDuration;

    /// <summary>
    /// Hosts the OAuth server also sends authorization codes to, besides the built-in ones
    /// (chatgpt.com, claude.ai, claude.com): Microsoft's hosts the user turned on, and the
    /// user's own (PLAN 7e). Exact DNS host names in lower case, without scheme, port or
    /// path; no IP addresses, <c>localhost</c> or wildcards. Empty by default.
    /// </summary>
    public IReadOnlyList<string> ExtraRedirectHosts { get; init; } = [];

    /// <summary>Problems with the values, one sentence each; empty when they are valid.</summary>
    public IReadOnlyList<string> Check()
    {
        var errors = new List<string>();
        if (Port is < HttpTransportOptions.MinPort or > HttpTransportOptions.MaxPort)
        {
            errors.Add(CoreText.Message("Settings.PortRange", HttpTransportOptions.MinPort, HttpTransportOptions.MaxPort));
        }

        if (MaxFailedAuth is < MinMaxFailedAuth or > MaxMaxFailedAuth)
        {
            errors.Add(CoreText.Message("Remote.MaxFailedAuthRange", MinMaxFailedAuth, MaxMaxFailedAuth));
        }

        if (FailedAuthWindow < MinFailedAuthWindow || FailedAuthWindow > MaxFailedAuthWindow)
        {
            errors.Add(CoreText.Message("Remote.FailedAuthWindowRange"));
        }

        if (LockDuration < MinLockDuration || LockDuration > MaxLockDuration)
        {
            errors.Add(CoreText.Message("Remote.LockDurationRange"));
        }

        if (ExtraRedirectHosts is null)
        {
            errors.Add(CoreText.Message("Remote.RedirectHostsMissing"));
        }
        else
        {
            if (ExtraRedirectHosts.Count > MaxExtraRedirectHosts)
            {
                errors.Add(CoreText.Message("Remote.TooManyRedirectHosts", MaxExtraRedirectHosts));
            }

            foreach (var host in ExtraRedirectHosts)
            {
                if (!IsRedirectHostName(host))
                {
                    errors.Add(CoreText.Message("Remote.BadRedirectHost", host));
                }
            }

            if (ExtraRedirectHosts.Where(IsRedirectHostName).Distinct(StringComparer.Ordinal).Count() != ExtraRedirectHosts.Count(IsRedirectHostName))
            {
                errors.Add(CoreText.Message("Remote.DuplicateRedirectHost"));
            }
        }

        if (IdleTimeout < HttpTransportOptions.MinIdleTimeout || IdleTimeout > HttpTransportOptions.MaxIdleTimeout)
        {
            errors.Add(CoreText.Message("Settings.IdleTimeoutRange"));
        }

        if (PublicBaseUrl is not null
            && (!Uri.TryCreate(PublicBaseUrl, UriKind.Absolute, out var url)
                || url.Scheme != Uri.UriSchemeHttps
                || url.AbsolutePath != "/"
                || !string.IsNullOrEmpty(url.Query)
                || !string.IsNullOrEmpty(url.Fragment)
                || !string.IsNullOrEmpty(url.UserInfo)))
        {
            errors.Add(CoreText.Message("Remote.PublicUrlInvalid"));
        }

        if (Enabled && PublicBaseUrl is null)
        {
            errors.Add(CoreText.Message("Remote.PublicUrlRequired"));
        }

        return errors;
    }

    /// <summary>
    /// Whether <paramref name="host"/> may be an extra redirect host: a lower-case DNS name with
    /// at least two labels, not an IP address, not <c>localhost</c> or under <c>.localhost</c>,
    /// no wildcard, port, scheme or path, at most 253 characters.
    /// </summary>
    public static bool IsRedirectHostName(string? host) =>
        host is { Length: > 0 and <= 253 }
        && string.Equals(host, host.ToLowerInvariant(), StringComparison.Ordinal)
        && host.Contains('.', StringComparison.Ordinal)
        && !host.EndsWith('.')
        && Uri.CheckHostName(host) == UriHostNameType.Dns
        && !host.EndsWith(".localhost", StringComparison.Ordinal)
        && host.Split('.').All(label => label.Length is > 0 and <= 63 && label.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-') && label[0] != '-' && label[^1] != '-')
        && !host.Split('.')[^1].All(char.IsAsciiDigit);
}

/// <summary>The stored remote access settings (Clients page). Implemented in Core/Clients like <see cref="IHttpTransportSettings"/>.</summary>
public interface IRemoteAccessSettings
{
    /// <summary>The stored settings, or the defaults (off) when there are none or the file is unusable.</summary>
    RemoteAccessOptions Current { get; }

    /// <summary>Why the stored file is not in use, or null. The file is then left unchanged.</summary>
    string? Problem { get; }

    /// <summary>Validates and stores; invalid values fail with <see cref="ErrorCode.Usage"/>.</summary>
    Task SaveAsync(RemoteAccessOptions options, CancellationToken cancellationToken = default);

    /// <summary>Raised after a successful save.</summary>
    event EventHandler? Changed;
}

/// <summary>
/// What one remote client may do (decision 0001, 4.6). Local clients (pipe, local HTTP) are
/// not restricted by a policy. A remote client without a stored policy gets <see cref="RemoteDefault"/>.
/// </summary>
public sealed record ClientPolicy
{
    /// <summary>Nothing allowed: no profiles, no writes, no shared folders.</summary>
    public static ClientPolicy RemoteDefault { get; } = new();

    /// <summary>
    /// Profiles the client may see and use, by name (case-insensitive). Others are hidden from
    /// <c>list_profiles</c> and refused as unknown, so their existence is not revealed.
    /// </summary>
    public IReadOnlyList<string> AllowedProfiles { get; init; } = [];

    /// <summary>
    /// API sources the client may see and use, by name (case-insensitive; PLAN 7g). None by
    /// default. Others are hidden from <c>list_apis</c> and refused as unknown.
    /// </summary>
    public IReadOnlyList<string> AllowedApis { get; init; } = [];

    /// <summary>
    /// Whether the client may write (<c>db_exec</c>, writing scripts). Not offered for remote
    /// clients in v1 (decision 0001, 6.3); kept so the policy file need not change later.
    /// </summary>
    public bool AllowWrites { get; init; }

    /// <summary>Whether the client may read shared folders (list, import, open a DuckDB file). Per-client opt-in (decision 0001, 6.4).</summary>
    public bool ReadSharedFolders { get; init; }

    /// <summary>Lower result caps than the profile's, or null to keep the profile's. The stricter value wins.</summary>
    public int? MaxRows { get; init; }

    /// <inheritdoc cref="MaxRows"/>
    public long? MaxBytes { get; init; }

    /// <summary>Per-call time cap; remote calls must finish inside the vendor and tunnel timeouts. The stricter value wins.</summary>
    public TimeSpan? Timeout { get; init; } = TimeSpan.FromSeconds(25);

    /// <summary>Whether <paramref name="profile"/> is on <see cref="AllowedProfiles"/>.</summary>
    public bool AllowsProfile(string profile) =>
        AllowedProfiles.Any(p => string.Equals(p, profile, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether <paramref name="api"/> is on <see cref="AllowedApis"/>.</summary>
    public bool AllowsApi(string api) =>
        AllowedApis.Any(p => string.Equals(p, api, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Policies of remote clients, keyed by the principal id (a remote token's id or an OAuth
/// client's id). Stored as JSON under <c>AppPaths.SettingsDirectory</c>.
/// </summary>
public interface IClientPolicyStore
{
    /// <summary>The policy of <paramref name="principalId"/>, or <see cref="ClientPolicy.RemoteDefault"/>.</summary>
    ClientPolicy Get(Guid principalId);

    /// <summary>
    /// Why the stored file is not in use, or null. Every remote client then gets
    /// <see cref="ClientPolicy.RemoteDefault"/> and the file is left unchanged.
    /// </summary>
    string? Problem { get; }

    Task SaveAsync(Guid principalId, ClientPolicy policy, CancellationToken cancellationToken = default);

    /// <summary>Removes the policy (when its token or OAuth client is revoked). Unknown ids are ignored.</summary>
    Task RemoveAsync(Guid principalId, CancellationToken cancellationToken = default);

    /// <summary>Raised after a policy is saved or removed. Policies apply to running sessions at their next call.</summary>
    event EventHandler? Changed;
}

/// <summary>
/// A cloud client the user connected through OAuth (decision 0001, 4.4 phase 2), as the app
/// shows it. Its <see cref="Id"/> is the principal id its policy and app session are keyed by.
/// </summary>
/// <param name="Id">Principal id.</param>
/// <param name="Label">The name the user gave it at consent; the activity log shows it.</param>
/// <param name="ClientName">The name the client registered with (CIMD or DCR), display only.</param>
/// <param name="RedirectHost">The host of its redirect URI, e.g. <c>chatgpt.com</c>.</param>
/// <param name="CreatedAt">When the user approved it.</param>
/// <param name="LastUsedAt">When it last presented an access token (to the minute), or null.</param>
public sealed record OAuthClient(Guid Id, string Label, string ClientName, string RedirectHost, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt);

/// <summary>
/// The OAuth clients the user approved, for the Clients page. Implemented by the built-in
/// authorization server (WP 5C), which keeps grants and refresh tokens DPAPI-protected.
/// </summary>
public interface IOAuthClientStore
{
    Task<IReadOnlyList<OAuthClient>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>Revokes every grant and token of the client and ends its session. Unknown ids are ignored.</summary>
    Task RevokeAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Raised after a client is approved or revoked, and when a last-used time is saved.</summary>
    event EventHandler? Changed;
}

/// <summary>
/// The pairing window (decision 0001, 4.4): OAuth authorization is possible only while the
/// user has opened it on the Clients page. Opening is the user's act; the window closes by
/// itself after its duration, and after one successful consent.
/// </summary>
public interface IPairingWindow
{
    /// <summary>Default and longest duration.</summary>
    public static readonly TimeSpan DefaultDuration = TimeSpan.FromMinutes(10);

    bool IsOpen { get; }

    /// <summary>When the open window closes, or null when closed.</summary>
    DateTimeOffset? ClosesAt { get; }

    /// <summary>Opens (or extends) the window for <paramref name="duration"/>, at most <see cref="DefaultDuration"/>.</summary>
    void Open(TimeSpan duration);

    void Close();

    /// <summary>Raised when the window opens or closes.</summary>
    event EventHandler? Changed;
}

/// <summary>What the user is asked when a cloud client wants to connect (decision 0001, 4.4).</summary>
/// <param name="ClientName">The name the client registered with; not verified.</param>
/// <param name="ClientId">The OAuth client id (for CIMD, the metadata document URL).</param>
/// <param name="RedirectHost">The host the authorization code goes to.</param>
/// <param name="Code">A short code the browser page also shows, so the user can match the two.</param>
public sealed record ConsentRequest(string ClientName, string ClientId, string RedirectHost, string Code);

/// <summary>The user's answer; <see cref="Label"/> and <see cref="Policy"/> are set when approved.</summary>
public sealed record ConsentDecision(bool Approved, string? Label, ClientPolicy? Policy)
{
    public static ConsentDecision Denied { get; } = new(false, null, null);
}

/// <summary>
/// Asks the user on the desktop whether a cloud client may connect, and with which name and
/// policy (UI side: WP 5D). Cancellation closes the dialog and throws <see cref="OperationCanceledException"/>.
/// </summary>
public interface IConsentService
{
    Task<ConsentDecision> RequestAsync(ConsentRequest request, CancellationToken cancellationToken);
}
