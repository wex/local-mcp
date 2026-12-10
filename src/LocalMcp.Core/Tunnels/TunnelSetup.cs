using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Tunnels;

/// <summary>Runs a command the user can watch, in its own console window. Behind an interface for tests.</summary>
internal interface IVisibleCommandRunner
{
    /// <summary>Runs <paramref name="fileName"/> visibly and returns its exit code when it ends.</summary>
    Task<int> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken);
}

/// <summary>Starts a console program in a new, visible console window (the app has none of its own).</summary>
internal sealed class ConsoleCommandRunner : IVisibleCommandRunner
{
    public async Task<int> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(fileName) { UseShellExecute = false, CreateNoWindow = false };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(info) ?? throw new LocalMcpException(ErrorCode.Internal, $"{fileName} could not be started.");
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (Win32Exception ex)
        {
            throw new LocalMcpException(ErrorCode.Internal, $"{fileName} could not be started: {ex.Message}", ex);
        }
    }
}

/// <summary><see cref="ITunnelSetup"/>: finding and installing agents, and creating the Cloudflare tunnel.</summary>
internal sealed class TunnelSetup(
    ITunnelSettings settings,
    ITunnelSecrets secrets,
    IRemoteAccessSettings remote,
    IEnumerable<ITunnelProvider> providers,
    IAuthenticodeVerifier verifier,
    IVisibleCommandRunner runner,
    CloudflareApi cloudflare,
    CloudflaredDownloader downloader) : ITunnelSetup
{
    /// <summary>The winget package of the ngrok agent (winget-pkgs manifest <c>Ngrok.Ngrok</c>).</summary>
    public const string NgrokPackageId = "Ngrok.Ngrok";

    /// <summary>
    /// <c>winget install --id Ngrok.Ngrok -e</c>, plus <c>--wait</c> so the window stays open
    /// until the user has read it. winget asks its own questions (source agreements) there.
    /// </summary>
    public static readonly IReadOnlyList<string> WingetArguments = ["install", "--id", NgrokPackageId, "-e", "--wait"];

    public TunnelAgentInfo FindAgent(TunnelProvider provider)
    {
        if (Provider(provider) is not { } p)
        {
            return new TunnelAgentInfo(provider, null, null, null);
        }

        var path = p.Locate(settings.Current);
        if (path is null)
        {
            return new TunnelAgentInfo(provider, null, null, $"{p.ProgramName} was not found.");
        }

        var check = verifier.Verify(path, p.Signer);
        return new TunnelAgentInfo(provider, path, check.IsTrusted ? check.Signer : null, check.Problem);
    }

    public Task<int> InstallNgrokAsync(CancellationToken cancellationToken = default)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var alias = Path.Combine(local, "Microsoft", "WindowsApps", "winget.exe");
        return runner.RunAsync(File.Exists(alias) ? alias : "winget.exe", WingetArguments, cancellationToken);
    }

    public Task<string> DownloadCloudflaredAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
        downloader.DownloadAsync(progress, cancellationToken);

    public async Task<CloudflareTunnelConfig> SetUpCloudflareAsync(string apiToken, string hostname, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(apiToken);
        ArgumentNullException.ThrowIfNull(hostname);
        hostname = hostname.Trim().TrimEnd('.').ToLowerInvariant();
        apiToken = apiToken.Trim();
        if (!TunnelHostNames.IsValid(hostname))
        {
            throw new LocalMcpException(ErrorCode.Usage, "Enter a host name on your Cloudflare domain, for example mcp.example.com.");
        }

        if (apiToken.Length == 0 || apiToken.Any(char.IsControl) || apiToken.Contains(' ', StringComparison.Ordinal))
        {
            throw new LocalMcpException(ErrorCode.Usage, "Paste the Cloudflare API token first.");
        }

        var port = remote.Current.Port;
        var (zoneId, accountId, _) = await cloudflare.FindZoneAsync(apiToken, hostname, cancellationToken).ConfigureAwait(false);
        var name = TunnelName();
        var tunnelId = await cloudflare.FindTunnelAsync(apiToken, accountId, name, cancellationToken).ConfigureAwait(false)
            ?? await cloudflare.CreateTunnelAsync(apiToken, accountId, name, cancellationToken).ConfigureAwait(false);
        await cloudflare.ConfigureIngressAsync(apiToken, accountId, tunnelId, hostname, port, cancellationToken).ConfigureAwait(false);
        await cloudflare.EnsureDnsAsync(apiToken, zoneId, hostname, tunnelId, cancellationToken).ConfigureAwait(false);
        var runToken = await cloudflare.GetTunnelTokenAsync(apiToken, accountId, tunnelId, cancellationToken).ConfigureAwait(false);

        // Only the run token is kept; the API token goes out of scope here.
        await secrets.SetAsync(TunnelSecretKind.CloudflareRunToken, runToken, cancellationToken).ConfigureAwait(false);
        var config = new CloudflareTunnelConfig(accountId, zoneId, hostname, tunnelId, name, port);
        await settings.SaveAsync(settings.Current with { Provider = TunnelProvider.Cloudflare, Cloudflare = config }, cancellationToken).ConfigureAwait(false);
        return config;
    }

    /// <summary><c>local-mcp-</c> and the computer's name in lower case (letters, digits and hyphens).</summary>
    internal static string TunnelName()
    {
        var machine = new StringBuilder();
        foreach (var c in Environment.MachineName.ToLower(CultureInfo.InvariantCulture))
        {
            machine.Append(c is (>= 'a' and <= 'z') or (>= '0' and <= '9') ? c : '-');
        }

        var suffix = machine.ToString().Trim('-');
        return suffix.Length == 0 ? "local-mcp" : "local-mcp-" + (suffix.Length > 40 ? suffix[..40] : suffix);
    }

    private ITunnelProvider? Provider(TunnelProvider kind) => providers.LastOrDefault(p => p.Kind == kind);
}
