namespace LocalMcp.Core.Contracts;

// ---------------------------------------------------------------------------------------
// Tunnel automation, Wave 6 (docs/decisions/0002-tunnel-automation.md, WP 6A). The app runs,
// but never ships, a tunnel agent the user installed or allowed it to download, so a cloud
// client reaches the remote listener through a fixed public URL.
// ---------------------------------------------------------------------------------------

/// <summary>Who provides the tunnel in front of the remote listener.</summary>
public enum TunnelProvider
{
    /// <summary>The user runs a tunnel by hand and enters its URL (decision 0001, 4.2). The default.</summary>
    Manual,

    /// <summary>The app runs the ngrok agent the user installed (its assigned dev domain or a configured one).</summary>
    Ngrok,

    /// <summary>The app runs cloudflared for a named tunnel on the user's own domain, set up through the Cloudflare API.</summary>
    Cloudflare,
}

/// <summary>
/// A Cloudflare named tunnel the app created (or found) through the API: what it needs to run
/// it and to show it. The run token is a secret and is kept in <see cref="ITunnelSecrets"/>.
/// </summary>
/// <param name="AccountId">The Cloudflare account that owns the tunnel.</param>
/// <param name="ZoneId">The DNS zone of <paramref name="Hostname"/>.</param>
/// <param name="Hostname">The public host name, e.g. <c>mcp.example.com</c>.</param>
/// <param name="TunnelId">The tunnel's id (a UUID).</param>
/// <param name="TunnelName">The tunnel's name in the Cloudflare dashboard.</param>
/// <param name="Port">The remote listener port the tunnel's route points at; when remote access moves to another port the tunnel must be set up again.</param>
public sealed record CloudflareTunnelConfig(string AccountId, string ZoneId, string Hostname, string TunnelId, string TunnelName, int Port)
{
    /// <summary>The public base URL the tunnel gives: <c>https://</c> and the host name.</summary>
    public string PublicBaseUrl => "https://" + Hostname;
}

/// <summary>The tunnel settings (Clients page, tunnel panel). No secrets: those are in <see cref="ITunnelSecrets"/>.</summary>
public sealed record TunnelOptions
{
    public TunnelProvider Provider { get; init; } = TunnelProvider.Manual;

    /// <summary>Whether the agent starts by itself when remote access is on (at app start and when it is turned on).</summary>
    public bool StartWithRemoteAccess { get; init; } = true;

    /// <summary>Full path of <c>ngrok.exe</c> chosen by the user, or null to look in PATH and the winget links folder.</summary>
    public string? NgrokPath { get; init; }

    /// <summary>
    /// The ngrok domain to ask for, e.g. <c>example.ngrok-free.app</c>, or null to take the
    /// account's assigned dev domain.
    /// </summary>
    public string? NgrokDomain { get; init; }

    /// <summary>Full path of <c>cloudflared.exe</c> chosen by the user, or null to use the downloaded copy, PATH or winget.</summary>
    public string? CloudflaredPath { get; init; }

    /// <summary>The Cloudflare tunnel set up through the API, or null before setup.</summary>
    public CloudflareTunnelConfig? Cloudflare { get; init; }

    /// <summary>Problems with the values, one sentence each; empty when they are valid.</summary>
    public IReadOnlyList<string> Check()
    {
        var errors = new List<string>();
        if (!Enum.IsDefined(Provider))
        {
            errors.Add("The tunnel provider is not known.");
        }

        CheckPath(NgrokPath, "ngrok.exe", errors);
        CheckPath(CloudflaredPath, "cloudflared.exe", errors);
        if (NgrokDomain is not null && !TunnelHostNames.IsValid(NgrokDomain))
        {
            errors.Add("The ngrok domain must be a host name such as example.ngrok-free.app, without https:// or a path.");
        }

        if (Cloudflare is { } cf)
        {
            if (!TunnelHostNames.IsValid(cf.Hostname))
            {
                errors.Add("The Cloudflare host name must be a host name such as mcp.example.com.");
            }

            if (string.IsNullOrWhiteSpace(cf.AccountId) || string.IsNullOrWhiteSpace(cf.ZoneId)
                || string.IsNullOrWhiteSpace(cf.TunnelId) || string.IsNullOrWhiteSpace(cf.TunnelName))
            {
                errors.Add("The Cloudflare tunnel settings are incomplete; set the tunnel up again.");
            }

            if (cf.Port is < HttpTransportOptions.MinPort or > HttpTransportOptions.MaxPort)
            {
                errors.Add($"The Cloudflare tunnel's port must be between {HttpTransportOptions.MinPort} and {HttpTransportOptions.MaxPort}.");
            }
        }

        return errors;
    }

    private static void CheckPath(string? path, string what, List<string> errors)
    {
        if (path is not null
            && (!Path.IsPathFullyQualified(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
        {
            errors.Add($"The path of {what} must be a full path to an .exe file.");
        }
    }
}

/// <summary>Host name rules shared by the tunnel settings and setup.</summary>
public static class TunnelHostNames
{
    /// <summary>
    /// Whether <paramref name="host"/> is a DNS host name with at least two labels: letters,
    /// digits and hyphens, no wildcard, no scheme, port or path; at most 253 characters.
    /// </summary>
    public static bool IsValid(string? host)
    {
        if (string.IsNullOrEmpty(host) || host.Length > 253 || host.EndsWith('.'))
        {
            return false;
        }

        var labels = host.Split('.');
        return labels.Length >= 2 && labels.All(l =>
            l.Length is > 0 and <= 63
            && l[0] != '-' && l[^1] != '-'
            && l.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-'));
    }
}

/// <summary>The stored tunnel settings: a JSON file under <c>AppPaths.SettingsDirectory</c>, like <see cref="IRemoteAccessSettings"/>.</summary>
public interface ITunnelSettings
{
    /// <summary>The stored settings, or the defaults (manual) when there are none or the file is unusable.</summary>
    TunnelOptions Current { get; }

    /// <summary>Why the stored file is not in use, or null. The file is then left unchanged.</summary>
    string? Problem { get; }

    /// <summary>Validates and stores; invalid values fail with <see cref="ErrorCode.Usage"/>.</summary>
    Task SaveAsync(TunnelOptions options, CancellationToken cancellationToken = default);

    /// <summary>Raised after a successful save.</summary>
    event EventHandler? Changed;
}

/// <summary>The secrets a tunnel agent runs with.</summary>
public enum TunnelSecretKind
{
    /// <summary>The ngrok authtoken (dashboard, "Your Authtoken"); passed as <c>NGROK_AUTHTOKEN</c>.</summary>
    NgrokAuthtoken,

    /// <summary>The run token of the Cloudflare tunnel; passed as <c>TUNNEL_TOKEN</c>. The API token is never kept.</summary>
    CloudflareRunToken,
}

/// <summary>
/// Tunnel secrets, DPAPI-protected (current user) under <c>AppPaths.SettingsDirectory</c>. A
/// value never appears in messages, logs, <c>ToString()</c>, files in clear or a command line.
/// </summary>
/// <remarks>Every member throws <see cref="PlatformNotSupportedException"/> off Windows.</remarks>
public interface ITunnelSecrets
{
    Task<bool> HasAsync(TunnelSecretKind kind, CancellationToken cancellationToken = default);

    /// <summary>The secret, or null when none is stored. Fails with <see cref="ErrorCode.ConnectionFailed"/> when it cannot be decrypted.</summary>
    Task<string?> GetAsync(TunnelSecretKind kind, CancellationToken cancellationToken = default);

    /// <summary>Stores the secret (trimmed); an empty value fails with <see cref="ErrorCode.Usage"/>.</summary>
    Task SetAsync(TunnelSecretKind kind, string value, CancellationToken cancellationToken = default);

    /// <summary>Removes the secret ("sign out"). Removing a missing one does nothing.</summary>
    Task RemoveAsync(TunnelSecretKind kind, CancellationToken cancellationToken = default);

    /// <summary>Raised after a secret is set or removed.</summary>
    event EventHandler? Changed;
}

/// <summary>What the tunnel is doing (decision 0002, 4: status on the Clients page and in the tray).</summary>
public enum TunnelState
{
    /// <summary>The provider is <see cref="TunnelProvider.Manual"/>: the app runs no agent.</summary>
    Manual,

    /// <summary>The agent program was not found.</summary>
    NotInstalled,

    /// <summary>No token is stored (ngrok authtoken; Cloudflare tunnel not set up).</summary>
    NotSignedIn,

    /// <summary>Ready, but not running (stopped by the user, by the kill switch, or remote access is off).</summary>
    Stopped,

    /// <summary>Wanted, waiting for the remote listener to listen (remote listener first, then the agent).</summary>
    WaitingForListener,

    /// <summary>The agent is starting or restarting.</summary>
    Starting,

    /// <summary>The agent reports the public URL and it is the stored one.</summary>
    Online,

    /// <summary>The agent reports a URL different from the stored one; the user decides. Nothing switches by itself.</summary>
    UrlChanged,

    /// <summary>The agent cannot run; see <see cref="TunnelStatus.Problem"/>.</summary>
    Error,
}

/// <summary>Why the tunnel is in <see cref="TunnelState.Error"/> (or restarting).</summary>
public enum TunnelProblem
{
    None,

    /// <summary>The provider refused the token.</summary>
    BadToken,

    /// <summary>The account's quota or plan limit was reached.</summary>
    Quota,

    /// <summary>The URL (or the account's one agent session) is in use elsewhere.</summary>
    UrlInUse,

    /// <summary>The configured domain is not the account's or needs another plan.</summary>
    DomainNotAllowed,

    /// <summary>The agent binary's Authenticode signature is missing, invalid or from another signer.</summary>
    SignatureFailed,

    /// <summary>The agent exited or failed for another reason; it is restarted with a back-off.</summary>
    AgentFailed,

    /// <summary>The remote listener could not start (port in use), so the agent is not started.</summary>
    ListenerFailed,

    /// <summary>The Cloudflare tunnel routes to another port than the remote listener's; it must be set up again.</summary>
    SetupOutdated,
}

/// <summary>A snapshot of the tunnel for the UI and the tray.</summary>
/// <param name="State">What the tunnel is doing.</param>
/// <param name="Provider">The configured provider.</param>
public sealed record TunnelStatus(TunnelState State, TunnelProvider Provider)
{
    public static TunnelStatus Initial { get; } = new(TunnelState.Manual, TunnelProvider.Manual);

    /// <summary>The URL the agent reports (or the configured one for Cloudflare), or null.</summary>
    public string? PublicUrl { get; init; }

    /// <summary>Since when the tunnel is <see cref="TunnelState.Online"/>.</summary>
    public DateTimeOffset? OnlineSince { get; init; }

    /// <summary>The stored public URL, when it differs from <see cref="PublicUrl"/> (<see cref="TunnelState.UrlChanged"/>).</summary>
    public string? StoredUrl { get; init; }

    public TunnelProblem Problem { get; init; }

    /// <summary>English detail for the user (the agent's own error, a path), never a secret; may be null.</summary>
    public string? Detail { get; init; }

    /// <summary>When the next restart attempt happens, while restarting after a failure.</summary>
    public DateTimeOffset? RetryAt { get; init; }

    /// <summary>The agent program in use, when found.</summary>
    public string? AgentPath { get; init; }
}

/// <summary>
/// Runs the tunnel agent (WP 6A): only while the app runs, and only while remote access is on
/// (or briefly, at the user's request, to learn the public URL before remote access is turned
/// on); after the remote listener listens; stopped by the kill switch. The public URL it reports
/// is stored as <see cref="RemoteAccessOptions.PublicBaseUrl"/> when none is stored; a different
/// URL is never taken silently (<see cref="TunnelState.UrlChanged"/>).
/// </summary>
public interface ITunnelService
{
    TunnelStatus Status { get; }

    /// <summary>Raised after <see cref="Status"/> changes, on any thread.</summary>
    event EventHandler? StatusChanged;

    /// <summary>The user's Start: runs the agent while remote access is on; with remote access off, only learns the public URL.</summary>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>The user's Stop: stops the agent until Start (or the next time remote access is turned on with auto-start).</summary>
    Task StopAsync(CancellationToken cancellationToken = default);

    /// <summary>In <see cref="TunnelState.UrlChanged"/>: stores the new URL as the public URL (connected OAuth clients must reconnect).</summary>
    Task AcceptReportedUrlAsync(CancellationToken cancellationToken = default);

    /// <summary>In <see cref="TunnelState.UrlChanged"/>: keeps the stored URL and stops the agent.</summary>
    Task KeepStoredUrlAsync(CancellationToken cancellationToken = default);

    /// <summary>Re-reads whether the agent is installed and signed in (after an install or sign-in).</summary>
    Task RefreshAsync(CancellationToken cancellationToken = default);

    /// <summary>Starts following the settings and remote access; called once by the host at start-up.</summary>
    Task AttachAsync(CancellationToken cancellationToken = default);

    /// <summary>Stops the agent and stops following; called by the host at shut-down.</summary>
    Task DetachAsync(CancellationToken cancellationToken = default);
}

/// <summary>The remote listener as the tunnel sees it; implemented by the server over its remote access status.</summary>
public interface IRemoteListenerState
{
    /// <summary>Whether the remote listener listens now.</summary>
    bool IsListening { get; }

    /// <summary>Whether remote access is on but the listener could not start (port in use).</summary>
    bool HasFailed { get; }

    /// <summary>Raised after either value changes, on any thread.</summary>
    event EventHandler? Changed;
}

/// <summary>Where a tunnel agent program is and whether its signature is acceptable.</summary>
/// <param name="Provider">The provider the agent belongs to.</param>
/// <param name="Path">The program found, or null.</param>
/// <param name="Signer">The verified signer, when the signature is valid and pinned.</param>
/// <param name="Problem">Why the program cannot be used (not found, signature), or null.</param>
public sealed record TunnelAgentInfo(TunnelProvider Provider, string? Path, string? Signer, string? Problem)
{
    public bool IsUsable => Path is not null && Problem is null;
}

/// <summary>Setting a tunnel up: finding or installing the agent and creating the Cloudflare tunnel. Each is the user's act.</summary>
public interface ITunnelSetup
{
    /// <summary>Finds the provider's agent and checks its Authenticode signature and signer.</summary>
    TunnelAgentInfo FindAgent(TunnelProvider provider);

    /// <summary>
    /// Runs <c>winget install --id Ngrok.Ngrok -e</c> in a visible console window and returns
    /// winget's exit code when the window closes. Only on the user's click.
    /// </summary>
    Task<int> InstallNgrokAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads cloudflared from its GitHub releases into the app's data folder, checks the
    /// published SHA-256 (when there is one) and the Authenticode signer, and returns its path.
    /// Only on the user's click.
    /// </summary>
    Task<string> DownloadCloudflaredAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// With <paramref name="apiToken"/> (Cloudflare Tunnel Edit + DNS Edit, plus Zone Read),
    /// creates or reuses the app's named tunnel, routes <c>https://hostname</c> to the remote
    /// port, adds the DNS record, stores the run token and the settings, and forgets the API
    /// token. Fails with <see cref="ErrorCode.Usage"/> on a bad host name, or
    /// <see cref="ErrorCode.ConnectionFailed"/> with Cloudflare's reason.
    /// </summary>
    Task<CloudflareTunnelConfig> SetUpCloudflareAsync(string apiToken, string hostname, CancellationToken cancellationToken = default);
}
