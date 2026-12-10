using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Tunnels;

/// <summary>What an agent's log line means to the app.</summary>
internal abstract record AgentEvent
{
    /// <summary>The agent reports its public URL (normalised by <see cref="TunnelUrls.Normalize"/>).</summary>
    public sealed record UrlReported(string Url) : AgentEvent;

    /// <summary>The agent is connected (for agents whose URL is known in advance).</summary>
    public sealed record Connected : AgentEvent;

    /// <summary>An error. <paramref name="Fatal"/> errors stop the agent without a restart.</summary>
    public sealed record Failed(TunnelProblem Problem, string Detail, bool Fatal) : AgentEvent;
}

/// <summary>One tunnel provider the app can run: where its agent is, how to start it and how to read its log.</summary>
internal interface ITunnelProvider
{
    TunnelProvider Kind { get; }

    /// <summary>The program's file name, e.g. <c>ngrok.exe</c>.</summary>
    string ProgramName { get; }

    /// <summary>The pinned Authenticode signer (<see cref="PinnedSigners"/>).</summary>
    string Signer { get; }

    TunnelSecretKind SecretKind { get; }

    /// <summary>The agent program, or null when it is not found.</summary>
    string? Locate(TunnelOptions options);

    /// <summary>The public URL when it is known without running the agent (Cloudflare), else null.</summary>
    string? KnownPublicUrl(TunnelOptions options);

    /// <summary>The start of the agent for <paramref name="port"/>. Writes the app-owned agent config when the provider has one.</summary>
    AgentLaunch BuildLaunch(TunnelOptions options, string agentPath, string secret, int port);

    /// <summary>What <paramref name="line"/> (already redacted) means, or null when it does not matter.</summary>
    AgentEvent? Parse(string line);
}

/// <summary>Public URL helpers.</summary>
internal static class TunnelUrls
{
    /// <summary><c>https://host[:port]</c> in lower case, without a path or trailing slash; null when <paramref name="url"/> is not an https URL.</summary>
    public static string? Normalize(string? url)
    {
        if (url is null || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || uri.UserInfo.Length > 0 || uri.IdnHost.Length == 0)
        {
            return null;
        }

        var host = uri.IdnHost.ToLowerInvariant();
        return uri.IsDefaultPort ? $"https://{host}" : string.Create(CultureInfo.InvariantCulture, $"https://{host}:{uri.Port}");
    }

    public static bool Same(string? a, string? b) =>
        Normalize(a) is { } x && Normalize(b) is { } y && string.Equals(x, y, StringComparison.Ordinal);
}

/// <summary>
/// ngrok (decision 0002, option 1). Started as
/// <c>ngrok http 127.0.0.1:&lt;port&gt; --config &lt;app config&gt; --log stdout --log-format json --inspect=false</c>
/// (plus <c>--url https://&lt;domain&gt;</c> when a domain is configured), with the authtoken
/// only in <c>NGROK_AUTHTOKEN</c>. The app-owned config (version 2, understood by every v3 agent)
/// turns the local web inspector and agent API off (<c>web_addr: false</c>) and the update check
/// off, and, being the only <c>--config</c>, keeps the user's own ngrok.yml (and any authtoken in
/// it) out of the run.
/// </summary>
internal sealed partial class NgrokProvider(AgentLocator locator) : ITunnelProvider
{
    public const string ConfigFileName = "ngrok.yml";

    public const string AuthtokenVariable = "NGROK_AUTHTOKEN";

    /// <summary>The app-owned ngrok config: no inspector, no agent API, no update check, JSON log to stdout.</summary>
    public const string ConfigText =
        "# Written by local-mcp. Changes are overwritten at the next start.\n"
        + "version: \"2\"\n"
        + "web_addr: false\n"
        + "update_check: false\n"
        + "console_ui: false\n"
        + "log_level: info\n"
        + "log_format: json\n"
        + "log: stdout\n";

    public TunnelProvider Kind => TunnelProvider.Ngrok;

    public string ProgramName => "ngrok.exe";

    public string Signer => PinnedSigners.Ngrok;

    public TunnelSecretKind SecretKind => TunnelSecretKind.NgrokAuthtoken;

    public string ConfigPath => Path.Combine(locator.ToolsDirectory, ConfigFileName);

    public string? Locate(TunnelOptions options) => locator.Find(ProgramName, options.NgrokPath, [], installFolder: null);

    public string? KnownPublicUrl(TunnelOptions options) => null;

    public AgentLaunch BuildLaunch(TunnelOptions options, string agentPath, string secret, int port)
    {
        Directory.CreateDirectory(locator.ToolsDirectory);
        File.WriteAllText(ConfigPath, ConfigText, new UTF8Encoding(false));
        var arguments = new List<string>
        {
            "http",
            string.Create(CultureInfo.InvariantCulture, $"127.0.0.1:{port}"),
            "--config",
            ConfigPath,
            "--log",
            "stdout",
            "--log-format",
            "json",
            "--inspect=false",
        };
        if (options.NgrokDomain is { } domain)
        {
            arguments.Add("--url");
            arguments.Add("https://" + domain);
        }

        return new AgentLaunch(agentPath, arguments, new Dictionary<string, string>(StringComparer.Ordinal) { [AuthtokenVariable] = secret }, ["NGROK_"]);
    }

    public AgentEvent? Parse(string line)
    {
        if (line.StartsWith('{'))
        {
            try
            {
                using var json = JsonDocument.Parse(line);
                var root = json.RootElement;
                var message = Text(root, "msg");
                var level = Text(root, "lvl");
                var url = Text(root, "url");
                if (message == "started tunnel" && TunnelUrls.Normalize(url) is { } publicUrl)
                {
                    return new AgentEvent.UrlReported(publicUrl);
                }

                var error = Text(root, "err");
                if (level is "eror" or "error" or "crit" || (error is not null && error != "<nil>"))
                {
                    return Classify(error is not null && error != "<nil>" ? error : message ?? line);
                }

                return null;
            }
            catch (JsonException)
            {
                // Not JSON after all: read it as text below.
            }
        }

        // Before the JSON log starts (a bad flag, a refused authtoken) ngrok writes plain text.
        return line.Contains("ERR_NGROK_", StringComparison.Ordinal) || line.StartsWith("ERROR:", StringComparison.Ordinal)
            ? Classify(line)
            : null;
    }

    /// <summary>Maps an ngrok error to a problem by its <c>ERR_NGROK_</c> code, then by its words.</summary>
    internal static AgentEvent.Failed Classify(string detail)
    {
        detail = detail.Trim();
        var code = ErrorCode().Match(detail) is { Success: true } m ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        var problem = code switch
        {
            105 or 106 or 107 or 4018 => TunnelProblem.BadToken,
            108 or 334 => TunnelProblem.UrlInUse,
            313 or 314 or 319 or 320 or 15002 => TunnelProblem.DomainNotAllowed,
            725 or 726 or 727 => TunnelProblem.Quota,
            _ => ByWords(detail),
        };
        return new AgentEvent.Failed(problem, detail, problem != TunnelProblem.AgentFailed);
    }

    private static TunnelProblem ByWords(string detail)
    {
        var text = detail.ToLowerInvariant();
        if (text.Contains("authtoken", StringComparison.Ordinal) || text.Contains("authentication failed", StringComparison.Ordinal))
        {
            return TunnelProblem.BadToken;
        }

        if (text.Contains("simultaneous", StringComparison.Ordinal) || text.Contains("already online", StringComparison.Ordinal)
            || text.Contains("already bound", StringComparison.Ordinal))
        {
            return TunnelProblem.UrlInUse;
        }

        if (text.Contains("quota", StringComparison.Ordinal) || text.Contains("exceeded", StringComparison.Ordinal)
            || text.Contains("bandwidth", StringComparison.Ordinal))
        {
            return TunnelProblem.Quota;
        }

        if (text.Contains("domain", StringComparison.Ordinal) && (text.Contains("reserved", StringComparison.Ordinal) || text.Contains("plan", StringComparison.Ordinal)))
        {
            return TunnelProblem.DomainNotAllowed;
        }

        return TunnelProblem.AgentFailed;
    }

    private static string? Text(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    [GeneratedRegex(@"ERR_NGROK_(\d{1,6})", RegexOptions.CultureInvariant)]
    private static partial Regex ErrorCode();
}

/// <summary>
/// Cloudflare named tunnel (decision 0002, option 2). Started as
/// <c>cloudflared tunnel --no-autoupdate --config &lt;app config&gt; --loglevel info run</c> with
/// the run token only in <c>TUNNEL_TOKEN</c>; the app-owned (empty) config keeps the user's own
/// <c>~/.cloudflared/config.yml</c> out of the run. The public URL is the configured host name,
/// known before the agent runs; "Registered tunnel connection" means it is online.
/// </summary>
internal sealed class CloudflareProvider(AgentLocator locator) : ITunnelProvider
{
    public const string ConfigFileName = "cloudflared.yml";

    public const string TokenVariable = "TUNNEL_TOKEN";

    public const string ConfigText =
        "# Written by local-mcp. The tunnel's routes are kept at Cloudflare; this file only keeps other configs out.\n"
        + "no-autoupdate: true\n";

    public TunnelProvider Kind => TunnelProvider.Cloudflare;

    public string ProgramName => "cloudflared.exe";

    public string Signer => PinnedSigners.Cloudflare;

    public TunnelSecretKind SecretKind => TunnelSecretKind.CloudflareRunToken;

    public string ConfigPath => Path.Combine(locator.ToolsDirectory, ConfigFileName);

    public string? Locate(TunnelOptions options) =>
        locator.Find(ProgramName, options.CloudflaredPath, [locator.DownloadedCloudflared], installFolder: "cloudflared");

    public string? KnownPublicUrl(TunnelOptions options) => options.Cloudflare is { } cf ? TunnelUrls.Normalize(cf.PublicBaseUrl) : null;

    public AgentLaunch BuildLaunch(TunnelOptions options, string agentPath, string secret, int port)
    {
        Directory.CreateDirectory(locator.ToolsDirectory);
        File.WriteAllText(ConfigPath, ConfigText, new UTF8Encoding(false));
        return new AgentLaunch(
            agentPath,
            ["tunnel", "--no-autoupdate", "--config", ConfigPath, "--loglevel", "info", "run"],
            new Dictionary<string, string>(StringComparer.Ordinal) { [TokenVariable] = secret },
            ["TUNNEL_"]);
    }

    public AgentEvent? Parse(string line)
    {
        if (line.Contains("Registered tunnel connection", StringComparison.Ordinal))
        {
            return new AgentEvent.Connected();
        }

        var text = line.ToLowerInvariant();
        if (text.Contains("token is not valid", StringComparison.Ordinal) || text.Contains("invalid tunnel secret", StringComparison.Ordinal)
            || text.Contains("unauthorized", StringComparison.Ordinal) || text.Contains("tunnel not found", StringComparison.Ordinal))
        {
            return new AgentEvent.Failed(TunnelProblem.BadToken, line.Trim(), Fatal: true);
        }

        var isError = line.Contains(" ERR ", StringComparison.Ordinal) || line.Contains("\"level\":\"error\"", StringComparison.Ordinal)
            || line.Contains("\"level\":\"fatal\"", StringComparison.Ordinal) || line.Contains(" FTL ", StringComparison.Ordinal);
        return isError ? new AgentEvent.Failed(TunnelProblem.AgentFailed, line.Trim(), Fatal: false) : null;
    }
}
