using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Text.Json;
using LocalMcp.Core.Clients.OAuth;

namespace LocalMcp.Server.Transport.Remote.OAuth;

/// <summary>A client described by its client ID metadata document (draft-ietf-oauth-client-id-metadata-document).</summary>
/// <param name="ClientId">The document URL, exactly as the client sent it.</param>
/// <param name="ClientName">Cleaned <c>client_name</c>, or null.</param>
/// <param name="RedirectUris">The document's <c>redirect_uris</c>.</param>
internal sealed record ClientMetadata(string ClientId, string? ClientName, IReadOnlyList<string> RedirectUris);

/// <summary>A metadata document, or why there is none (a sentence safe to show and log; no response content).</summary>
internal sealed record ClientMetadataResult(ClientMetadata? Metadata, string? Problem)
{
    public static ClientMetadataResult Fail(string problem) => new(null, problem);
}

/// <summary>Where client metadata documents come from. The real one fetches; tests script it.</summary>
internal interface IClientMetadataSource
{
    Task<ClientMetadataResult> GetAsync(string clientId, CancellationToken cancellationToken);
}

/// <summary>Settings of <see cref="ClientMetadataFetcher"/>; the defaults are the product's. Tests relax the address and port checks.</summary>
internal sealed class ClientMetadataFetcherOptions
{
    public const int DefaultMaxBytes = 64 * 1024;

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan DefaultCacheLifetime = TimeSpan.FromMinutes(5);

    public int MaxBytes { get; init; } = DefaultMaxBytes;

    public TimeSpan Timeout { get; init; } = DefaultTimeout;

    public TimeSpan CacheLifetime { get; init; } = DefaultCacheLifetime;

    /// <summary>Which resolved addresses may be connected to. Default: public unicast only.</summary>
    public Func<IPAddress, bool> IsAllowedAddress { get; init; } = PublicAddress.IsPublic;

    /// <summary>Port a document URL may name. Default: 443 only.</summary>
    public int Port { get; init; } = 443;

    /// <summary>Resolves a host name. Default: the system resolver.</summary>
    public Func<string, CancellationToken, Task<IPAddress[]>> Resolve { get; init; } = Dns.GetHostAddressesAsync;

    /// <summary>Server certificate check; null for the platform's normal validation.</summary>
    public RemoteCertificateValidationCallback? CertificateValidation { get; init; }
}

/// <summary>
/// Fetches client ID metadata documents with an SSRF guard (decision 0001, 4.4): HTTPS only, the
/// <c>client_id</c> URL itself (port 443, a path, no user info, query, fragment or dot segments),
/// no proxy, no redirects, no cookies, no decompression, at most 64 KiB in 5 s. The host is
/// resolved first and every address must be public; the connection then goes to a checked
/// address, so a second DNS answer cannot point it elsewhere (DNS rebinding). The TLS
/// certificate is still checked against the host name. Documents are cached for 5 minutes.
/// </summary>
internal sealed class ClientMetadataFetcher : IClientMetadataSource, IDisposable
{
    public const int MaxClientIdLength = 512;

    private const int MaxRedirectUris = 20;

    private const int MaxCacheEntries = 32;

    private readonly ClientMetadataFetcherOptions _options;
    private readonly TimeProvider _time;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, (ClientMetadata Metadata, DateTimeOffset Until)> _cache = new(StringComparer.Ordinal);

    public ClientMetadataFetcher(TimeProvider time)
        : this(time, new ClientMetadataFetcherOptions())
    {
    }

    internal ClientMetadataFetcher(TimeProvider time, ClientMetadataFetcherOptions options)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(options);
        _time = time;
        _options = options;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            MaxResponseHeadersLength = 16,
            ConnectTimeout = options.Timeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            MaxConnectionsPerServer = 2,
            ConnectCallback = ConnectAsync,
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = options.CertificateValidation },
        };
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("local-mcp", "1"));
    }

    /// <summary>
    /// Whether <paramref name="clientId"/> has the shape of a metadata document URL this fetcher
    /// will try, or why not.
    /// </summary>
    public static string? CheckUrl(string clientId, int port = 443)
    {
        if (string.IsNullOrEmpty(clientId) || clientId.Length > MaxClientIdLength)
        {
            return "The client id is too long.";
        }

        if (!Uri.TryCreate(clientId, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
        {
            return "The client id is not an https URL.";
        }

        if (!string.IsNullOrEmpty(url.UserInfo) || !string.IsNullOrEmpty(url.Query) || clientId.Contains('#', StringComparison.Ordinal)
            || clientId.Contains('?', StringComparison.Ordinal) || clientId.Contains('\\', StringComparison.Ordinal))
        {
            return "The client id URL must not have user info, a query or a fragment.";
        }

        if (url.Port != port)
        {
            return "The client id URL must use the default https port.";
        }

        if (url.AbsolutePath is "/" or "")
        {
            return "The client id URL must have a path.";
        }

        // Dot segments are removed by Uri parsing; compare with the raw text to catch them.
        var rawPath = clientId[(clientId.IndexOf("//", StringComparison.Ordinal) + 2)..];
        rawPath = rawPath.Contains('/', StringComparison.Ordinal) ? rawPath[rawPath.IndexOf('/', StringComparison.Ordinal)..] : string.Empty;
        if (rawPath.Split('/').Any(segment => segment is "." or ".." || segment.Equals("%2e", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("%2e%2e", StringComparison.OrdinalIgnoreCase) || segment.Equals(".%2e", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("%2e.", StringComparison.OrdinalIgnoreCase)))
        {
            return "The client id URL must not have dot segments.";
        }

        if (url.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
        {
            return "The client id URL has no usable host.";
        }

        return null;
    }

    public async Task<ClientMetadataResult> GetAsync(string clientId, CancellationToken cancellationToken)
    {
        if (CheckUrl(clientId, _options.Port) is { } problem)
        {
            return ClientMetadataResult.Fail(problem);
        }

        var now = _time.GetUtcNow();
        if (_cache.TryGetValue(clientId, out var cached) && cached.Until > now)
        {
            return new ClientMetadataResult(cached.Metadata, null);
        }

        var result = await FetchAsync(clientId, cancellationToken).ConfigureAwait(false);
        if (result.Metadata is { } metadata)
        {
            if (_cache.Count >= MaxCacheEntries)
            {
                _cache.Clear();
            }

            _cache[clientId] = (metadata, now + _options.CacheLifetime);
        }

        return result;
    }

    public void Dispose() => _http.Dispose();

    /// <summary>Validates a fetched document against <paramref name="clientId"/>.</summary>
    internal static ClientMetadataResult Parse(string clientId, ReadOnlySpan<byte> json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException)
        {
            return ClientMetadataResult.Fail("The client metadata document is not valid JSON.");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return ClientMetadataResult.Fail("The client metadata document is not a JSON object.");
            }

            if (!root.TryGetProperty("client_id", out var id) || id.ValueKind != JsonValueKind.String || !string.Equals(id.GetString(), clientId, StringComparison.Ordinal))
            {
                return ClientMetadataResult.Fail("The client metadata document's client_id does not match its URL.");
            }

            if (root.TryGetProperty("client_secret", out _) || root.TryGetProperty("client_secret_expires_at", out _))
            {
                return ClientMetadataResult.Fail("A client metadata document must not carry a client secret.");
            }

            // Only public clients: "none" must be among the methods the client can use. ChatGPT
            // lists several and states a preference; the intersection with ours is "none".
            if (root.TryGetProperty("token_endpoint_auth_methods_supported", out var methods))
            {
                if (methods.ValueKind != JsonValueKind.Array || !methods.EnumerateArray().Any(m => m.ValueKind == JsonValueKind.String && m.GetString() == "none"))
                {
                    return ClientMetadataResult.Fail("The client cannot authenticate as a public client (token endpoint method none).");
                }
            }
            else if (root.TryGetProperty("token_endpoint_auth_method", out var method)
                && (method.ValueKind != JsonValueKind.String || method.GetString() != "none"))
            {
                return ClientMetadataResult.Fail("The client cannot authenticate as a public client (token endpoint method none).");
            }

            if (root.TryGetProperty("grant_types", out var grants)
                && (grants.ValueKind != JsonValueKind.Array || !grants.EnumerateArray().Any(g => g.ValueKind == JsonValueKind.String && g.GetString() == "authorization_code")))
            {
                return ClientMetadataResult.Fail("The client does not use the authorization code grant.");
            }

            if (root.TryGetProperty("response_types", out var responses)
                && (responses.ValueKind != JsonValueKind.Array || !responses.EnumerateArray().Any(r => r.ValueKind == JsonValueKind.String && r.GetString() == "code")))
            {
                return ClientMetadataResult.Fail("The client does not use the code response type.");
            }

            if (!root.TryGetProperty("redirect_uris", out var uris) || uris.ValueKind != JsonValueKind.Array)
            {
                return ClientMetadataResult.Fail("The client metadata document has no redirect_uris.");
            }

            var redirectUris = new List<string>();
            foreach (var uri in uris.EnumerateArray())
            {
                if (uri.ValueKind != JsonValueKind.String || uri.GetString() is not { Length: > 0 and <= OAuthRedirectHosts.MaxRedirectUriLength } value)
                {
                    return ClientMetadataResult.Fail("The client metadata document has an invalid redirect URI.");
                }

                redirectUris.Add(value);
            }

            if (redirectUris.Count is 0 or > MaxRedirectUris)
            {
                return ClientMetadataResult.Fail("The client metadata document has no or too many redirect_uris.");
            }

            string? name = null;
            if (root.TryGetProperty("client_name", out var clientName) && clientName.ValueKind == JsonValueKind.String)
            {
                name = OAuthText.CleanName(clientName.GetString());
            }

            return new ClientMetadataResult(new ClientMetadata(clientId, name, redirectUris), null);
        }
    }

    private async Task<ClientMetadataResult> FetchAsync(string clientId, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(_options.Timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(clientId, UriKind.Absolute));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return ClientMetadataResult.Fail(
                    (int)response.StatusCode is >= 300 and < 400
                        ? "The client metadata document URL redirects; redirects are not followed."
                        : $"The client metadata document could not be fetched (HTTP {(int)response.StatusCode}).");
            }

            if (response.Content.Headers.ContentLength is { } length && length > _options.MaxBytes)
            {
                return ClientMetadataResult.Fail("The client metadata document is too large.");
            }

            var stream = await response.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                var buffer = new byte[_options.MaxBytes + 1];
                var total = 0;
                while (total < buffer.Length)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(total), linked.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    total += read;
                }

                if (total > _options.MaxBytes)
                {
                    return ClientMetadataResult.Fail("The client metadata document is too large.");
                }

                return Parse(clientId, buffer.AsSpan(0, total));
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Our timer, or the handler's connect timeout (same length, covers the TLS handshake),
            // whichever fired first.
            return ClientMetadataResult.Fail("The client metadata document did not arrive in time.");
        }
        catch (HttpRequestException ex) when (ex.InnerException is RefusedAddressException refused)
        {
            return ClientMetadataResult.Fail(refused.Message);
        }
        catch (HttpRequestException)
        {
            return ClientMetadataResult.Fail("The client metadata document could not be fetched.");
        }
        catch (IOException)
        {
            return ClientMetadataResult.Fail("The client metadata document could not be fetched.");
        }
    }

    /// <summary>Resolves, checks every address, and connects to a checked one (pinning the connection to it).</summary>
    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        IPAddress[] addresses;
        if (IPAddress.TryParse(host.Trim('[', ']'), out var literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                addresses = await _options.Resolve(host, cancellationToken).ConfigureAwait(false);
            }
            catch (SocketException)
            {
                throw new RefusedAddressException("The client metadata document's host does not resolve.");
            }
        }

        if (addresses.Length == 0)
        {
            throw new RefusedAddressException("The client metadata document's host does not resolve.");
        }

        if (addresses.Any(a => !_options.IsAllowedAddress(a)))
        {
            throw new RefusedAddressException("The client metadata document's host is not a public address.");
        }

        SocketException? last = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                last = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new IOException("The client metadata document's host could not be reached.", last);
    }

    /// <summary>The connection was refused by the address check; the message is safe to show.</summary>
    private sealed class RefusedAddressException(string message) : IOException(message);
}
