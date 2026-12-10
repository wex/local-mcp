using System.Net;
using LocalMcp.Core.Clients;
using LocalMcp.Core.Clients.OAuth;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Server.Transport.Remote.OAuth;
using LocalMcp.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tests.Transport.Remote.OAuth;

/// <summary>
/// The MCP C# SDK's own OAuth client against the authorization server, with a stand-in for the
/// remote listener of WP 5A (protected resource metadata, the 401 challenge and the bearer check
/// through <see cref="OAuthAuthorizationServer.ValidateAccessTokenAsync"/>). The SDK checks
/// the metadata, PKCE S256, <c>state</c> and the RFC 9207 <c>iss</c>, and sends <c>resource</c>.
/// </summary>
public sealed class SdkOAuthClientTests
{
    private const string CimdUrl = "https://claude.ai/oauth/test-client-metadata";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_sdk_client_connects_with_a_metadata_document_or_dynamic_registration(bool cimd)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The grant store uses DPAPI.");
        var paths = AppPaths.ForTemp();
        var time = TimeProvider.System;
        var settings = new HttpSettings();
        var pairing = new PairingWindow(time);
        var consent = new ScriptedConsentService { Decision = new ConsentDecision(true, "sdk-client", ClientPolicy.RemoteDefault) };
        var metadata = new ScriptedMetadataSource();
        metadata.Serve(CimdUrl, $$"""{"client_id":"{{CimdUrl}}","client_name":"SDK","redirect_uris":["{{OAuthTestHost.ClaudeRedirect}}"],"token_endpoint_auth_method":"none"}""");
        using var store = new OAuthGrantStore(paths, time, [new InMemoryClientPolicyStore()]);
        using var server = new OAuthAuthorizationServer([settings], [pairing], [consent], [store], metadata, new OAuthServerOptions(), time, NullLogger<OAuthAuthorizationServer>.Instance);

        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseKestrelCore().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddRoutingCore();
        builder.Services.AddMcpServer().WithHttpTransport(o => o.Stateless = true).WithTools([McpServerTool.Create((string text) => text, new McpServerToolCreateOptions { Name = "echo" })]);
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/mcp"))
            {
                var baseUrl = settings.Current.PublicBaseUrl!;
                var header = (string?)context.Request.Headers.Authorization;
                var token = header is not null && header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : null;
                if (token is null || await server.ValidateAccessTokenAsync(token, new Uri(baseUrl + "/mcp"), context.RequestAborted) is null)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    context.Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{baseUrl}/.well-known/oauth-protected-resource/mcp\"";
                    return;
                }
            }

            await next(context);
        });
        app.MapGet("/.well-known/oauth-protected-resource/mcp", (RequestDelegate)(context => context.Response.WriteAsync(
            $$"""{"resource":"{{settings.Current.PublicBaseUrl}}/mcp","authorization_servers":["{{server.Issuer(new Uri(settings.Current.PublicBaseUrl!)).AbsoluteUri}}"]}""",
            context.RequestAborted)));
        server.MapEndpoints(app);
        app.MapMcp("/mcp");
        await app.StartAsync(Ct);
        var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        settings.Current = new RemoteAccessOptions { Enabled = true, PublicBaseUrl = address.GetLeftPart(UriPartial.Authority) };
        pairing.Open(TimeSpan.FromMinutes(10));

        using var browser = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        var oauth = new ClientOAuthOptions
        {
            RedirectUri = new Uri(OAuthTestHost.ClaudeRedirect),
            ClientMetadataDocumentUri = cimd ? new Uri(CimdUrl) : null,
            DynamicClientRegistration = cimd ? null : new DynamicClientRegistrationOptions { ClientName = "SDK DCR" },
            AuthorizationCallbackHandler = async (context, ct) =>
            {
                // The browser: open the authorize page, follow its refresh until the redirect back to the client.
                using var page = await browser.GetAsync(context.AuthorizationUri, ct);
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);
                var next = new Uri(address, OAuthAuthorizationServer.WaitPath + "?request=" + RequestId(await page.Content.ReadAsStringAsync(ct)));
                // The cookie is Secure (the real page is https); this test browser talks plain http, so it is sent by hand.
                using var request = new HttpRequestMessage(HttpMethod.Get, next);
                request.Headers.Add("Cookie", page.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
                using var wait = await browser.SendAsync(request, ct);
                Assert.Equal(HttpStatusCode.Found, wait.StatusCode);
                var query = OAuthTestHost.QueryOf(wait.Headers.Location!);
                return new AuthorizationResult { Code = query["code"], State = query["state"], Iss = query["iss"] };
            },
        };

        await using var client = await McpClient.CreateAsync(
            new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(address, "/mcp"), TransportMode = HttpTransportMode.StreamableHttp, OAuth = oauth }, NullLoggerFactory.Instance),
            new McpClientOptions { ClientInfo = new Implementation { Name = "sdk-oauth-test", Version = "1.0" } },
            cancellationToken: Ct);
        Assert.Contains(await client.ListToolsAsync(cancellationToken: Ct), t => t.Name == "echo");

        var approved = Assert.Single(await store.ListAsync(Ct));
        Assert.Equal("sdk-client", approved.Label);
        Assert.Equal(cimd ? CimdUrl : null, cimd ? Assert.Single(consent.Requests).ClientId : null);
        Assert.Equal(cimd ? "SDK" : "SDK DCR", Assert.Single(consent.Requests).ClientName);
        pairing.Dispose();
        try
        {
            Directory.Delete(Path.GetDirectoryName(paths.SettingsDirectory)!, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    private static string RequestId(string html)
    {
        const string marker = "request=";
        var at = html.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        return html[at..html.IndexOf('"', at)];
    }

    /// <summary>Remote access settings without the https check, so the issuer can be the loopback test address.</summary>
    private sealed class HttpSettings : IRemoteAccessSettings
    {
        public RemoteAccessOptions Current { get; set; } = new();

        public string? Problem => null;

        public event EventHandler? Changed;

        public Task SaveAsync(RemoteAccessOptions options, CancellationToken cancellationToken = default)
        {
            Current = options;
            Changed?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }
    }
}
