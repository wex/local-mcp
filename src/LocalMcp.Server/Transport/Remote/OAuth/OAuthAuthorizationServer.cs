using System.Text.Json;
using LocalMcp.Core.Clients.OAuth;
using LocalMcp.Core.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace LocalMcp.Server.Transport.Remote.OAuth;

/// <summary>
/// The built-in OAuth 2.1 authorization server (decision 0001, 4.4 phase 2) on the remote
/// listener: RFC 8414 metadata, <c>/oauth/authorize</c> with consent on the desktop during the
/// pairing window, <c>/oauth/token</c> (authorization code with PKCE S256, refresh with
/// rotation), client ID metadata documents and dynamic client registration (RFC 7591).
/// Access tokens are opaque, bound to the MCP endpoint (RFC 8707) and checked through
/// <see cref="ValidateAccessTokenAsync"/>.
/// </summary>
/// <remarks>
/// <para>Every endpoint uses the configured public base URL for the issuer and resource,
/// never the request's Host. Without it (or without the grant store) the endpoints answer 404
/// and no token validates.</para>
/// <para>No token, code, verifier or secret is logged or put in an exception message.</para>
/// </remarks>
internal sealed partial class OAuthAuthorizationServer : IRemoteAuthExtension, IDisposable
{
    public const string MetadataPath = "/.well-known/oauth-authorization-server";
    public const string AuthorizePath = "/oauth/authorize";
    public const string WaitPath = "/oauth/authorize/wait";
    public const string TokenPath = "/oauth/token";
    public const string RegisterPath = "/oauth/register";

    /// <summary>Binds a waiting authorization to the browser that started it.</summary>
    internal const string BrowserCookie = "__Host-lmcp-authorize";

    private readonly IRemoteAccessSettings? _settings;
    private readonly IPairingWindow? _pairing;
    private readonly IConsentService? _consent;
    private readonly OAuthGrantStore? _store;
    private readonly IClientMetadataSource _metadata;
    private readonly OAuthServerOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly AuthorizationCodes _codes;
    private readonly MinuteLimiter _registrations;
    private readonly MinuteLimiter _metadataFetches;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _gate = new();
    private PendingAuthorization? _pending;
    private int _disposed;

    /// <remarks>
    /// The settings (WP 5A), pairing window, consent dialog (WP 5D) and grant store come as
    /// sequences so the extension resolves in hosts that lack them (unit-test hosts); it is then
    /// unavailable rather than failing to build.
    /// </remarks>
    public OAuthAuthorizationServer(
        IEnumerable<IRemoteAccessSettings> settings,
        IEnumerable<IPairingWindow> pairing,
        IEnumerable<IConsentService> consent,
        IEnumerable<OAuthGrantStore> store,
        IClientMetadataSource metadata,
        OAuthServerOptions options,
        TimeProvider time,
        ILogger<OAuthAuthorizationServer> logger)
    {
        _settings = settings.LastOrDefault();
        _pairing = pairing.LastOrDefault();
        _consent = consent.LastOrDefault();
        _store = store.LastOrDefault();
        _metadata = metadata;
        _options = options;
        _time = time;
        _logger = logger;
        _codes = new AuthorizationCodes(time);
        _registrations = new MinuteLimiter(time, options.RegistrationsPerMinute);
        _metadataFetches = new MinuteLimiter(time, options.MetadataFetchesPerMinute);
        if (_pairing is not null)
        {
            _pairing.Changed += OnPairingChanged;
        }
    }

    /// <summary>The issuer for <paramref name="publicBaseUrl"/>: its origin with a trailing slash, e.g. <c>https://host/</c>.</summary>
    /// <remarks>
    /// The protected resource metadata's <c>authorization_servers</c> entry, the metadata's
    /// <c>issuer</c> and the <c>iss</c> response parameter must be the same string (ChatGPT
    /// compares them exactly); all three are this value's <see cref="Uri.AbsoluteUri"/>.
    /// </remarks>
    public Uri Issuer(Uri publicBaseUrl)
    {
        ArgumentNullException.ThrowIfNull(publicBaseUrl);
        return new Uri(publicBaseUrl.GetLeftPart(UriPartial.Authority) + "/", UriKind.Absolute);
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet(MetadataPath, MetadataAsync);
        endpoints.MapGet(AuthorizePath, AuthorizeAsync);
        endpoints.MapGet(WaitPath, WaitAsync);
        endpoints.MapPost(TokenPath, TokenAsync);
        endpoints.MapPost(RegisterPath, RegisterAsync);
    }

    public async Task<RemotePrincipal?> ValidateAccessTokenAsync(string accessToken, Uri resource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (_store is null || string.IsNullOrEmpty(accessToken))
        {
            return null;
        }

        try
        {
            var client = await _store.ValidateAccessTokenAsync(accessToken, resource.AbsoluteUri, cancellationToken).ConfigureAwait(false);
            return client is null ? null : new RemotePrincipal(client.Id, client.Label);
        }
        catch (LocalMcpException ex)
        {
            LogStoreFailed(_logger, ex.Message);
            return null;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_pairing is not null)
        {
            _pairing.Changed -= OnPairingChanged;
        }

        _shutdown.Cancel();
        _shutdown.Dispose();
    }

    /// <summary>The configured public base URL, or null when remote access is not set up.</summary>
    private Uri? PublicBaseUrl()
    {
        if (_store is null || _pairing is null || _settings?.Current.PublicBaseUrl is not { } text
            || !Uri.TryCreate(text, UriKind.Absolute, out var url)
            || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        return url;
    }

    /// <summary>The user's extra redirect hosts as they are now (PLAN 7e), besides the built-in ones.</summary>
    private IReadOnlyList<string> ExtraRedirectHosts() => _settings?.Current.ExtraRedirectHosts ?? [];

    private string IssuerText(Uri baseUrl) => Issuer(baseUrl).AbsoluteUri;

    /// <summary>The MCP endpoint's canonical resource for <paramref name="baseUrl"/>.</summary>
    private string ExpectedResource(Uri baseUrl) =>
        OAuthResource.Canonical(new Uri(Issuer(baseUrl), HttpTransportOptions.EndpointPath))!;

    private Task MetadataAsync(HttpContext context)
    {
        if (PublicBaseUrl() is not { } baseUrl)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        var issuer = Issuer(baseUrl);
        return WriteJsonAsync(context, StatusCodes.Status200OK, writer =>
        {
            writer.WriteString("issuer", issuer.AbsoluteUri);
            writer.WriteString("authorization_endpoint", new Uri(issuer, AuthorizePath).AbsoluteUri);
            writer.WriteString("token_endpoint", new Uri(issuer, TokenPath).AbsoluteUri);
            writer.WriteString("registration_endpoint", new Uri(issuer, RegisterPath).AbsoluteUri);
            WriteArray(writer, "response_types_supported", "code");
            WriteArray(writer, "response_modes_supported", "query");
            WriteArray(writer, "grant_types_supported", "authorization_code", "refresh_token");
            WriteArray(writer, "code_challenge_methods_supported", "S256");
            WriteArray(writer, "token_endpoint_auth_methods_supported", "none", "client_secret_post", "client_secret_basic");
            writer.WriteBoolean("client_id_metadata_document_supported", true);
            writer.WriteBoolean("authorization_response_iss_parameter_supported", true);
        });
    }

    private static void WriteArray(Utf8JsonWriter writer, string name, params string[] values)
    {
        writer.WriteStartArray(name);
        foreach (var value in values)
        {
            writer.WriteStringValue(value);
        }

        writer.WriteEndArray();
    }

    /// <summary>Writes a JSON object response that must not be cached.</summary>
    private static async Task WriteJsonAsync(HttpContext context, int status, Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        var response = context.Response;
        response.StatusCode = status;
        OAuthPages.NoStore(response);
        response.ContentType = "application/json";
        response.ContentLength = buffer.Length;
        await response.Body.WriteAsync(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>An OAuth error response (RFC 6749, 5.2). <paramref name="description"/> is fixed text, never request data.</summary>
    private static Task WriteErrorAsync(HttpContext context, int status, string error, string description)
    {
        if (status == StatusCodes.Status401Unauthorized)
        {
            context.Response.Headers.WWWAuthenticate = "Basic realm=\"local-mcp\"";
        }

        return WriteJsonAsync(context, status, writer =>
        {
            writer.WriteString("error", error);
            writer.WriteString("error_description", description);
        });
    }

    /// <summary>Reads a body of <paramref name="contentType"/> up to the size limit, or null (the caller answers).</summary>
    private async Task<byte[]?> ReadBodyAsync(HttpContext context, string contentType)
    {
        var request = context.Request;
        if (request.ContentType is not { } type
            || !type.Split(';')[0].Trim().Equals(contentType, StringComparison.OrdinalIgnoreCase)
            || request.ContentLength > _options.MaxBodyBytes)
        {
            return null;
        }

        var buffer = new byte[_options.MaxBodyBytes + 1];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await request.Body.ReadAsync(buffer.AsMemory(total), context.RequestAborted).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total > _options.MaxBodyBytes ? null : buffer.AsSpan(0, total).ToArray();
    }

    [LoggerMessage(EventId = 5301, Level = LogLevel.Warning, Message = "OAuth: the grant store failed: {Reason}")]
    private static partial void LogStoreFailed(ILogger logger, string reason);
}
