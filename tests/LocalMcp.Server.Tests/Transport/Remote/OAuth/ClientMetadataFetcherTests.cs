using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using LocalMcp.Server.Transport.Remote.OAuth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LocalMcp.Server.Tests.Transport.Remote.OAuth;

public sealed class ClientMetadataFetcherTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("104.18.32.47", true)]
    [InlineData("2606:4700::6810:84e5", true)]
    [InlineData("::ffff:8.8.8.8", true)]
    [InlineData("2002:0808:0808::1", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("127.255.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("192.0.2.1", false)]
    [InlineData("198.18.0.1", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::1", false)]
    [InlineData("::", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("fd12:3456::1", false)]
    [InlineData("ff02::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("::ffff:169.254.169.254", false)]
    [InlineData("64:ff9b::a00:1", false)]
    [InlineData("2002:0a00:0001::1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("2001::1", false)]
    public void Only_public_unicast_addresses_are_allowed(string address, bool allowed) =>
        Assert.Equal(allowed, PublicAddress.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("https://chatgpt.com/oauth/client.json", null)]
    [InlineData("https://claude.ai/oauth/claude-code-client-metadata", null)]
    [InlineData("http://chatgpt.com/oauth/client.json", "https")]
    [InlineData("https://chatgpt.com", "path")]
    [InlineData("https://chatgpt.com/", "path")]
    [InlineData("https://chatgpt.com:8443/client.json", "port")]
    [InlineData("https://user:pw@chatgpt.com/client.json", "user info")]
    [InlineData("https://chatgpt.com/client.json?x=1", "query")]
    [InlineData("https://chatgpt.com/client.json#f", "query")]
    [InlineData("https://chatgpt.com/a/../client.json", "dot segments")]
    [InlineData("https://chatgpt.com/a/./client.json", "dot segments")]
    [InlineData("https://chatgpt.com/a/%2e%2e/client.json", "dot segments")]
    [InlineData("file:///c:/x.json", "https")]
    public void Client_id_urls_must_have_the_documented_shape(string url, string? problem)
    {
        var found = ClientMetadataFetcher.CheckUrl(url);
        if (problem is null)
        {
            Assert.Null(found);
        }
        else
        {
            Assert.Contains(problem, found, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("""{"client_id":"https://c.example/m.json","redirect_uris":["https://claude.ai/cb"]}""", null)]
    [InlineData("""{"client_id":"https://c.example/m.json","redirect_uris":["https://claude.ai/cb"],"token_endpoint_auth_methods_supported":["none","private_key_jwt"],"token_endpoint_auth_method":"private_key_jwt"}""", null)]
    [InlineData("""{"client_id":"https://c.example/other.json","redirect_uris":["https://claude.ai/cb"]}""", "does not match")]
    [InlineData("""{"redirect_uris":["https://claude.ai/cb"]}""", "does not match")]
    [InlineData("""{"client_id":"https://c.example/m.json"}""", "no redirect_uris")]
    [InlineData("""{"client_id":"https://c.example/m.json","redirect_uris":[]}""", "too many")]
    [InlineData("""{"client_id":"https://c.example/m.json","redirect_uris":[1]}""", "invalid redirect")]
    [InlineData("""{"client_id":"https://c.example/m.json","redirect_uris":["https://claude.ai/cb"],"client_secret":"s"}""", "secret")]
    [InlineData("""{"client_id":"https://c.example/m.json","redirect_uris":["https://claude.ai/cb"],"token_endpoint_auth_method":"client_secret_basic"}""", "public client")]
    [InlineData("""{"client_id":"https://c.example/m.json","redirect_uris":["https://claude.ai/cb"],"token_endpoint_auth_methods_supported":["private_key_jwt"]}""", "public client")]
    [InlineData("""{"client_id":"https://c.example/m.json","redirect_uris":["https://claude.ai/cb"],"grant_types":["client_credentials"]}""", "authorization code")]
    [InlineData("""["not an object"]""", "not a JSON object")]
    [InlineData("""{"client_id":""", "not valid JSON")]
    public void Documents_are_validated(string json, string? problem)
    {
        var result = ClientMetadataFetcher.Parse("https://c.example/m.json", Encoding.UTF8.GetBytes(json));
        if (problem is null)
        {
            Assert.Null(result.Problem);
            Assert.Equal(["https://claude.ai/cb"], result.Metadata!.RedirectUris);
        }
        else
        {
            Assert.Null(result.Metadata);
            Assert.Contains(problem, result.Problem, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("https://127.0.0.1/client.json")]
    [InlineData("https://[::1]/client.json")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://10.0.0.5/client.json")]
    [InlineData("https://192.168.0.10/client.json")]
    [InlineData("https://localhost/client.json")]
    public async Task Private_and_loopback_hosts_are_refused_before_connecting(string url)
    {
        using var fetcher = new ClientMetadataFetcher(TimeProvider.System);
        var result = await fetcher.GetAsync(url, Ct);
        Assert.Null(result.Metadata);
        Assert.Contains("not a public address", result.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_name_that_resolves_to_a_private_address_is_refused_even_with_a_public_one()
    {
        var resolved = 0;
        using var fetcher = new ClientMetadataFetcher(TimeProvider.System, new ClientMetadataFetcherOptions
        {
            Resolve = (_, _) =>
            {
                resolved++;
                return Task.FromResult(new[] { IPAddress.Parse("93.184.215.14"), IPAddress.Parse("10.0.0.1") });
            },
        });

        var result = await fetcher.GetAsync("https://rebind.example/client.json", Ct);

        Assert.Equal(1, resolved);
        Assert.Contains("not a public address", result.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_valid_document_is_fetched_over_tls_and_cached()
    {
        await using var server = await DocumentServer.StartAsync();
        using var fetcher = server.Fetcher();
        var url = server.Url("/client.json");
        server.Respond = async context =>
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync($$"""{"client_id":"{{url}}","client_name":"Test","redirect_uris":["https://claude.ai/api/mcp/auth_callback"]}""", Ct);
        };

        var result = await fetcher.GetAsync(url, Ct);
        Assert.Null(result.Problem);
        Assert.Equal("Test", result.Metadata!.ClientName);

        await fetcher.GetAsync(url, Ct);
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public async Task An_oversized_document_is_refused()
    {
        await using var server = await DocumentServer.StartAsync();
        using var fetcher = server.Fetcher();
        server.Respond = async context =>
        {
            // No Content-Length (chunked), so the cap applies while reading.
            await context.Response.Body.WriteAsync(new byte[70 * 1024], Ct);
        };

        var result = await fetcher.GetAsync(server.Url("/big.json"), Ct);

        Assert.Contains("too large", result.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_slow_document_is_refused_after_the_time_cap()
    {
        await using var server = await DocumentServer.StartAsync();
        using var fetcher = server.Fetcher(TimeSpan.FromMilliseconds(500));
        server.Respond = async context =>
        {
            await context.Response.WriteAsync("{", Ct);
            await context.Response.Body.FlushAsync(Ct);
            await Task.Delay(TimeSpan.FromSeconds(10), context.RequestAborted);
        };

        var started = DateTimeOffset.UtcNow;
        var result = await fetcher.GetAsync(server.Url("/slow.json"), Ct);

        Assert.Contains("in time", result.Problem, StringComparison.Ordinal);
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_connection_that_does_not_complete_in_time_is_refused_like_a_slow_document()
    {
        // The handler's connect timeout (which covers the TLS handshake) and the fetch's own
        // timer have the same length; under load either can fire first (seen in WP 11F stress
        // runs). Here the fetch's timer never fires, so the connect timeout always wins.
        using var silent = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        silent.Start(); // accepts the TCP connection (backlog) but never answers the TLS hello
        var port = ((IPEndPoint)silent.LocalEndpoint).Port;
        using var fetcher = new ClientMetadataFetcher(
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider(),
            new ClientMetadataFetcherOptions { IsAllowedAddress = IPAddress.IsLoopback, Port = port, Timeout = TimeSpan.FromMilliseconds(300) });

        var result = await fetcher.GetAsync($"https://127.0.0.1:{port}/client.json", Ct);

        Assert.Null(result.Metadata);
        Assert.Contains("in time", result.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Redirects_are_not_followed()
    {
        await using var server = await DocumentServer.StartAsync();
        using var fetcher = server.Fetcher();
        server.Respond = context =>
        {
            context.Response.StatusCode = StatusCodes.Status302Found;
            context.Response.Headers.Location = "https://169.254.169.254/latest/meta-data";
            return Task.CompletedTask;
        };

        var result = await fetcher.GetAsync(server.Url("/moved.json"), Ct);

        Assert.Contains("redirects", result.Problem, StringComparison.Ordinal);
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public async Task An_untrusted_certificate_is_refused()
    {
        await using var server = await DocumentServer.StartAsync();
        using var fetcher = new ClientMetadataFetcher(TimeProvider.System, new ClientMetadataFetcherOptions { IsAllowedAddress = _ => true, Port = server.Port });
        server.Respond = context => context.Response.WriteAsync("{}", Ct);

        var result = await fetcher.GetAsync(server.Url("/client.json"), Ct);

        Assert.Null(result.Metadata);
        Assert.Equal(0, server.Requests);
    }

    /// <summary>A Kestrel HTTPS server on 127.0.0.1 with a throwaway self-signed certificate.</summary>
    private sealed class DocumentServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly X509Certificate2 _certificate;
        private int _requests;

        private DocumentServer(WebApplication app, X509Certificate2 certificate)
        {
            _app = app;
            _certificate = certificate;
        }

        public Func<HttpContext, Task> Respond { get; set; } = _ => Task.CompletedTask;

        public int Requests => Volatile.Read(ref _requests);

        public int Port { get; private set; }

        public static async Task<DocumentServer> StartAsync()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(san.Build());
            using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
            var certificate = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);

            var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
            builder.WebHost.UseKestrelCore().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
            builder.Services.AddRoutingCore();
            var app = builder.Build();
            var server = new DocumentServer(app, certificate);
            app.Run(context =>
            {
                Interlocked.Increment(ref server._requests);
                return server.Respond(context);
            });
            await app.StartAsync(TestContext.Current.CancellationToken);
            server.Port = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
            return server;
        }

        public string Url(string path) => $"https://127.0.0.1:{Port}{path}";

        /// <summary>A fetcher that may reach this loopback server and trusts exactly its certificate.</summary>
        public ClientMetadataFetcher Fetcher(TimeSpan? timeout = null) => new(TimeProvider.System, new ClientMetadataFetcherOptions
        {
            IsAllowedAddress = IPAddress.IsLoopback,
            Port = Port,
            Timeout = timeout ?? ClientMetadataFetcherOptions.DefaultTimeout,
            CertificateValidation = (_, cert, _, _) => cert is not null && cert.GetCertHashString() == _certificate.GetCertHashString(),
        });

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync(CancellationToken.None);
            await _app.DisposeAsync();
            _certificate.Dispose();
        }
    }
}
