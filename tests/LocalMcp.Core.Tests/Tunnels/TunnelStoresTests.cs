using System.Text;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Tests.Profiles;
using LocalMcp.Core.Tunnels;

namespace LocalMcp.Core.Tests.Tunnels;

/// <summary>The tunnel settings file and the DPAPI-protected tunnel tokens.</summary>
public sealed class TunnelStoresTests : IDisposable
{
    private const string Token = "2abcDEF_secret-ngrok-authtoken_XYZ";

    private readonly TempSettings _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private static void RequireWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI exists only on Windows.");

    [Fact]
    public async Task Settings_round_trip_across_instances()
    {
        // Agent paths are Windows paths (.exe, %LOCALAPPDATA%\Microsoft\WinGet\Links).
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Tunnel agents run only on Windows.");
        var options = new TunnelOptions
        {
            Provider = TunnelProvider.Cloudflare,
            StartWithRemoteAccess = false,
            NgrokDomain = "quiet-fox.ngrok-free.app",
            CloudflaredPath = @"C:\Tools\cloudflared.exe",
            Cloudflare = new CloudflareTunnelConfig("acc", "zone", "mcp.example.com", "tid", "local-mcp-pc", 47822),
        };
        using (var store = new JsonTunnelSettings(_temp.Paths))
        {
            Assert.Equal(new TunnelOptions(), store.Current);
            var changed = 0;
            store.Changed += (_, _) => changed++;
            await store.SaveAsync(options, Ct);
            Assert.Equal(1, changed);
        }

        using var reopened = new JsonTunnelSettings(_temp.Paths);
        Assert.Equal(options, reopened.Current);
        Assert.Null(reopened.Problem);
        Assert.Contains("\"provider\": \"Cloudflare\"", File.ReadAllText(reopened.FilePath), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "schemaVersion": 1, "provider": "Teleport" }""", "unknown tunnel provider")]
    [InlineData("""{ "schemaVersion": 9, "provider": "Ngrok" }""", "newer version")]
    [InlineData("""{ "schemaVersion": 1, "provider": "Ngrok", "ngrokPath": "ngrok.exe" }""", "full path")]
    [InlineData("not json", "not valid JSON")]
    public async Task An_unusable_file_means_manual_and_is_never_overwritten(string content, string problem)
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        var path = Path.Combine(_temp.Paths.SettingsDirectory, JsonTunnelSettings.FileName);
        File.WriteAllText(path, content);
        using var store = new JsonTunnelSettings(_temp.Paths);

        Assert.Equal(TunnelProvider.Manual, store.Current.Provider);
        Assert.Contains(problem, store.Problem, StringComparison.Ordinal);
        await Assert.ThrowsAsync<LocalMcpException>(() => store.SaveAsync(new TunnelOptions { Provider = TunnelProvider.Ngrok }, Ct));
        Assert.Equal(content, File.ReadAllText(path));
    }

    [Theory]
    [InlineData("https://x.ngrok-free.app")]
    [InlineData("x")]
    [InlineData("a..b")]
    [InlineData("*.example.com")]
    public async Task Invalid_values_are_refused(string domain)
    {
        using var store = new JsonTunnelSettings(_temp.Paths);
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => store.SaveAsync(new TunnelOptions { NgrokDomain = domain }, Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.False(File.Exists(store.FilePath));
    }

    [Fact]
    public async Task Secrets_round_trip_encrypted_and_never_in_clear()
    {
        RequireWindows();
        using (var secrets = new DpapiTunnelSecrets(_temp.Paths))
        {
            Assert.False(await secrets.HasAsync(TunnelSecretKind.NgrokAuthtoken, Ct));
            Assert.Null(await secrets.GetAsync(TunnelSecretKind.NgrokAuthtoken, Ct));
            await secrets.SetAsync(TunnelSecretKind.NgrokAuthtoken, "  " + Token + "\t", Ct);
            await secrets.SetAsync(TunnelSecretKind.CloudflareRunToken, "cf-run", Ct);
            Assert.DoesNotContain(Token, secrets.ToString(), StringComparison.Ordinal);
        }

        using var reopened = new DpapiTunnelSecrets(_temp.Paths);
        Assert.Equal(Token, await reopened.GetAsync(TunnelSecretKind.NgrokAuthtoken, Ct));
        Assert.Equal("cf-run", await reopened.GetAsync(TunnelSecretKind.CloudflareRunToken, Ct));
        foreach (var (path, bytes) in _temp.SettingsFiles())
        {
            Assert.DoesNotContain(Token, Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
            Assert.DoesNotContain(Token, Encoding.Unicode.GetString(bytes), StringComparison.Ordinal);
            Assert.DoesNotContain(Token, path, StringComparison.Ordinal);
        }

        var changed = 0;
        reopened.Changed += (_, _) => changed++;
        await reopened.RemoveAsync(TunnelSecretKind.NgrokAuthtoken, Ct);
        await reopened.RemoveAsync(TunnelSecretKind.NgrokAuthtoken, Ct);
        Assert.Equal(1, changed);
        Assert.False(await reopened.HasAsync(TunnelSecretKind.NgrokAuthtoken, Ct));
        Assert.True(await reopened.HasAsync(TunnelSecretKind.CloudflareRunToken, Ct));
    }

    [Fact]
    public async Task Empty_or_multi_line_tokens_are_refused_without_echoing_them()
    {
        RequireWindows();
        using var secrets = new DpapiTunnelSecrets(_temp.Paths);
        var empty = await Assert.ThrowsAsync<LocalMcpException>(() => secrets.SetAsync(TunnelSecretKind.NgrokAuthtoken, "   ", Ct));
        Assert.Equal(ErrorCode.Usage, empty.Code);
        var broken = await Assert.ThrowsAsync<LocalMcpException>(() => secrets.SetAsync(TunnelSecretKind.NgrokAuthtoken, "abc\nsecret-part", Ct));
        Assert.DoesNotContain("secret-part", broken.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_blob_from_elsewhere_fails_without_revealing_anything()
    {
        RequireWindows();
        using var secrets = new DpapiTunnelSecrets(_temp.Paths);
        var path = secrets.PathFor(TunnelSecretKind.NgrokAuthtoken);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3, 4]);
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => secrets.GetAsync(TunnelSecretKind.NgrokAuthtoken, Ct));
        Assert.Equal(ErrorCode.ConnectionFailed, ex.Code);
    }
}
