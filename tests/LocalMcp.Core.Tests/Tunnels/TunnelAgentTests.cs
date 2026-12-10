using System.Diagnostics;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Tests.Profiles;
using LocalMcp.Core.Tunnels;

namespace LocalMcp.Core.Tests.Tunnels;

/// <summary>The providers' launch and log reading, finding agents, the signature check and the real job-object launcher with a fake agent.</summary>
public sealed class TunnelAgentTests : IDisposable
{
    private const string Token = "fake-authtoken-0123456789";

    private readonly TempSettings _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private AgentLocator Locator(string? path = "", string local = "") => new(_temp.Paths, () => path, local, []);

    // ---- ngrok -------------------------------------------------------------------------

    [Fact]
    public void Ngrok_starts_with_the_app_config_json_log_and_the_token_only_in_the_environment()
    {
        var ngrok = new NgrokProvider(Locator());
        var launch = ngrok.BuildLaunch(new TunnelOptions { Provider = TunnelProvider.Ngrok }, @"C:\Tools\ngrok.exe", Token, 47822);

        Assert.Equal(@"C:\Tools\ngrok.exe", launch.FileName);
        Assert.Equal(["http", "127.0.0.1:47822", "--config", ngrok.ConfigPath, "--log", "stdout", "--log-format", "json", "--inspect=false"], launch.Arguments);
        Assert.Equal(Token, Assert.Single(launch.Environment).Value);
        Assert.Equal(NgrokProvider.AuthtokenVariable, launch.Environment.Keys.Single());
        var config = File.ReadAllText(ngrok.ConfigPath);
        Assert.Contains("web_addr: false", config, StringComparison.Ordinal);
        Assert.Contains("update_check: false", config, StringComparison.Ordinal);
        Assert.DoesNotContain("authtoken", config, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Token, launch.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Ngrok_asks_for_a_configured_domain()
    {
        var launch = new NgrokProvider(Locator()).BuildLaunch(new TunnelOptions { NgrokDomain = "quiet-fox.ngrok-free.app" }, @"C:\ngrok.exe", Token, 50000);
        Assert.Equal(["--url", "https://quiet-fox.ngrok-free.app"], launch.Arguments.TakeLast(2));
        Assert.Contains("127.0.0.1:50000", launch.Arguments);
    }

    [Theory]
    [InlineData("""{"addr":"http://127.0.0.1:47822","lvl":"info","msg":"started tunnel","name":"command_line","obj":"tunnels","url":"https://Quiet-Fox.ngrok-free.app/"}""", "https://quiet-fox.ngrok-free.app")]
    [InlineData("""{"lvl":"info","msg":"started tunnel","url":"https://abc.ngrok.app"}""", "https://abc.ngrok.app")]
    public void Ngrok_reports_its_public_url(string line, string url) =>
        Assert.Equal(new AgentEvent.UrlReported(url), new NgrokProvider(Locator()).Parse(line));

    [Theory]
    [InlineData("""{"lvl":"info","msg":"client session established","obj":"tunnels.session"}""")]
    [InlineData("""{"lvl":"info","msg":"started tunnel","url":"tcp://0.tcp.ngrok.io:1234"}""")]
    [InlineData("""{"lvl":"warn","msg":"failed to check for update","err":"<nil>"}""")]
    [InlineData("t=2026 lvl=info msg=\"open config file\"")]
    public void Ngrok_lines_that_do_not_matter_are_ignored(string line) =>
        Assert.Null(new NgrokProvider(Locator()).Parse(line));

    [Theory]
    [InlineData("""{"lvl":"eror","msg":"session closing","err":"authentication failed: Your account is limited to 1 simultaneous ngrok agent sessions.\r\n\r\nERR_NGROK_108\r\n"}""", TunnelProblem.UrlInUse, true)]
    [InlineData("""{"lvl":"eror","msg":"session closing","err":"The authtoken you specified does not look like a proper ngrok authtoken.\r\nERR_NGROK_105"}""", TunnelProblem.BadToken, true)]
    [InlineData("ERROR:  authentication failed: Usage of ngrok requires a verified account and authtoken. ERR_NGROK_4018", TunnelProblem.BadToken, true)]
    [InlineData("""{"lvl":"eror","msg":"start tunnel","err":"The endpoint 'https://quiet-fox.ngrok-free.app' is already online. ERR_NGROK_334"}""", TunnelProblem.UrlInUse, true)]
    [InlineData("""{"lvl":"eror","msg":"start tunnel","err":"You must reserve a domain before using it. ERR_NGROK_320"}""", TunnelProblem.DomainNotAllowed, true)]
    [InlineData("""{"lvl":"eror","msg":"session closing","err":"Your account has exceeded its monthly data transfer quota."}""", TunnelProblem.Quota, true)]
    [InlineData("""{"lvl":"eror","msg":"heartbeat timeout, terminating session","err":"heartbeat timeout"}""", TunnelProblem.AgentFailed, false)]
    public void Ngrok_errors_are_classified(string line, TunnelProblem problem, bool fatal)
    {
        var failed = Assert.IsType<AgentEvent.Failed>(new NgrokProvider(Locator()).Parse(line));
        Assert.Equal(problem, failed.Problem);
        Assert.Equal(fatal, failed.Fatal);
    }

    // ---- cloudflared -------------------------------------------------------------------

    [Fact]
    public void Cloudflared_runs_with_the_token_in_the_environment_and_an_app_config()
    {
        var cf = new CloudflareProvider(Locator());
        var launch = cf.BuildLaunch(new TunnelOptions(), @"C:\cloudflared.exe", Token, 47822);
        Assert.Equal(Token, launch.Environment[CloudflareProvider.TokenVariable]);
        Assert.DoesNotContain(launch.Arguments, a => a.Contains(Token, StringComparison.Ordinal));
        Assert.Contains("TUNNEL_", launch.RemovedPrefixes);
        Assert.Contains("no-autoupdate", File.ReadAllText(cf.ConfigPath), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("2026-12-10T10:00:00Z INF Registered tunnel connection connIndex=0 connection=x event=0 ip=1.2.3.4 location=hel01 protocol=quic", "connected")]
    [InlineData("""{"level":"info","connIndex":1,"message":"Registered tunnel connection"}""", "connected")]
    [InlineData("2026-12-10T10:00:00Z ERR Couldn't start tunnel error=\"Provided Tunnel token is not valid.\"", "bad token")]
    [InlineData("2026-12-10T10:00:00Z ERR failed to serve tunnel connection error=\"timeout\"", "error")]
    [InlineData("2026-12-10T10:00:00Z INF Starting tunnel tunnelID=abc", "none")]
    public void Cloudflared_lines_are_read(string line, string expected)
    {
        var result = new CloudflareProvider(Locator()).Parse(line);
        switch (expected)
        {
            case "connected":
                Assert.IsType<AgentEvent.Connected>(result);
                break;
            case "bad token":
                Assert.Equal(TunnelProblem.BadToken, Assert.IsType<AgentEvent.Failed>(result).Problem);
                break;
            case "error":
                Assert.False(Assert.IsType<AgentEvent.Failed>(result).Fatal);
                break;
            default:
                Assert.Null(result);
                break;
        }
    }

    // ---- Finding agents ----------------------------------------------------------------

    [Fact]
    public void Agents_are_found_in_the_configured_path_then_path_then_winget_links()
    {
        // Agent paths are Windows paths (.exe, %LOCALAPPDATA%\Microsoft\WinGet\Links).
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Tunnel agents run only on Windows.");
        var root = Path.Combine(_temp.Paths.DataDirectory, "find");
        var onPath = Path.Combine(root, "bin");
        var local = Path.Combine(root, "local");
        var links = Path.Combine(local, "Microsoft", "WinGet", "Links");
        Directory.CreateDirectory(onPath);
        Directory.CreateDirectory(links);
        File.WriteAllText(Path.Combine(links, "ngrok.exe"), "x");

        var locator = Locator($"relative-dir;{onPath};", local);
        Assert.Equal(Path.Combine(links, "ngrok.exe"), locator.Find("ngrok.exe", null, [], null));

        File.WriteAllText(Path.Combine(onPath, "ngrok.exe"), "x");
        Assert.Equal(Path.Combine(onPath, "ngrok.exe"), locator.Find("ngrok.exe", null, [], null));

        var configured = Path.Combine(root, "mine", "ngrok.exe");
        Assert.Null(locator.Find("ngrok.exe", configured, [], null));
        Directory.CreateDirectory(Path.GetDirectoryName(configured)!);
        File.WriteAllText(configured, "x");
        Assert.Equal(configured, locator.Find("ngrok.exe", configured, [], null));
    }

    [Fact]
    public void The_downloaded_cloudflared_comes_first()
    {
        var locator = Locator();
        Assert.Null(new CloudflareProvider(locator).Locate(new TunnelOptions()));
        Directory.CreateDirectory(Path.GetDirectoryName(locator.DownloadedCloudflared)!);
        File.WriteAllText(locator.DownloadedCloudflared, "x");
        Assert.Equal(locator.DownloadedCloudflared, new CloudflareProvider(locator).Locate(new TunnelOptions()));
    }

    // ---- Authenticode ------------------------------------------------------------------

    private static void RequireWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "Authenticode and job objects exist only on Windows.");

    /// <summary>A Microsoft-signed file with an embedded signature: the runtime's own CoreLib.</summary>
    private static string SignedByMicrosoft => typeof(object).Assembly.Location;

    [Fact]
    public void An_unsigned_program_is_refused()
    {
        RequireWindows();
        var path = Path.Combine(_temp.Paths.DataDirectory, "ngrok.exe");
        Directory.CreateDirectory(_temp.Paths.DataDirectory);
        File.Copy(typeof(TunnelAgentTests).Assembly.Location, path);

        var check = new WinTrustVerifier(checkRevocation: false).Verify(path, PinnedSigners.Ngrok);

        Assert.False(check.IsTrusted);
        Assert.Contains("no Authenticode signature", check.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_valid_signature_from_another_signer_is_refused_and_the_pinned_one_accepted()
    {
        RequireWindows();
        var verifier = new WinTrustVerifier(checkRevocation: false);

        var other = verifier.Verify(SignedByMicrosoft, PinnedSigners.Ngrok);
        Assert.False(other.IsTrusted);
        Assert.NotNull(other.Signer);
        Assert.NotEqual(PinnedSigners.Ngrok, other.Signer);
        Assert.Contains("not by \"ngrok, Inc.\"", other.Problem, StringComparison.Ordinal);

        // The runtime's own signer (".NET" or "Microsoft Corporation", depending on the build), pinned, is accepted.
        var pinned = verifier.Verify(SignedByMicrosoft, other.Signer);
        Assert.True(pinned.IsTrusted, pinned.Problem);
        Assert.Equal(other.Signer, pinned.Signer);

        // Pinning is exact: a different case is another signer.
        Assert.False(verifier.Verify(SignedByMicrosoft, other.Signer.ToUpperInvariant() + " ").IsTrusted);
    }

    [Fact]
    public void A_signed_program_changed_after_signing_is_refused()
    {
        RequireWindows();
        Directory.CreateDirectory(_temp.Paths.DataDirectory);
        var path = Path.Combine(_temp.Paths.DataDirectory, "tampered.dll");
        var bytes = File.ReadAllBytes(SignedByMicrosoft);
        bytes[bytes.Length / 2] ^= 0xFF;
        File.WriteAllBytes(path, bytes);

        var signer = new WinTrustVerifier(checkRevocation: false).Verify(SignedByMicrosoft, "?").Signer!;
        var check = new WinTrustVerifier(checkRevocation: false).Verify(path, signer);
        Assert.False(check.IsTrusted);
    }

    // ---- The real launcher with a fake agent ------------------------------------------

    /// <summary>
    /// A batch file standing in for ngrok: it records its arguments and whether it got the token,
    /// prints ngrok-style JSON log lines, then waits (a child <c>ping</c>, so the job object's
    /// kill-on-close is tested on a process the agent started).
    /// </summary>
    private string FakeNgrok()
    {
        Directory.CreateDirectory(_temp.Paths.DataDirectory);
        var path = Path.Combine(_temp.Paths.DataDirectory, "fake-ngrok.cmd");
        File.WriteAllText(path, string.Join("\r\n",
            "@echo off",
            "echo %*> \"%~dp0args.txt\"",
            "echo %NGROK_AUTHTOKEN%> \"%~dp0env.txt\"",
            "echo %NGROK_OTHER%> \"%~dp0inherited.txt\"",
            "echo {\"lvl\":\"info\",\"msg\":\"no configuration paths supplied\"}",
            "echo {\"addr\":\"http://127.0.0.1:47822\",\"lvl\":\"info\",\"msg\":\"started tunnel\",\"url\":\"https://fake.ngrok-free.app\"}",
            "ping -n 60 127.0.0.1 > nul",
            string.Empty));
        return path;
    }

    [Fact]
    public async Task The_launcher_runs_the_agent_with_the_token_in_its_environment_and_reads_its_log()
    {
        RequireWindows();
        var agentPath = FakeNgrok();
        Environment.SetEnvironmentVariable("NGROK_OTHER", "inherited-value");
        try
        {
            var launch = new NgrokProvider(Locator()).BuildLaunch(new TunnelOptions(), agentPath, Token, 47822);
            await using var agent = new JobAgentLauncher().Start(launch);

            var lines = new List<string>();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await foreach (var line in agent.Lines.ReadAllAsync(cts.Token))
            {
                lines.Add(line);
                if (line.Contains("started tunnel", StringComparison.Ordinal))
                {
                    break;
                }
            }

            Assert.Equal(new AgentEvent.UrlReported("https://fake.ngrok-free.app"), new NgrokProvider(Locator()).Parse(lines[^1]));
            var dir = Path.GetDirectoryName(agentPath)!;
            Assert.Equal(Token, File.ReadAllText(Path.Combine(dir, "env.txt")).Trim());
            var args = File.ReadAllText(Path.Combine(dir, "args.txt"));
            Assert.Contains("127.0.0.1:47822", args, StringComparison.Ordinal);
            Assert.DoesNotContain(Token, args, StringComparison.Ordinal);
            Assert.DoesNotContain("inherited-value", File.ReadAllText(Path.Combine(dir, "inherited.txt")), StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NGROK_OTHER", null);
        }
    }

    [Fact]
    public async Task Killing_the_agent_ends_it_and_what_it_started()
    {
        RequireWindows();
        var agentPath = FakeNgrok();
        var before = Process.GetProcessesByName("PING").Select(p => p.Id).ToHashSet();
        var agent = new JobAgentLauncher().Start(new AgentLaunch(agentPath, [], new Dictionary<string, string>(), []));
        await Eventually.TrueAsync(() => Process.GetProcessesByName("PING").Any(p => !before.Contains(p.Id)), "the fake agent starts its child");
        var child = Process.GetProcessesByName("PING").First(p => !before.Contains(p.Id));

        agent.Kill();
        await agent.Exited.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await Eventually.TrueAsync(() => { child.Refresh(); return child.HasExited; }, "the job object kills the agent's child too");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var _ in agent.Lines.ReadAllAsync(cts.Token))
        {
        }

        await agent.DisposeAsync();
    }

    [Fact]
    public void A_missing_program_cannot_be_started()
    {
        RequireWindows();
        var missing = Path.Combine(_temp.Paths.DataDirectory, "nothing.exe");
        Assert.Throws<InvalidOperationException>(() => new JobAgentLauncher().Start(new AgentLaunch(missing, [], new Dictionary<string, string>(), [])));
    }
}
