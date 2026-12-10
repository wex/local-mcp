using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Tests.Profiles;
using LocalMcp.Core.Tunnels;
using LocalMcp.Testing;

namespace LocalMcp.Core.Tests.Tunnels;

/// <summary>Cloudflare setup against a fake Cloudflare API, the cloudflared download against a fake GitHub, and the winget install.</summary>
public sealed class TunnelSetupTests : IDisposable
{
    private const string ApiToken = "cf-api-token-SECRET-0123456789";
    private const string RunToken = "eyJhIjoiYWNjIiwidCI6InRpZCIsInMiOiJzZWNyZXQifQ==";
    private const string TunnelId = "c1744f8b-faa1-48a4-9e5c-02ac921467fa";

    private readonly TempSettings _temp = new();
    private readonly InMemoryTunnelSettings _settings = new();
    private readonly InMemoryTunnelSecrets _secrets = new();
    private readonly InMemoryRemoteAccessSettings _remote = new();
    private readonly FakeVerifier _verifier = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private static string Ok(string result) => $$"""{"success":true,"errors":[],"messages":[],"result":{{result}}}""";

    /// <summary>A Cloudflare API with one zone (example.com in account acc-1) and what the test says about tunnels and DNS.</summary>
    private static FakeHttpHandler Cloudflare(string? existingTunnel = null, string? existingDns = null, HttpStatusCode zoneStatus = HttpStatusCode.OK) =>
        new((request, body) =>
        {
            var path = request.RequestUri!.PathAndQuery;
            return (request.Method.Method, path) switch
            {
                ("GET", var p) when p.StartsWith("/client/v4/zones?name=example.com", StringComparison.Ordinal) && zoneStatus != HttpStatusCode.OK =>
                    FakeHttpHandler.Json("""{"success":false,"errors":[{"code":9109,"message":"Invalid access token"}],"result":null}""", zoneStatus),
                ("GET", var p) when p.StartsWith("/client/v4/zones?name=example.com", StringComparison.Ordinal) =>
                    FakeHttpHandler.Json(Ok("""[{"id":"zone-1","name":"example.com","account":{"id":"acc-1","name":"Me"}}]""")),
                ("GET", var p) when p.StartsWith("/client/v4/zones?name=", StringComparison.Ordinal) => FakeHttpHandler.Json(Ok("[]")),
                ("GET", var p) when p.StartsWith("/client/v4/accounts/acc-1/cfd_tunnel?", StringComparison.Ordinal) =>
                    FakeHttpHandler.Json(Ok(existingTunnel is null ? "[]" : $$"""[{"id":"{{existingTunnel}}","name":"{{TunnelSetup.TunnelName()}}","deleted_at":null}]""")),
                ("POST", "/client/v4/accounts/acc-1/cfd_tunnel") => FakeHttpHandler.Json(Ok($$"""{"id":"{{TunnelId}}","name":"x"}""")),
                ("PUT", var p) when p.EndsWith("/configurations", StringComparison.Ordinal) => FakeHttpHandler.Json(Ok("{}")),
                ("GET", var p) when p.StartsWith("/client/v4/zones/zone-1/dns_records?", StringComparison.Ordinal) =>
                    FakeHttpHandler.Json(Ok(existingDns ?? "[]")),
                ("POST", "/client/v4/zones/zone-1/dns_records") => FakeHttpHandler.Json(Ok("""{"id":"dns-1"}""")),
                ("GET", var p) when p.EndsWith("/token", StringComparison.Ordinal) => FakeHttpHandler.Json(Ok($"\"{RunToken}\"")),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        });

    private TunnelSetup Setup(FakeHttpHandler cloudflare, FakeHttpHandler? github = null, FakeRunner? runner = null)
    {
        var locator = new AgentLocator(_temp.Paths, () => string.Empty, string.Empty, []);
        return new TunnelSetup(
            _settings,
            _secrets,
            _remote,
            [new NgrokProvider(locator), new CloudflareProvider(locator)],
            _verifier,
            runner ?? new FakeRunner(),
            new CloudflareApi(new HttpClient(cloudflare)),
            new CloudflaredDownloader(new HttpClient(github ?? new FakeHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound))), locator, _verifier));
    }

    [Fact]
    public async Task Setup_creates_the_tunnel_route_and_dns_and_keeps_only_the_run_token()
    {
        var api = Cloudflare();
        await _remote.SaveAsync(new RemoteAccessOptions { Port = 47999 }, Ct);

        var config = await Setup(api).SetUpCloudflareAsync(ApiToken, " MCP.Example.com ", Ct);

        Assert.Equal(new CloudflareTunnelConfig("acc-1", "zone-1", "mcp.example.com", TunnelId, TunnelSetup.TunnelName(), 47999), config);
        Assert.Equal(config, _settings.Current.Cloudflare);
        Assert.Equal(TunnelProvider.Cloudflare, _settings.Current.Provider);
        Assert.Equal(RunToken, await _secrets.GetAsync(TunnelSecretKind.CloudflareRunToken, Ct));
        Assert.False(await _secrets.HasAsync(TunnelSecretKind.NgrokAuthtoken, Ct));

        var requests = api.Requests.ToArray();
        var create = requests.Single(r => r.Request.Method == HttpMethod.Post && r.Request.RequestUri!.AbsolutePath.EndsWith("/cfd_tunnel", StringComparison.Ordinal));
        Assert.Equal("cloudflare", (string?)JsonNode.Parse(create.Body!)!["config_src"]);
        var ingress = JsonNode.Parse(requests.Single(r => r.Request.Method == HttpMethod.Put).Body!)!["config"]!["ingress"]!.AsArray();
        Assert.Equal("mcp.example.com", (string?)ingress[0]!["hostname"]);
        Assert.Equal("http://127.0.0.1:47999", (string?)ingress[0]!["service"]);
        Assert.Equal("http_status:404", (string?)ingress[1]!["service"]);
        var dns = JsonNode.Parse(requests.Single(r => r.Request.RequestUri!.AbsolutePath.EndsWith("/dns_records", StringComparison.Ordinal) && r.Request.Method == HttpMethod.Post).Body!)!;
        Assert.Equal("CNAME", (string?)dns["type"]);
        Assert.Equal($"{TunnelId}.cfargotunnel.com", (string?)dns["content"]);
        Assert.True((bool)dns["proxied"]!);

        // The API token travels only in the Authorization header, never in a URL or a body.
        Assert.All(requests, r =>
        {
            Assert.Equal("Bearer", r.Request.Headers.Authorization!.Scheme);
            Assert.Equal(ApiToken, r.Request.Headers.Authorization.Parameter);
            Assert.DoesNotContain(ApiToken, r.Request.RequestUri!.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(ApiToken, r.Body ?? string.Empty, StringComparison.Ordinal);
        });
        Assert.DoesNotContain(ApiToken, _settings.Current.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Setup_reuses_the_apps_tunnel_and_a_dns_record_that_already_points_at_it()
    {
        var api = Cloudflare(existingTunnel: "existing-id", existingDns: """[{"type":"CNAME","name":"mcp.example.com","content":"existing-id.cfargotunnel.com"}]""");
        var config = await Setup(api).SetUpCloudflareAsync(ApiToken, "mcp.example.com", Ct);

        Assert.Equal("existing-id", config.TunnelId);
        Assert.DoesNotContain(api.Requests, r => r.Request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Setup_never_overwrites_a_dns_record_of_the_user()
    {
        var api = Cloudflare(existingDns: """[{"type":"A","name":"mcp.example.com","content":"203.0.113.7"}]""");
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => Setup(api).SetUpCloudflareAsync(ApiToken, "mcp.example.com", Ct));

        Assert.Equal(ErrorCode.ConnectionFailed, ex.Code);
        Assert.Contains("already has a DNS record", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(api.Requests, r => r.Request.Method == HttpMethod.Post && r.Request.RequestUri!.AbsolutePath.EndsWith("/dns_records", StringComparison.Ordinal));
        Assert.False(await _secrets.HasAsync(TunnelSecretKind.CloudflareRunToken, Ct));
        Assert.Null(_settings.Current.Cloudflare);
    }

    [Fact]
    public async Task A_refused_api_token_gives_cloudflares_reason_without_the_token()
    {
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => Setup(Cloudflare(zoneStatus: HttpStatusCode.Forbidden)).SetUpCloudflareAsync(ApiToken, "mcp.example.com", Ct));

        Assert.Contains("Invalid access token (9109)", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Zone Read", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ApiToken, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("example")]
    [InlineData("https://mcp.example.com")]
    [InlineData("*.example.com")]
    public async Task A_bad_host_name_is_refused_before_any_request(string host)
    {
        var api = Cloudflare();
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => Setup(api).SetUpCloudflareAsync(ApiToken, host, Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task A_domain_not_on_the_account_is_explained()
    {
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => Setup(Cloudflare()).SetUpCloudflareAsync(ApiToken, "mcp.other.org", Ct));
        Assert.Contains("No Cloudflare zone", ex.Message, StringComparison.Ordinal);
    }

    // ---- cloudflared download ----------------------------------------------------------

    private static readonly byte[] Binary = [0x4D, 0x5A, 1, 2, 3, 4, 5, 6, 7, 8];

    private static FakeHttpHandler GitHub(string? digest, string? notesHash, string? link = null) => new((request, _) =>
    {
        var asset = CloudflaredDownloader.AssetName;
        if (request.RequestUri == CloudflaredDownloader.LatestReleaseApi)
        {
            Assert.Contains("local-mcp", request.Headers.UserAgent.ToString(), StringComparison.Ordinal);
            var release = new JsonObject
            {
                ["tag_name"] = "2026.12.0",
                ["body"] = notesHash is null ? "No checksums." : $"SHA256 Checksums:\n```\ncloudflared-darwin-arm64.tgz: {new string('a', 64)}\n{asset}: {notesHash}\n```",
                ["assets"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["name"] = asset,
                        ["size"] = Binary.Length,
                        ["browser_download_url"] = link ?? $"{CloudflaredDownloader.DownloadPrefix}2026.12.0/{asset}",
                        ["digest"] = digest,
                    },
                },
            };
            return FakeHttpHandler.Json(release.ToJsonString());
        }

        return request.RequestUri!.AbsolutePath.EndsWith(asset, StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Binary) }
            : new HttpResponseMessage(HttpStatusCode.NotFound);
    });

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private string Downloaded => new AgentLocator(_temp.Paths, () => string.Empty, string.Empty, []).DownloadedCloudflared;

    [Fact]
    public async Task Cloudflared_is_downloaded_when_its_published_hash_and_signature_match()
    {
        var path = await Setup(Cloudflare(), GitHub("sha256:" + Sha(Binary), Sha(Binary))).DownloadCloudflaredAsync(null, Ct);

        Assert.Equal(Downloaded, path);
        Assert.Equal(Binary, File.ReadAllBytes(path));
        Assert.Contains(_verifier.Checked, c => c.Signer == PinnedSigners.Cloudflare);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_download_that_does_not_match_its_published_hash_is_deleted(bool wrongDigest, bool wrongNotes)
    {
        var wrong = new string('0', 64);
        var github = GitHub(wrongDigest ? "sha256:" + wrong : null, wrongNotes ? wrong : null);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => Setup(Cloudflare(), github).DownloadCloudflaredAsync(null, Ct));

        Assert.Contains("SHA-256", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Downloaded));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(Downloaded)!));
    }

    [Fact]
    public async Task An_unsigned_download_is_deleted()
    {
        _verifier.Trusted = false;
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => Setup(Cloudflare(), GitHub(null, Sha(Binary))).DownloadCloudflaredAsync(null, Ct));

        Assert.Contains("signature", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Downloaded));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(Downloaded)!));
    }

    [Fact]
    public async Task A_download_from_anywhere_but_cloudflares_releases_is_refused()
    {
        var github = GitHub(null, null, link: "https://example.com/cloudflared-windows-amd64.exe");
        await Assert.ThrowsAsync<LocalMcpException>(() => Setup(Cloudflare(), github).DownloadCloudflaredAsync(null, Ct));
        Assert.DoesNotContain(github.Requests, r => r.Request.RequestUri!.Host == "example.com");
    }

    // ---- winget ------------------------------------------------------------------------

    [Fact]
    public async Task Install_runs_winget_for_the_ngrok_package_visibly()
    {
        var runner = new FakeRunner { ExitCode = 0 };
        Assert.Equal(0, await Setup(Cloudflare(), runner: runner).InstallNgrokAsync(Ct));

        var (file, args) = Assert.Single(runner.Runs);
        Assert.EndsWith("winget.exe", file, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["install", "--id", "Ngrok.Ngrok", "-e", "--wait"], args);
    }

    [Fact]
    public void Finding_an_agent_reports_its_signature()
    {
        var setup = Setup(Cloudflare());
        Assert.Equal(new TunnelAgentInfo(TunnelProvider.Ngrok, null, null, "ngrok.exe was not found."), setup.FindAgent(TunnelProvider.Ngrok));

        var locator = new AgentLocator(_temp.Paths, () => string.Empty, string.Empty, []);
        Directory.CreateDirectory(Path.GetDirectoryName(locator.DownloadedCloudflared)!);
        File.WriteAllBytes(locator.DownloadedCloudflared, Binary);
        var found = setup.FindAgent(TunnelProvider.Cloudflare);
        Assert.True(found.IsUsable);
        Assert.Equal(PinnedSigners.Cloudflare, found.Signer);

        _verifier.Trusted = false;
        Assert.False(setup.FindAgent(TunnelProvider.Cloudflare).IsUsable);
    }

    private sealed class FakeRunner : IVisibleCommandRunner
    {
        public int ExitCode { get; set; }

        public List<(string File, IReadOnlyList<string> Args)> Runs { get; } = [];

        public Task<int> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            Runs.Add((fileName, arguments));
            return Task.FromResult(ExitCode);
        }
    }
}
