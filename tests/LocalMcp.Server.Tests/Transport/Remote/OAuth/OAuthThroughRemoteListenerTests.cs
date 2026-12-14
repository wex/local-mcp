using System.Net;
using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Server.Tests.Transport.Http;
using LocalMcp.Server.Transport.Remote;
using LocalMcp.Server.Transport.Remote.OAuth;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Transport.Remote.OAuth;

/// <summary>
/// Integration 5: the MCP C# SDK's OAuth client through the real remote listener (5A), the
/// built-in authorization server (5C), the pairing window and the consent's policy (5B), as a
/// cloud client would arrive through a tunnel at <c>https://tunnel.example.test</c>.
/// </summary>
public sealed class OAuthThroughRemoteListenerTests
{
    private const string PublicHost = "tunnel.example.test";
    private const string PublicBase = "https://" + PublicHost;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_cloud_client_pairs_through_the_tunnel_and_gets_only_what_the_user_approved()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The grant store uses DPAPI.");
        var paths = AppPaths.ForTemp();
        var port = HttpTestServer.FreePort();
        var settings = new InMemoryRemoteAccessSettings();
        await settings.SaveAsync(new RemoteAccessOptions { Enabled = true, Port = port, PublicBaseUrl = PublicBase }, Ct);
        var policies = new InMemoryClientPolicyStore();
        var consent = new ScriptedConsentService
        {
            Decision = new ConsentDecision(true, "claude-web", new ClientPolicy { AllowedProfiles = ["main"] }),
        };

        await using var server = await TestServer.StartAsync([TestProfiles.Sqlite("main"), TestProfiles.Sqlite("secret")], services =>
        {
            services.AddSingleton(paths);
            services.AddSingleton<IRemoteAccessSettings>(settings);
            services.AddSingleton<IClientTokenStore>(new InMemoryTokenStore());
            services.AddSingleton<IClientPolicyStore>(policies);
            services.AddSingleton<IConsentService>(consent);

            // Core's modules, which the app registers too (TestServer scans only the server assembly).
            services.AddSingleton<IPairingWindow>(sp => new LocalMcp.Core.Clients.PairingWindow(sp.GetRequiredService<TimeProvider>()));
            services.AddSingleton<LocalMcp.Core.Clients.OAuth.OAuthGrantStore>();
            services.AddSingleton<IOAuthClientStore>(sp => sp.GetRequiredService<LocalMcp.Core.Clients.OAuth.OAuthGrantStore>());
        });
        var host = server.Services.GetRequiredService<RemoteAccessHost>();
        await host.StartAsync(Ct);
        try
        {
            if (host.ListeningPort != port)
            {
                // The free port was taken before the listener bound it (see LoopbackPorts).
                port = await RemoteTestServer.ListenOnFreePortAsync(settings, host, server.Services.GetRequiredService<RemoteAccessStatus>(), Ct);
            }

            server.Services.GetRequiredService<IPairingWindow>().Open(TimeSpan.FromMinutes(10));

            // Everything addressed to the public host goes to the loopback listener with the
            // public Host header, as the tunnel would forward it.
            using var tunnel = new HttpClient(new TunnelHandler(port));

            // The browser does not follow the final redirect: it goes to claude.ai.
            using var browser = new HttpClient(new TunnelHandler(port));

            var oauth = new ClientOAuthOptions
            {
                RedirectUri = new Uri("https://claude.ai/api/mcp/auth_callback"),
                DynamicClientRegistration = new DynamicClientRegistrationOptions { ClientName = "Claude" },
                AuthorizationCallbackHandler = async (context, ct) =>
                {
                    using var page = await browser.GetAsync(context.AuthorizationUri, ct);
                    Assert.Equal(HttpStatusCode.OK, page.StatusCode);
                    var html = await page.Content.ReadAsStringAsync(ct);
                    var cookie = page.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
                    var at = html.IndexOf("url=", StringComparison.Ordinal) + "url=".Length;
                    var wait = new Uri(context.AuthorizationUri, WebUtility.HtmlDecode(html[at..html.IndexOf('"', at)]));
                    for (var i = 0; i < 20; i++)
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Get, wait);
                        request.Headers.Add("Cookie", cookie);
                        using var response = await browser.SendAsync(request, ct);
                        if (response.StatusCode == HttpStatusCode.Found)
                        {
                            var query = response.Headers.Location!.Query.TrimStart('?').Split('&')
                                .Select(p => p.Split('=', 2))
                                .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
                            Assert.Equal("https://claude.ai/api/mcp/auth_callback", response.Headers.Location.GetLeftPart(UriPartial.Path));
                            return new AuthorizationResult { Code = query["code"], State = query["state"], Iss = query["iss"] };
                        }

                        await Task.Delay(50, ct);
                    }

                    throw new InvalidOperationException("The waiting page never redirected.");
                },
            };

            var transport = new HttpClientTransport(
                new HttpClientTransportOptions { Endpoint = new Uri(PublicBase + "/mcp"), TransportMode = HttpTransportMode.StreamableHttp, OAuth = oauth },
                tunnel,
                NullLoggerFactory.Instance,
                ownsHttpClient: false);
            await using var client = await McpClient.CreateAsync(
                transport,
                new McpClientOptions { ClientInfo = new Implementation { Name = "claude-ai", Version = "1.0" } },
                cancellationToken: Ct);

            // The user approved it on the desktop with the code the browser showed.
            var asked = Assert.Single(consent.Requests);
            Assert.Equal("Claude", asked.ClientName);
            Assert.Equal("claude.ai", asked.RedirectHost);
            Assert.False(server.Services.GetRequiredService<IPairingWindow>().IsOpen);

            // Only the approved profile, no writes, no shared folders; saved workspaces only
            // from allowed profiles (6B).
            var tools = (await client.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name).ToList();
            Assert.Contains("db_query", tools);
            Assert.DoesNotContain("db_exec", tools);
            Assert.DoesNotContain("list_shared_folders", tools);
            Assert.Contains("workspace_open", tools);
            var profiles = Success(await client.CallToolAsync("list_profiles", cancellationToken: Ct));
            var names = profiles.GetProperty("profiles").EnumerateArray().Select(p => p.GetProperty("name").GetString()).ToList();
            Assert.Equal(["main"], names);
            Error(await client.CallToolAsync("db_tables", Args(("profile", "secret")), cancellationToken: Ct), "UNKNOWN_PROFILE");

            // The activity log names the client the user approved, as remote.
            var entry = server.Activity.Entries.First(e => e.Tool == "list_profiles");
            Assert.Equal(ClientOrigin.Remote, entry.Origin);
            Assert.Equal("claude-web", entry.Client);

            // Revoking it on the Clients page ends the session and refuses its token.
            var oauthClients = server.Services.GetRequiredService<IOAuthClientStore>();
            var approved = Assert.Single(await oauthClients.ListAsync(Ct));
            await oauthClients.RevokeAsync(approved.Id, Ct);
            await WaitUntilAsync(() => !server.Services.GetRequiredService<LocalMcp.Server.Sessions.SessionRegistry>().Current.Any(s => s.Origin == ClientOrigin.Remote), Ct);
            await Assert.ThrowsAnyAsync<Exception>(async () => await client.CallToolAsync("list_profiles", cancellationToken: Ct));
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
            try
            {
                Directory.Delete(Path.GetDirectoryName(paths.SettingsDirectory)!, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }

    /// <summary>Sends requests for the public host to the loopback listener with the public Host header, without following redirects.</summary>
    private sealed class TunnelHandler(int port) : DelegatingHandler(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is { Host: PublicHost } uri)
            {
                request.RequestUri = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttp, Host = "127.0.0.1", Port = port }.Uri;
                request.Headers.Host = PublicHost;
            }

            return base.SendAsync(request, cancellationToken);
        }
    }
}
