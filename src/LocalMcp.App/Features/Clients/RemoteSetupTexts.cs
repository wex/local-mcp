namespace LocalMcp.App.Features.Clients;

/// <summary>How to run one kind of tunnel in front of the remote port.</summary>
/// <param name="Name">The tunnel's name.</param>
/// <param name="Summary">When to choose it.</param>
/// <param name="Commands">Commands to run in a terminal, one per line.</param>
/// <param name="Notes">What to enter on this page afterwards.</param>
internal sealed record TunnelGuide(string Name, string Summary, string Commands, string Notes);

/// <summary>How to add local-mcp to one cloud client.</summary>
/// <param name="Name">The client.</param>
/// <param name="Steps">What to do, in the client and here.</param>
internal sealed record CloudClientGuide(string Name, string Steps);

/// <summary>
/// The texts of the remote section (decision 0001, 4.1, 4.2): the tunnels in the recommended
/// order, and the client setups. The app runs no tunnel; it only shows the commands.
/// </summary>
internal static class RemoteSetupTexts
{
    public const string TunnelIntro =
        "local-mcp does not run a tunnel and never listens on a public address. You run the tunnel yourself, "
        + "pointing it at the remote port on this computer, and enter the public https:// URL it gives above. "
        + "Keep the tunnel's own sign-in off (anonymous access): local-mcp checks every request's token itself.";

    public const string NotRecommended =
        "Not recommended: Tailscale Funnel (non-commercial use only on the free plan) and Cloudflare quick tunnels "
        + "(trycloudflare.com: a new URL on every start and no streaming).";

    public const string SharedSessionNote =
        "Each remote client gets one session and one workspace, kept until it has been idle for the idle timeout. "
        + "Two conversations of the same client at the same time share that workspace.";

    public static IReadOnlyList<TunnelGuide> Tunnels(int port) =>
    [
        new(
            "Microsoft Dev Tunnels (recommended)",
            "Free, no domain needed, and the URL stays the same. Needs a Microsoft, Entra or GitHub sign-in to host.",
            $"""
            winget install Microsoft.devtunnel
            devtunnel user login
            devtunnel create local-mcp --allow-anonymous
            devtunnel port create local-mcp -p {port}
            devtunnel host local-mcp
            """,
            $"Enter the https:// address 'devtunnel host' prints for port {port} as the public URL (without a path). "
            + $"Dev Tunnels sends the app 'localhost' as the host: add localhost:{port} and localhost to the host rewrites. "
            + "A tunnel unused for 30 days is deleted."),
        new(
            "ngrok",
            "One free static domain per account. Create the domain in the ngrok dashboard first.",
            $"""
            winget install ngrok.ngrok
            ngrok config add-authtoken <your-authtoken>
            ngrok http {port} --url https://<your-static-domain>
            """,
            "Enter https://<your-static-domain> as the public URL. ngrok passes the public host on, so no host rewrite is needed; "
            + $"if you rewrite it (--host-header=rewrite), add localhost:{port} to the host rewrites."),
        new(
            "Cloudflare Tunnel",
            "For a domain you already have on Cloudflare. Cloudflare gives up on a request after 125 seconds.",
            $"""
            winget install --id Cloudflare.cloudflared
            cloudflared tunnel login
            cloudflared tunnel create local-mcp
            cloudflared tunnel route dns local-mcp mcp.example.com
            cloudflared tunnel run --url http://127.0.0.1:{port} local-mcp
            """,
            "Replace mcp.example.com with a name in your domain, and enter https://mcp.example.com as the public URL. "
            + "The public host reaches the app unchanged; if you set httpHostHeader (or --http-host-header), add that value to the host rewrites."),
    ];

    public static IReadOnlyList<CloudClientGuide> Clients(string endpointUrl) =>
    [
        new(
            "Claude.ai",
            $"In Claude.ai, add a custom connector (Settings, Connectors) with the URL {endpointUrl}.\n"
            + "With a remote token: create one under Remote clients above and give it to the connector as the authorization header: Authorization: Bearer <token>.\n"
            + "With OAuth: leave the connector's credentials empty, click \"Connect a client\" here, then Connect in Claude.ai, "
            + "and approve the request in the window local-mcp shows. Check that the code matches the one in the browser."),
        new(
            "ChatGPT",
            $"In ChatGPT, turn on developer mode and create a connector (Settings, Apps and connectors) with the MCP server URL {endpointUrl} "
            + "and OAuth authentication.\n"
            + "Click \"Connect a client\" here first: ChatGPT can register and sign in only while that window is open (10 minutes). "
            + "Approve the request in the window local-mcp shows, after checking that the code matches the one in the browser."),
        new(
            "Microsoft Copilot Studio (untested)",
            $"Not tried yet. Add an MCP server tool with the URL {endpointUrl} and API key authentication in a header: "
            + "the header name X-Api-Key (or Authorization with Bearer <token>) and a remote token as the value. "
            + "Never put the token in the URL's query string."),
    ];
}
