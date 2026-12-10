using System.IO;
using System.Xml.Linq;
using LocalMcp.App.Features.Clients;
using LocalMcp.App.Tests.Shell;

namespace LocalMcp.App.Tests.Features.Clients;

/// <summary>
/// Microsoft Dev Tunnels is hidden from the UI while its licence question is open (decision
/// 0002, item 3; PLAN 7f): no text of the Clients page or the tunnel panel names it or uses a
/// <c>devtunnels.ms</c> address, in English or Finnish. Core still accepts it run by hand.
/// </summary>
public sealed class HiddenDevTunnelsTests
{
    private static readonly string Root = FindRepositoryRoot();

    public static TheoryData<string> Files =>
    [
        "src/LocalMcp.App/Features/Clients/Strings.resx",
        "src/LocalMcp.App/Features/Clients/Strings.fi.resx",
        "src/LocalMcp.App/Features/Clients/ClientsView.xaml",
        "src/LocalMcp.App/Features/Tunnel/Strings.resx",
        "src/LocalMcp.App/Features/Tunnel/Strings.fi.resx",
        "src/LocalMcp.App/Features/Tunnel/TunnelPanel.xaml",
    ];

    [Theory]
    [MemberData(nameof(Files))]
    public void No_clients_or_tunnel_text_names_dev_tunnels(string file)
    {
        var path = Path.Combine(Root, file);
        IEnumerable<(string Name, string Text)> texts = file.EndsWith(".resx", StringComparison.Ordinal)
            ? XDocument.Load(path).Root!.Elements("data").Select(d => ((string)d.Attribute("name")!, (string?)d.Element("value") ?? string.Empty))
            : [(file, File.ReadAllText(path))];

        var found = texts
            .Where(t => NamesDevTunnels(t.Name) || NamesDevTunnels(t.Text))
            .Select(t => $"{file}: {t.Name}")
            .ToList();

        Assert.True(found.Count == 0, string.Join(Environment.NewLine, found));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("fi-FI")]
    public void The_manual_tunnel_guides_are_ngrok_and_cloudflare_and_none_is_recommended(string culture)
    {
        using var _ = UiCulture.Use(culture);

        var guides = RemoteSetupTexts.Tunnels(47822);

        Assert.Equal(["ngrok", "Cloudflare Tunnel"], guides.Select(g => g.Name));
        Assert.All(guides, g =>
        {
            Assert.False(NamesDevTunnels(g.Name + g.Summary + g.Commands + g.Notes));
            Assert.DoesNotContain("recommended", g.Name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("suositus", g.Name, StringComparison.OrdinalIgnoreCase);
        });
        Assert.Contains("ngrok http 47822", guides[0].Commands, StringComparison.Ordinal);
        Assert.Contains("--url http://127.0.0.1:47822", guides[1].Commands, StringComparison.Ordinal);
        Assert.False(NamesDevTunnels(RemoteSetupTexts.TunnelIntro));
    }

    private static bool NamesDevTunnels(string text) =>
        text.Contains("devtunnel", StringComparison.OrdinalIgnoreCase)
        || text.Contains("dev tunnel", StringComparison.OrdinalIgnoreCase);

    private static string FindRepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LocalMcp.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("The repository root (LocalMcp.slnx) was not found above the test output.");
    }
}
