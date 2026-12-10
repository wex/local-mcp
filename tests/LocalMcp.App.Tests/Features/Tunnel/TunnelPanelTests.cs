using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalMcp.App.Features.Tunnel;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Features.Tunnel;

/// <summary>
/// The panel builds and lays out in English and Finnish with fake data. With
/// <c>LOCALMCP_SCREENSHOTS</c> set to a folder, it also writes a PNG of each case there
/// (off-screen rendering; nothing is shown).
/// </summary>
public sealed class TunnelPanelTests
{
    public static TheoryData<string, string> Cases => new()
    {
        { "en-US", "ngrok-online" },
        { "fi-FI", "ngrok-online" },
        { "en-US", "ngrok-sign-in" },
        { "fi-FI", "ngrok-sign-in" },
        { "en-US", "cloudflare-url-changed" },
        { "fi-FI", "cloudflare-url-changed" },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void The_panel_renders(string culture, string scenario)
    {
        ShellTestSupport.RunOnSta(() =>
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            using var vm = Scenario(scenario);
            var panel = new TunnelPanel { DataContext = vm };
            var page = new Border { Background = Brushes.White, Padding = new Thickness(16), Width = 760, Child = panel };
            page.Measure(new Size(760, double.PositiveInfinity));
            page.Arrange(new Rect(page.DesiredSize));
            page.UpdateLayout();

            Assert.True(page.ActualHeight > 200, "the panel lays out");
            var texts = Texts(page).ToList();
            Assert.DoesNotContain(texts, t => t.Contains("[[", StringComparison.Ordinal));
            Assert.Contains(culture == "fi-FI" ? "Tunneli" : "Tunnel", texts);

            if (Environment.GetEnvironmentVariable("LOCALMCP_SCREENSHOTS") is { Length: > 0 } folder)
            {
                Directory.CreateDirectory(folder);
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(page.ActualWidth), (int)Math.Ceiling(page.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(page);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var file = File.Create(Path.Combine(folder, $"tunnel-{scenario}-{culture}.png"));
                encoder.Save(file);
            }
        });
    }

    private static TunnelViewModel Scenario(string name)
    {
        var tunnel = new FakeTunnelService();
        var settings = new FakeTunnelSettings();
        var secrets = new FakeTunnelSecrets();
        var setup = new FakeTunnelSetup();
        var remote = new InMemoryRemoteAccessSettings();
        switch (name)
        {
            case "ngrok-online":
                settings.Current = new TunnelOptions { Provider = TunnelProvider.Ngrok };
                secrets.Values[TunnelSecretKind.NgrokAuthtoken] = "x";
                setup.Agent = new TunnelAgentInfo(TunnelProvider.Ngrok, @"C:\Users\me\AppData\Local\Microsoft\WinGet\Links\ngrok.exe", "ngrok, Inc.", null);
                remote.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = "https://quiet-fox.ngrok-free.app" }).GetAwaiter().GetResult();
                tunnel.Set(new TunnelStatus(TunnelState.Online, TunnelProvider.Ngrok)
                {
                    PublicUrl = "https://quiet-fox.ngrok-free.app",
                    OnlineSince = new DateTimeOffset(2026, 12, 10, 9, 30, 0, TimeSpan.Zero),
                });
                break;
            case "ngrok-sign-in":
                settings.Current = new TunnelOptions { Provider = TunnelProvider.Ngrok };
                tunnel.Set(new TunnelStatus(TunnelState.NotInstalled, TunnelProvider.Ngrok));
                break;
            default:
                var cf = new CloudflareTunnelConfig("acc", "zone", "mcp.example.com", "tid", "local-mcp-desktop", 47822);
                settings.Current = new TunnelOptions { Provider = TunnelProvider.Cloudflare, Cloudflare = cf };
                secrets.Values[TunnelSecretKind.CloudflareRunToken] = "x";
                setup.Agent = new TunnelAgentInfo(TunnelProvider.Cloudflare, @"C:\Users\me\AppData\Local\local-mcp\tunnels\cloudflared\cloudflared.exe", "Cloudflare, Inc.", null);
                remote.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = "https://old-host.example.com" }).GetAwaiter().GetResult();
                tunnel.Set(new TunnelStatus(TunnelState.UrlChanged, TunnelProvider.Cloudflare) { PublicUrl = "https://mcp.example.com", StoredUrl = "https://old-host.example.com" });
                break;
        }

        var vm = new TunnelViewModel(tunnel, settings, secrets, setup, remote, new RecordingClipboard(), new ScriptedConfirm(), new RecordingBrowser());
        vm.LoadAsync().GetAwaiter().GetResult();
        return vm;
    }

    private static IEnumerable<string> Texts(DependencyObject root)
    {
        if (root is TextBlock block)
        {
            yield return block.Text;
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            foreach (var text in Texts(VisualTreeHelper.GetChild(root, i)))
            {
                yield return text;
            }
        }
    }
}
