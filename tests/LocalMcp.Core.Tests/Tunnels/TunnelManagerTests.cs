using LocalMcp.Core.Contracts;
using LocalMcp.Core.Tests.Profiles;
using LocalMcp.Core.Tunnels;
using LocalMcp.Testing;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.Core.Tests.Tunnels;

/// <summary>The tunnel's lifecycle with a fake agent: URL learned and stored, the listener first, restarts, the kill switch, URL changes, secrets.</summary>
public sealed class TunnelManagerTests : IAsyncDisposable
{
    private const string Token = "2abcDEFghiJKLmnoPQRstuVWXyz_0123456789secretTOKEN";
    private const string NgrokUrl = "https://quiet-fox.ngrok-free.app";

    private readonly Harness _h = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _h.DisposeAsync();

    private static string Started(string url) =>
        $$"""{"addr":"http://127.0.0.1:47822","lvl":"info","msg":"started tunnel","name":"command_line","obj":"tunnels","t":"2026-12-10T10:00:00+02:00","url":"{{url}}"}""";

    [Fact]
    public async Task Start_with_remote_access_off_learns_the_url_stores_it_and_stops_the_agent()
    {
        await _h.SignInNgrokAsync();
        _h.Launcher.OnStart = a => a.Write(Started(NgrokUrl));
        await _h.Manager.AttachAsync(Ct);
        Assert.Equal(TunnelState.Stopped, _h.Manager.Status.State);
        Assert.Empty(_h.Launcher.Started);

        await _h.Manager.StartAsync(Ct);

        await Eventually.TrueAsync(() => _h.Remote.Current.PublicBaseUrl == NgrokUrl, "the reported URL is stored");
        await Eventually.TrueAsync(() => _h.Manager.Status is { State: TunnelState.Stopped, PublicUrl: NgrokUrl });
        var agent = Assert.Single(_h.Launcher.Started);
        Assert.True(agent.Killed, "the agent does not keep running while remote access is off");
        Assert.False(_h.Remote.Current.Enabled);
    }

    [Fact]
    public async Task The_agent_starts_only_after_the_remote_listener_listens()
    {
        await _h.SignInNgrokAsync();
        await _h.Remote.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = NgrokUrl }, Ct);
        _h.Launcher.OnStart = a => a.Write(Started(NgrokUrl));
        await _h.Manager.AttachAsync(Ct);

        await Eventually.TrueAsync(() => _h.Manager.Status.State == TunnelState.WaitingForListener);
        Assert.Empty(_h.Launcher.Started);

        _h.Listener.Set(listening: true);
        var agent = await _h.Launcher.NextStartAsync();
        await Eventually.TrueAsync(() => _h.Manager.Status.State == TunnelState.Online);
        Assert.Equal(NgrokUrl, _h.Manager.Status.PublicUrl);
        Assert.Equal(_h.Time.GetUtcNow(), _h.Manager.Status.OnlineSince);
        Assert.Contains("127.0.0.1:47822", agent.Launch.Arguments);
    }

    [Fact]
    public async Task A_listener_that_failed_keeps_the_agent_off()
    {
        await _h.SignInNgrokAsync();
        await _h.Remote.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = NgrokUrl }, Ct);
        _h.Listener.Set(listening: false, failed: true);
        await _h.Manager.AttachAsync(Ct);

        await Eventually.TrueAsync(() => _h.Manager.Status is { State: TunnelState.Error, Problem: TunnelProblem.ListenerFailed });
        Assert.Empty(_h.Launcher.Started);
    }

    [Fact]
    public async Task Turning_remote_access_off_kills_the_agent_and_it_stays_off()
    {
        var agent = await _h.OnlineAsync();

        await _h.Remote.SaveAsync(_h.Remote.Current with { Enabled = false }, Ct);
        _h.Listener.Set(listening: false);

        await Eventually.TrueAsync(() => agent.Killed, "the kill switch stops the agent");
        await Eventually.TrueAsync(() => _h.Manager.Status.State == TunnelState.Stopped);
        _h.Time.Advance(TimeSpan.FromMinutes(10));
        await Task.Delay(100, Ct);
        Assert.Single(_h.Launcher.Started);
    }

    [Fact]
    public async Task An_agent_that_exits_is_restarted_with_a_growing_backoff()
    {
        var first = await _h.OnlineAsync();

        first.Exit(1);
        await Eventually.TrueAsync(() => _h.Manager.Status is { State: TunnelState.Starting, RetryAt: not null });
        Assert.Equal(_h.Time.GetUtcNow() + TunnelManager.Backoff[0], _h.Manager.Status.RetryAt);
        Assert.Equal(TunnelProblem.AgentFailed, _h.Manager.Status.Problem);
        Assert.Single(_h.Launcher.Started);

        _h.Time.Advance(TunnelManager.Backoff[0]);
        var second = await _h.Launcher.NextStartAsync();
        Assert.NotSame(first, second);

        second.Exit(1);
        await Eventually.TrueAsync(() => _h.Manager.Status.RetryAt == _h.Time.GetUtcNow() + TunnelManager.Backoff[1], "the second restart waits longer");
        _h.Time.Advance(TunnelManager.Backoff[0]);
        await Task.Delay(100, Ct);
        Assert.Equal(2, _h.Launcher.Started.Count);
        _h.Time.Advance(TunnelManager.Backoff[1] - TunnelManager.Backoff[0]);
        var third = await _h.Launcher.NextStartAsync();
        third.Write(Started(NgrokUrl));
        await Eventually.TrueAsync(() => _h.Manager.Status.State == TunnelState.Online);
    }

    [Fact]
    public async Task A_refused_authtoken_stops_without_restarts()
    {
        await _h.SignInNgrokAsync();
        await _h.EnableRemoteAsync();
        _h.Launcher.OnStart = a =>
        {
            a.Write("""{"err":"authentication failed: The authtoken you specified is invalid.\r\n\r\nERR_NGROK_107\r\n","lvl":"eror","msg":"failed to reconnect session","obj":"tunnels.session"}""");
        };
        await _h.Manager.AttachAsync(Ct);

        await Eventually.TrueAsync(() => _h.Manager.Status is { State: TunnelState.Error, Problem: TunnelProblem.BadToken });
        Assert.True(_h.Launcher.Started[0].Killed);
        _h.Time.Advance(TimeSpan.FromMinutes(10));
        await Task.Delay(100, Ct);
        Assert.Single(_h.Launcher.Started);
    }

    [Fact]
    public async Task An_unsigned_agent_is_never_started()
    {
        _h.Verifier.Trusted = false;
        await _h.SignInNgrokAsync();
        await _h.EnableRemoteAsync();
        await _h.Manager.AttachAsync(Ct);

        await Eventually.TrueAsync(() => _h.Manager.Status is { State: TunnelState.Error, Problem: TunnelProblem.SignatureFailed });
        Assert.Empty(_h.Launcher.Started);
        Assert.Contains(_h.Verifier.Checked, c => c.Signer == PinnedSigners.Ngrok);
    }

    [Fact]
    public async Task The_signature_is_checked_before_every_start()
    {
        var first = await _h.OnlineAsync();
        var checks = _h.Verifier.Checked.Count;
        first.Exit(1);
        await Eventually.TrueAsync(() => _h.Manager.Status.RetryAt is not null);
        _h.Verifier.Trusted = false;
        _h.Time.Advance(TunnelManager.Backoff[0]);

        await Eventually.TrueAsync(() => _h.Manager.Status.Problem == TunnelProblem.SignatureFailed, "a binary replaced between starts is refused");
        Assert.True(_h.Verifier.Checked.Count > checks);
        Assert.Single(_h.Launcher.Started);
    }

    [Fact]
    public async Task A_different_url_is_not_taken_silently()
    {
        const string Stored = "https://old-name.ngrok-free.app";
        await _h.SignInNgrokAsync();
        await _h.Remote.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = Stored }, Ct);
        _h.Listener.Set(listening: true);
        _h.Launcher.OnStart = a => a.Write(Started(NgrokUrl));
        await _h.Manager.AttachAsync(Ct);

        await Eventually.TrueAsync(() => _h.Manager.Status.State == TunnelState.UrlChanged);
        Assert.Equal(NgrokUrl, _h.Manager.Status.PublicUrl);
        Assert.Equal(Stored, _h.Manager.Status.StoredUrl);
        Assert.Equal(Stored, _h.Remote.Current.PublicBaseUrl);

        await _h.Manager.AcceptReportedUrlAsync(Ct);
        Assert.Equal(NgrokUrl, _h.Remote.Current.PublicBaseUrl);
        Assert.Equal(TunnelState.Online, _h.Manager.Status.State);
        Assert.False(_h.Launcher.Started[0].Killed);
    }

    [Fact]
    public async Task Keeping_the_stored_url_stops_the_agent()
    {
        const string Stored = "https://old-name.ngrok-free.app";
        await _h.SignInNgrokAsync();
        await _h.Remote.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = Stored }, Ct);
        _h.Listener.Set(listening: true);
        _h.Launcher.OnStart = a => a.Write(Started(NgrokUrl));
        await _h.Manager.AttachAsync(Ct);
        await Eventually.TrueAsync(() => _h.Manager.Status.State == TunnelState.UrlChanged);

        await _h.Manager.KeepStoredUrlAsync(Ct);

        Assert.Equal(TunnelState.Stopped, _h.Manager.Status.State);
        Assert.Equal(Stored, _h.Remote.Current.PublicBaseUrl);
        Assert.True(_h.Launcher.Started[0].Killed);
    }

    [Fact]
    public async Task The_token_is_only_in_the_childs_environment_and_never_in_arguments_or_logs()
    {
        await _h.SignInNgrokAsync();
        await _h.EnableRemoteAsync();
        _h.Launcher.OnStart = a =>
        {
            // ngrok echoes a refused token in plain text before its JSON log starts.
            a.Write($"ERROR:  authentication failed: Your authtoken: {Token}");
            a.Write($$"""{"lvl":"eror","msg":"session closed","err":"bad token {{Token}}"}""");
        };
        await _h.Manager.AttachAsync(Ct);
        await Eventually.TrueAsync(() => _h.Manager.Status.State == TunnelState.Error);

        var launch = Assert.Single(_h.Launcher.Started).Launch;
        Assert.Equal(Token, launch.Environment[NgrokProvider.AuthtokenVariable]);
        Assert.DoesNotContain(launch.Arguments, a => a.Contains(Token, StringComparison.Ordinal));
        Assert.DoesNotContain(Token, launch.ToString(), StringComparison.Ordinal);
        Assert.Contains("NGROK_", launch.RemovedPrefixes);
        Assert.NotEmpty(_h.Logger.Lines);
        Assert.All(_h.Logger.Lines, l => Assert.DoesNotContain(Token, l, StringComparison.Ordinal));
        Assert.DoesNotContain(Token, _h.Manager.Status.Detail ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(Token, _h.Manager.Status.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Token, File.ReadAllText(_h.NgrokConfigPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stop_and_detach_kill_the_agent()
    {
        var agent = await _h.OnlineAsync();
        await _h.Manager.StopAsync(Ct);
        Assert.True(agent.Killed);
        Assert.Equal(TunnelState.Stopped, _h.Manager.Status.State);

        await _h.Manager.StartAsync(Ct);
        var again = await _h.Launcher.NextStartAsync();
        await _h.Manager.DetachAsync(Ct);
        Assert.True(again.Killed);
        Assert.Equal(TunnelState.Stopped, _h.Manager.Status.State);
    }

    [Fact]
    public async Task Without_a_token_or_an_agent_the_status_says_so()
    {
        await _h.Settings.SaveAsync(new TunnelOptions { Provider = TunnelProvider.Ngrok, NgrokPath = _h.NgrokPath }, Ct);
        await _h.Manager.AttachAsync(Ct);
        await Eventually.TrueAsync(() => _h.Manager.Status.State == TunnelState.NotSignedIn);

        await _h.Settings.SaveAsync(new TunnelOptions { Provider = TunnelProvider.Ngrok, NgrokPath = Path.Combine(Path.GetTempPath(), "no-such", "ngrok.exe") }, Ct);
        await Eventually.TrueAsync(() => _h.Manager.Status.State == TunnelState.NotInstalled);

        await _h.Settings.SaveAsync(new TunnelOptions(), Ct);
        await Eventually.TrueAsync(() => _h.Manager.Status.State == TunnelState.Manual);
        Assert.Empty(_h.Launcher.Started);
    }

    [Fact]
    public async Task Cloudflare_goes_online_at_its_configured_host_when_connected()
    {
        await _h.SetUpCloudflareAsync(port: 47822);
        await _h.Remote.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = "https://mcp.example.com" }, Ct);
        _h.Listener.Set(listening: true);
        _h.Launcher.OnStart = a => a.Write("2026-12-10T10:00:00Z INF Registered tunnel connection connIndex=0 connection=abc event=0 ip=198.41.200.13 location=hel01 protocol=quic");
        await _h.Manager.AttachAsync(Ct);

        await Eventually.TrueAsync(() => _h.Manager.Status.State == TunnelState.Online);
        Assert.Equal("https://mcp.example.com", _h.Manager.Status.PublicUrl);
        var launch = _h.Launcher.Started[0].Launch;
        Assert.Equal("cf-run-token", launch.Environment[CloudflareProvider.TokenVariable]);
        Assert.DoesNotContain(launch.Arguments, a => a.Contains("cf-run-token", StringComparison.Ordinal));
        Assert.Equal(["tunnel", "--no-autoupdate", "--config", Path.Combine(_h.ToolsDirectory, CloudflareProvider.ConfigFileName), "--loglevel", "info", "run"], launch.Arguments);
    }

    [Fact]
    public async Task Cloudflare_start_with_remote_access_off_stores_the_known_url_without_running()
    {
        await _h.SetUpCloudflareAsync(port: 47822);
        await _h.Manager.AttachAsync(Ct);
        await _h.Manager.StartAsync(Ct);

        Assert.Equal("https://mcp.example.com", _h.Remote.Current.PublicBaseUrl);
        Assert.Equal(TunnelState.Stopped, _h.Manager.Status.State);
        Assert.Empty(_h.Launcher.Started);
    }

    [Fact]
    public async Task A_cloudflare_tunnel_set_up_for_another_port_is_not_run()
    {
        await _h.SetUpCloudflareAsync(port: 50000);
        await _h.Remote.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = "https://mcp.example.com" }, Ct);
        _h.Listener.Set(listening: true);
        await _h.Manager.AttachAsync(Ct);

        await Eventually.TrueAsync(() => _h.Manager.Status is { State: TunnelState.Error, Problem: TunnelProblem.SetupOutdated });
        Assert.Empty(_h.Launcher.Started);
    }

    [Theory]
    [InlineData("Your authtoken: abc123", "Your authtoken: [hidden]")]
    [InlineData("token=abc def", "token=[hidden] def")]
    [InlineData("run with SECRETVALUE now", "run with [hidden] now")]
    public void Redaction_hides_the_token_and_token_like_values(string line, string expected) =>
        Assert.Equal(expected, TunnelManager.Redact(line, "SECRETVALUE"));

    /// <summary>A manager over fakes, with an ngrok.exe file to find and a fake clock.</summary>
    private sealed class Harness : IAsyncDisposable
    {
        private readonly TempSettings _temp = new();

        public Harness()
        {
            Directory.CreateDirectory(_temp.Paths.DataDirectory);
            NgrokPath = Path.Combine(_temp.Paths.DataDirectory, "ngrok.exe");
            File.WriteAllBytes(NgrokPath, [0x4D, 0x5A]);
            CloudflaredPath = Path.Combine(_temp.Paths.DataDirectory, "cloudflared.exe");
            File.WriteAllBytes(CloudflaredPath, [0x4D, 0x5A]);
            var locator = new AgentLocator(_temp.Paths, () => string.Empty, string.Empty, []);
            ToolsDirectory = locator.ToolsDirectory;
            Manager = new TunnelManager(
                Settings,
                Secrets,
                Remote,
                [Listener],
                [new NgrokProvider(locator), new CloudflareProvider(locator)],
                Verifier,
                Launcher,
                Time,
                Logger);
        }

        public InMemoryTunnelSettings Settings { get; } = new();

        public InMemoryTunnelSecrets Secrets { get; } = new();

        public InMemoryRemoteAccessSettings Remote { get; } = new();

        public FakeListener Listener { get; } = new();

        public FakeVerifier Verifier { get; } = new();

        public FakeLauncher Launcher { get; } = new();

        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero));

        public ListLogger<TunnelManager> Logger { get; } = new();

        public TunnelManager Manager { get; }

        public string NgrokPath { get; }

        public string CloudflaredPath { get; }

        public string ToolsDirectory { get; }

        public string NgrokConfigPath => Path.Combine(ToolsDirectory, NgrokProvider.ConfigFileName);

        public async Task SignInNgrokAsync()
        {
            await Settings.SaveAsync(new TunnelOptions { Provider = TunnelProvider.Ngrok, NgrokPath = NgrokPath }, Ct);
            await Secrets.SetAsync(TunnelSecretKind.NgrokAuthtoken, Token, Ct);
        }

        public async Task SetUpCloudflareAsync(int port)
        {
            await Settings.SaveAsync(new TunnelOptions
            {
                Provider = TunnelProvider.Cloudflare,
                CloudflaredPath = CloudflaredPath,
                Cloudflare = new CloudflareTunnelConfig("acc", "zone", "mcp.example.com", "1b2c3d4e-0000-4000-8000-000000000001", "local-mcp-pc", port),
            });
            await Secrets.SetAsync(TunnelSecretKind.CloudflareRunToken, "cf-run-token", Ct);
        }

        public Task EnableRemoteAsync()
        {
            Listener.Set(listening: true);
            return Remote.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = NgrokUrl }, Ct);
        }

        /// <summary>Signed in, remote access on and listening, the agent online at <see cref="NgrokUrl"/>.</summary>
        public async Task<FakeAgent> OnlineAsync()
        {
            await SignInNgrokAsync();
            await EnableRemoteAsync();
            Launcher.OnStart = a => a.Write(Started(NgrokUrl));
            await Manager.AttachAsync(Ct);
            var agent = await Launcher.NextStartAsync();
            await Eventually.TrueAsync(() => Manager.Status.State == TunnelState.Online);
            Launcher.OnStart = null;
            return agent;
        }

        public async ValueTask DisposeAsync()
        {
            await Manager.DisposeAsync();
            _temp.Dispose();
        }
    }
}
