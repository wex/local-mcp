using System.Globalization;
using LocalMcp.Core.Clients;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Tests.Packages;
using LocalMcp.Core.Tests.Profiles;
using LocalMcp.Core.Tests.Tunnels;
using LocalMcp.Core.Tests.Workspace;
using LocalMcp.Core.Tunnels;
using LocalMcp.Testing;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.Core.Tests.Localization;

/// <summary>
/// Core text the UI shows (PLAN 7e) is in the UI language through <see cref="CoreText.ForUser(string?)"/>,
/// while the string itself, which agents and logs read, stays English.
/// </summary>
public sealed class CoreMessagesInFinnishTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void A_message_is_English_and_carries_its_copy_in_the_ui_language()
    {
        using var _ = UiCulture.Use("fi-FI");

        var message = CoreText.Message("SavedWorkspace.NotFound", "sales");
        var nested = CoreText.Message("Package.Refused", CoreText.Message("Package.Empty"));
        var joined = CoreText.Join(" ", [CoreText.Message("Policy.RowCap"), CoreText.Message("Policy.SizeCap")]);
        var error = CoreText.Error(ErrorCode.Usage, "Folder.ChooseFolder");

        Assert.Equal("There is no saved workspace named 'sales'.", message);
        Assert.Equal("Tallennettua työtilaa nimeltä 'sales' ei ole.", CoreText.ForUser(message));
        Assert.Equal("The package cannot be opened. The package is empty.", nested);
        Assert.Equal("Pakettia ei voi avata. Paketti on tyhjä.", CoreText.ForUser(nested));
        Assert.Equal("The row cap must be a positive number. The size cap must be a positive number of bytes.", joined);
        Assert.Equal("Rivirajan on oltava positiivinen luku. Kokorajan on oltava positiivinen määrä tavuja.", CoreText.ForUser(joined));
        Assert.Equal("Choose a folder.", error.Message);
        Assert.Equal("Valitse kansio.", CoreText.ForUser(error));
    }

    [Fact]
    public void Text_from_elsewhere_is_shown_as_it_is()
    {
        Assert.Null(CoreText.ForUser((string?)null));
        Assert.Equal("Disk full.", CoreText.ForUser("Disk full."));
        Assert.Equal("Disk full.", CoreText.ForUser(new IOException("Disk full.")));

        // A literal equal to a message's English text has no copy of its own.
        using var culture = UiCulture.Use("fi-FI");
        Assert.Equal("Valitse kansio.", CoreText.ForUser(CoreText.Message("Folder.ChooseFolder")));
        Assert.Equal("Choose a folder.", CoreText.ForUser("Choose a folder."));
    }

    [Fact]
    public void Numbers_in_the_English_copy_use_the_invariant_culture()
    {
        using var _ = UiCulture.Use("fi-FI", "fi-FI");
        var message = CoreText.Message("Signature.Invalid", "a.exe", unchecked((int)0x800B0109));

        Assert.Equal("The signature of a.exe is not valid (0x800B0109). It was not started.", message);
        Assert.Equal("Tiedoston a.exe allekirjoitus ei ole kelvollinen (0x800B0109). Tiedostoa ei käynnistetty.", CoreText.ForUser(message));
    }

    [Fact]
    public async Task A_settings_file_problem_is_in_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");
        using var temp = new TempSettings();
        Directory.CreateDirectory(temp.Paths.SettingsDirectory);
        await File.WriteAllTextAsync(Path.Combine(temp.Paths.SettingsDirectory, JsonHttpTransportSettings.FileName), "{ nope", Ct);
        using var settings = new JsonHttpTransportSettings(temp.Paths);

        var problem = settings.Problem!;

        Assert.StartsWith($"The HTTP settings file '{settings.FilePath}' is not valid JSON (line 1), so HTTP is off.", problem, StringComparison.Ordinal);
        Assert.Equal(
            $"HTTP-asetustiedostoa '{settings.FilePath}' ei voi käyttää, joten HTTP on pois päältä: se ei ole kelvollista JSONia (rivi 1). Tiedostoa ei ole muutettu; korjaa tai siirrä se ja tallenna sitten uudelleen.",
            CoreText.ForUser(problem));
    }

    [Fact]
    public async Task A_store_that_cannot_be_read_is_reported_in_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");
        using var temp = new TempSettings();
        Directory.CreateDirectory(temp.Paths.SettingsDirectory);
        await File.WriteAllTextAsync(Path.Combine(temp.Paths.SettingsDirectory, JsonProfileStore.FileName), "{}", Ct);
        var store = new JsonProfileStore(temp.Paths);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => store.ListAsync(Ct));

        Assert.Contains("cannot be used: it has no schemaVersion.", ex.Message, StringComparison.Ordinal);
        Assert.Contains("ei voi käyttää: siitä puuttuu schemaVersion. Tiedostoa ei ole muutettu", CoreText.ForUser(ex), StringComparison.Ordinal);
    }

    [Fact]
    public void A_check_sentence_is_in_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");

        var http = new HttpTransportOptions { Port = 80 }.Check();
        var remote = new RemoteAccessOptions { Enabled = true, ExtraRedirectHosts = ["https://x.example.com"] }.Check();

        Assert.Equal("The port must be between 1024 and 65535.", Assert.Single(http));
        Assert.Equal("Portin on oltava väliltä 1024–65535.", CoreText.ForUser(http[0]));
        Assert.Equal(
            [
                "'https://x.example.com' ei kelpaa paluuosoitteen palvelimeksi: kirjoita palvelimen nimi, esimerkiksi login.example.com, ilman https://-alkua, porttia ja polkua.",
                "Anna tunnelin julkinen osoite ennen kuin kytket etäyhteyden päälle.",
            ],
            remote.Select(e => CoreText.ForUser(e)));
    }

    [Fact]
    public async Task The_tunnel_detail_line_is_in_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");
        using var temp = new TempSettings();
        Directory.CreateDirectory(temp.Paths.DataDirectory);
        var cloudflared = Path.Combine(temp.Paths.DataDirectory, "cloudflared.exe");
        await File.WriteAllBytesAsync(cloudflared, [0x4D, 0x5A], Ct);
        var settings = new InMemoryTunnelSettings();
        var secrets = new InMemoryTunnelSecrets();
        var remote = new InMemoryRemoteAccessSettings();
        var listener = new FakeListener();
        var locator = new AgentLocator(temp.Paths, () => string.Empty, string.Empty, []);
        await settings.SaveAsync(new TunnelOptions
        {
            Provider = TunnelProvider.Cloudflare,
            CloudflaredPath = cloudflared,
            Cloudflare = new CloudflareTunnelConfig("acc", "zone", "mcp.example.com", "1b2c3d4e-0000-4000-8000-000000000001", "local-mcp-pc", 50000),
        }, Ct);
        await secrets.SetAsync(TunnelSecretKind.CloudflareRunToken, "cf-run-token", Ct);
        await remote.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = "https://mcp.example.com" }, Ct);
        listener.Set(listening: true);
        await using var manager = new TunnelManager(
            settings,
            secrets,
            remote,
            [listener],
            [new NgrokProvider(locator), new CloudflareProvider(locator)],
            new FakeVerifier(),
            new FakeLauncher(),
            new FakeTimeProvider(new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero)),
            new ListLogger<TunnelManager>());

        await manager.AttachAsync(Ct);
        await Eventually.TrueAsync(() => manager.Status is { State: TunnelState.Error, Problem: TunnelProblem.SetupOutdated });

        Assert.Equal("The Cloudflare tunnel routes to port 50000, but remote access uses port 47822. Set the tunnel up again.", manager.Status.Detail);
        Assert.Equal("Cloudflare-tunneli ohjaa porttiin 50000, mutta etäyhteys käyttää porttia 47822. Luo tunneli uudelleen.", CoreText.ForUser(manager.Status.Detail));
    }

    [Fact]
    public void A_signature_problem_is_in_finnish()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Signatures are checked only on Windows.");
        using var _ = UiCulture.Use("fi-FI");
        var missing = Path.Combine(Path.GetTempPath(), "local-mcp-no-such-agent", "ngrok.exe");

        var check = new WinTrustVerifier(checkRevocation: false).Verify(missing, "ngrok LLC");

        Assert.False(check.IsTrusted);
        Assert.Equal($"{missing} does not exist.", check.Problem);
        Assert.Equal($"Tiedostoa {missing} ei ole.", CoreText.ForUser(check.Problem));
    }

    [Fact]
    public async Task A_package_refusal_is_in_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");
        await using var fx = new PackageFixture();
        var path = fx.File("x.lmcp");
        await File.WriteAllTextAsync(path, "just text", Ct);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Service.OpenAsync(path, Ct));

        Assert.StartsWith("The package cannot be opened. The file is not a local-mcp package", ex.Message, StringComparison.Ordinal);
        Assert.Equal("Pakettia ei voi avata. Tiedosto ei ole local-mcp-paketti (se ei ole zip-arkisto, tai arkisto on vioittunut).", CoreText.ForUser(ex));
    }

    [Fact]
    public async Task A_saved_workspace_problem_is_in_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");
        await using var fx = new WorkspaceFixture();
        Directory.CreateDirectory(fx.Paths.SavedWorkspacesDirectory);
        await File.WriteAllTextAsync(Path.Combine(fx.Paths.SavedWorkspacesDirectory, "broken.duckdb"), "not a database", Ct);

        var broken = Assert.Single(await fx.Manager.Saved.ListAsync(Ct));

        Assert.Equal("'broken' is not a DuckDB database file.", broken.Problem);
        Assert.Equal("'broken' ei ole DuckDB-tietokantatiedosto.", CoreText.ForUser(broken.Problem));
    }

    /// <summary>Switches the UI culture (and optionally the culture) for a block of a test.</summary>
    private static class UiCulture
    {
        public static IDisposable Use(string uiCulture, string? culture = null)
        {
            var before = (CultureInfo.CurrentUICulture, CultureInfo.CurrentCulture);
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(uiCulture);
            if (culture is not null)
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            }

            return new Restore(before);
        }

        private sealed class Restore((CultureInfo UiCulture, CultureInfo Culture) before) : IDisposable
        {
            public void Dispose()
            {
                CultureInfo.CurrentUICulture = before.UiCulture;
                CultureInfo.CurrentCulture = before.Culture;
            }
        }
    }
}
