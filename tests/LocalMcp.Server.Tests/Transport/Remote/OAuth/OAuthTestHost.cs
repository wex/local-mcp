using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.Server.Tests.Transport.Remote.OAuth;

/// <summary>Client metadata documents served from memory, keyed by URL; records lookups.</summary>
internal sealed class ScriptedMetadataSource : IClientMetadataSource
{
    private readonly ConcurrentDictionary<string, ClientMetadataResult> _documents = new(StringComparer.Ordinal);

    public int Lookups { get; private set; }

    public void Serve(string clientId, string json) => _documents[clientId] = ClientMetadataFetcher.Parse(clientId, Encoding.UTF8.GetBytes(json));

    public Task<ClientMetadataResult> GetAsync(string clientId, CancellationToken cancellationToken)
    {
        Lookups++;
        return Task.FromResult(_documents.TryGetValue(clientId, out var result) ? result : ClientMetadataResult.Fail("The client metadata document could not be fetched (HTTP 404)."));
    }
}

/// <summary>Collects every log message and every structured value, to check nothing secret is logged.</summary>
internal sealed class RecordingLogger<T> : ILogger<T>
{
    private readonly ConcurrentQueue<string> _lines = new();

    public IReadOnlyList<string> Lines => _lines.ToArray();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var line = new StringBuilder(formatter(state, exception));
        if (state is IEnumerable<KeyValuePair<string, object?>> values)
        {
            foreach (var (key, value) in values)
            {
                line.Append(" | ").Append(key).Append('=').Append(value);
            }
        }

        if (exception is not null)
        {
            line.Append(" | ").Append(exception);
        }

        _lines.Enqueue(line.ToString());
    }
}

/// <summary>
/// The authorization server's endpoints on a minimal Kestrel host on loopback (like the remote
/// listener of WP 5A, without its guards), with the real grant store (DPAPI, temp folder), the
/// real pairing window, a scripted consent dialog and scripted metadata documents, all on fake time.
/// </summary>
internal sealed class OAuthTestHost : IAsyncDisposable
{
    public const string PublicBase = "https://mcp.example.test";
    public const string Resource = "https://mcp.example.test/mcp";
    public const string Issuer = "https://mcp.example.test/";

    public const string ChatGptClientId = "https://chatgpt.com/oauth/client.json";
    public const string ChatGptRedirect = "https://chatgpt.com/connector_platform_oauth_redirect";
    public const string ClaudeRedirect = "https://claude.ai/api/mcp/auth_callback";

    /// <summary>A ChatGPT-shaped metadata document (developers.openai.com/plugins/build/auth).</summary>
    public const string ChatGptDocument = """
        {
          "client_id": "https://chatgpt.com/oauth/client.json",
          "client_name": "ChatGPT",
          "redirect_uris": ["https://chatgpt.com/connector_platform_oauth_redirect"],
          "grant_types": ["authorization_code", "refresh_token"],
          "response_types": ["code"],
          "token_endpoint_auth_method": "private_key_jwt",
          "token_endpoint_auth_methods_supported": ["none", "private_key_jwt"],
          "jwks_uri": "https://chatgpt.com/oauth/jwks.json"
        }
        """;

    private readonly TempFolder _folder = new();
    private WebApplication _app = null!;

    private OAuthTestHost()
    {
        Pairing = new PairingWindow(Time);
        Store = new OAuthGrantStore(_folder.Paths, Time, [Policies], [Settings]);
    }

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));

    public InMemoryRemoteAccessSettings Settings { get; } = new();

    public ScriptedConsentService Consent { get; } = new();

    public InMemoryClientPolicyStore Policies { get; } = new();

    public ScriptedMetadataSource Metadata { get; } = new();

    public RecordingLogger<OAuthAuthorizationServer> Log { get; } = new();

    public PairingWindow Pairing { get; }

    public OAuthGrantStore Store { get; }

    public OAuthAuthorizationServer Server { get; private set; } = null!;

    public HttpClient Http { get; private set; } = null!;

    public static async Task<OAuthTestHost> StartAsync(OAuthServerOptions? options = null, bool consentService = true)
    {
        var host = new OAuthTestHost();
        await host.Settings.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = PublicBase }, TestContext.Current.CancellationToken);
        host.Metadata.Serve(ChatGptClientId, ChatGptDocument);
        host.Server = new OAuthAuthorizationServer(
            [host.Settings],
            [host.Pairing],
            consentService ? [host.Consent] : [],
            [host.Store],
            host.Metadata,
            options ?? new OAuthServerOptions(),
            host.Time,
            host.Log);

        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseKestrelCore().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddRoutingCore();
        host._app = builder.Build();
        host.Server.MapEndpoints(host._app);
        await host._app.StartAsync(TestContext.Current.CancellationToken);
        var address = new Uri(host._app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        host.Http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(60) };
        return host;
    }

    public static (string Verifier, string Challenge) Pkce()
    {
        var verifier = OAuthRandom.Token(48);
        return (verifier, OAuthRandom.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }

    public static string AuthorizeQuery(
        string clientId,
        string redirectUri,
        string? challenge,
        string? state = "st-123",
        string? resource = Resource,
        string? method = "S256",
        string responseType = "code",
        string? scope = null)
    {
        var parts = new List<string> { $"response_type={responseType}", $"client_id={Uri.EscapeDataString(clientId)}", $"redirect_uri={Uri.EscapeDataString(redirectUri)}" };
        void Add(string name, string? value)
        {
            if (value is not null)
            {
                parts.Add($"{name}={Uri.EscapeDataString(value)}");
            }
        }

        Add("state", state);
        Add("code_challenge", challenge);
        Add("code_challenge_method", method);
        Add("resource", resource);
        Add("scope", scope);
        return OAuthAuthorizationServer.AuthorizePath + "?" + string.Join('&', parts);
    }

    /// <summary>The authorize page: status, the browser cookie, the wait URL and the short code shown.</summary>
    public async Task<AuthorizePage> OpenAuthorizeAsync(string pathAndQuery)
    {
        using var response = await Http.GetAsync(pathAndQuery, TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        string? cookie = null;
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            cookie = cookies.Select(c => c.Split(';')[0]).FirstOrDefault(c => c.StartsWith(OAuthAuthorizationServer.BrowserCookie + "=", StringComparison.Ordinal));
        }

        string? wait = null;
        var marker = "url=";
        var at = html.IndexOf(marker, StringComparison.Ordinal);
        if (at >= 0)
        {
            var end = html.IndexOf('"', at);
            wait = WebUtility.HtmlDecode(html[(at + marker.Length)..end]);
        }

        return new AuthorizePage(response.StatusCode, response.Headers.Location, cookie, wait, html, response.Headers);
    }

    /// <summary>Polls the waiting page like the browser does, until it redirects. Returns the redirect.</summary>
    public async Task<Uri> WaitForRedirectAsync(AuthorizePage page)
    {
        Assert.NotNull(page.WaitUrl);
        for (var i = 0; i < 20; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, page.WaitUrl);
            if (page.Cookie is not null)
            {
                request.Headers.Add("Cookie", page.Cookie);
            }

            using var response = await Http.SendAsync(request, TestContext.Current.CancellationToken);
            if (response.StatusCode == HttpStatusCode.Found)
            {
                return response.Headers.Location!;
            }

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        throw new InvalidOperationException("The waiting page never redirected.");
    }

    /// <summary>The whole browser part: authorize, wait, return the redirect back to the client.</summary>
    public async Task<Uri> AuthorizeAsync(string pathAndQuery)
    {
        var page = await OpenAuthorizeAsync(pathAndQuery);
        Assert.Equal(HttpStatusCode.OK, page.Status);
        return await WaitForRedirectAsync(page);
    }

    public async Task<(HttpStatusCode Status, JsonElement Body)> PostFormAsync(string path, IEnumerable<KeyValuePair<string, string>> form, AuthenticationHeaderValue? authorization = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Authorization = authorization;
        using var response = await Http.SendAsync(request, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        return (response.StatusCode, JsonDocument.Parse(text).RootElement.Clone());
    }

    public async Task<(HttpStatusCode Status, JsonElement Body)> PostJsonAsync(string path, string json)
    {
        using var response = await Http.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    public static Dictionary<string, string> QueryOf(Uri uri) =>
        uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p.Length > 1 ? p[1] : string.Empty), StringComparer.Ordinal);

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        Server.Dispose();
        await _app.StopAsync(CancellationToken.None);
        await _app.DisposeAsync();
        Store.Dispose();
        Pairing.Dispose();
        _folder.Dispose();
    }

    internal sealed record AuthorizePage(HttpStatusCode Status, Uri? Location, string? Cookie, string? WaitUrl, string Html, HttpResponseHeaders Headers);

    /// <summary>A temp <see cref="AppPaths"/> pair, deleted afterwards.</summary>
    private sealed class TempFolder : IDisposable
    {
        public AppPaths Paths { get; } = AppPaths.ForTemp();

        public void Dispose()
        {
            try
            {
                var root = Path.GetDirectoryName(Paths.SettingsDirectory)!;
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }
}
