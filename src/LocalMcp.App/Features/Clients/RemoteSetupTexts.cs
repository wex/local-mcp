using LocalMcp.App.Localization;

namespace LocalMcp.App.Features.Clients;

/// <summary>How to run one kind of tunnel in front of the remote port.</summary>
/// <param name="Name">The tunnel's name.</param>
/// <param name="Summary">When to choose it.</param>
/// <param name="Commands">Commands to run in a terminal, one per line (never translated).</param>
/// <param name="Notes">What to enter on this page afterwards.</param>
internal sealed record TunnelGuide(string Name, string Summary, string Commands, string Notes);

/// <summary>How to add local-mcp to one cloud client.</summary>
/// <param name="Name">The client.</param>
/// <param name="Steps">What to do, in the client and here.</param>
internal sealed record CloudClientGuide(string Name, string Steps);

/// <summary>
/// The texts of the remote section (decision 0001, 4.1, 4.2): the tunnels a user runs by hand,
/// in the recommended order, and the client setups. Shown in the UI language; the commands stay
/// as they are.
/// </summary>
internal static class RemoteSetupTexts
{
    public static string TunnelIntro => T.Get("Clients.TunnelIntro");

    public static IReadOnlyList<TunnelGuide> Tunnels(int port) =>
    [
        new(
            T.Get("Clients.DevTunnelsName"),
            T.Get("Clients.DevTunnelsSummary"),
            $"""
            winget install Microsoft.devtunnel
            devtunnel user login
            devtunnel create local-mcp --allow-anonymous
            devtunnel port create local-mcp -p {port}
            devtunnel host local-mcp
            """,
            T.Format("Clients.DevTunnelsNotes", port)),
        new(
            T.Get("Clients.NgrokName"),
            T.Get("Clients.NgrokSummary"),
            $"""
            winget install ngrok.ngrok
            ngrok config add-authtoken <your-authtoken>
            ngrok http {port} --url https://<your-static-domain>
            """,
            T.Format("Clients.NgrokNotes", port)),
        new(
            T.Get("Clients.CloudflareName"),
            T.Get("Clients.CloudflareSummary"),
            $"""
            winget install --id Cloudflare.cloudflared
            cloudflared tunnel login
            cloudflared tunnel create local-mcp
            cloudflared tunnel route dns local-mcp mcp.example.com
            cloudflared tunnel run --url http://127.0.0.1:{port} local-mcp
            """,
            T.Get("Clients.CloudflareNotes")),
    ];

    public static IReadOnlyList<CloudClientGuide> Clients(string endpointUrl) =>
    [
        new("Claude.ai", T.Format("Clients.ClaudeAiSteps", endpointUrl)),
        new("ChatGPT", T.Format("Clients.ChatGptSteps", endpointUrl)),
        new(T.Get("Clients.CopilotStudioName"), T.Format("Clients.CopilotStudioSteps", endpointUrl)),
    ];
}
