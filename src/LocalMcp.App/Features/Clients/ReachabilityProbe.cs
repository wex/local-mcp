using System.Globalization;
using System.Net;
using System.Net.Http;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Features.Clients;

/// <summary>What a reachability check found at the public URL.</summary>
internal enum ReachabilityOutcome
{
    /// <summary>The answer came from local-mcp's remote listener (a bearer challenge or its metadata).</summary>
    ReachedApp,

    /// <summary>Something answered, but not the app: the tunnel's own error or login page, another server.</summary>
    ReachedOther,

    /// <summary>Nothing answered: the name does not resolve, the connection or TLS failed, or it timed out.</summary>
    NotReached,
}

internal sealed record ReachabilityResult(ReachabilityOutcome Outcome, string Message);

/// <summary>Checks whether the public URL leads through the tunnel to this app. Sends no token.</summary>
internal interface IReachabilityProbe
{
    Task<ReachabilityResult> CheckAsync(Uri publicBaseUrl, CancellationToken cancellationToken = default);
}

/// <summary>
/// GETs <c>{public URL}/mcp</c> without credentials and without following redirects. The
/// remote listener answers that with <c>401</c> and <c>WWW-Authenticate: Bearer</c>
/// (decision 0001, 4.3, 4.4), which nothing else on the way is likely to send.
/// </summary>
internal sealed class HttpReachabilityProbe : IReachabilityProbe, IDisposable
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient _client;

    public HttpReachabilityProbe()
        : this(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = true }, DefaultTimeout)
    {
    }

    /// <param name="handler">Sends the request; owned and disposed by the probe.</param>
    /// <param name="timeout">How long to wait for an answer.</param>
    public HttpReachabilityProbe(HttpMessageHandler handler, TimeSpan timeout)
    {
        _client = new HttpClient(handler, disposeHandler: true) { Timeout = timeout };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("local-mcp-reachability/1");
    }

    public async Task<ReachabilityResult> CheckAsync(Uri publicBaseUrl, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publicBaseUrl);
        var url = new Uri(publicBaseUrl, HttpTransportOptions.EndpointPath);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");

        HttpResponseMessage response;
        try
        {
            response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(ReachabilityOutcome.NotReached,
                $"No answer from {url.Host} within {_client.Timeout.TotalSeconds:0} seconds. Is the tunnel running?");
        }
        catch (HttpRequestException ex)
        {
            return new(ReachabilityOutcome.NotReached,
                $"{url.Host} could not be reached ({Describe(ex)}). Check the URL and that the tunnel is running.");
        }

        using (response)
        {
            return Classify(response);
        }
    }

    public void Dispose() => _client.Dispose();

    internal static ReachabilityResult Classify(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        var bearer = response.Headers.WwwAuthenticate.Any(h => string.Equals(h.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase));
        if (response.StatusCode == HttpStatusCode.Unauthorized && bearer)
        {
            var oauth = response.Headers.WwwAuthenticate.Any(h => h.Parameter?.Contains("resource_metadata", StringComparison.OrdinalIgnoreCase) == true);
            return new(ReachabilityOutcome.ReachedApp, oauth
                ? "Reached local-mcp through the tunnel. It asks for a token and offers OAuth sign-in, as it should."
                : "Reached local-mcp through the tunnel. It asks for a token, as it should.");
        }

        var code = string.Create(CultureInfo.InvariantCulture, $"HTTP {status}");
        return response.StatusCode switch
        {
            HttpStatusCode.Forbidden => new(ReachabilityOutcome.ReachedOther,
                $"The tunnel answered {code} (refused). If it is local-mcp, the tunnel changes the Host header: add the host it sends (for Dev Tunnels: localhost:<port>) to the host rewrites."),
            HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout or (HttpStatusCode)530 =>
                new(ReachabilityOutcome.ReachedOther,
                    $"The tunnel answered {code}: it runs, but could not reach the app. Is remote access on, and does the tunnel point at the remote port?"),
            _ when status is >= 300 and < 400 => new(ReachabilityOutcome.ReachedOther,
                $"Something answered {code} with a redirect to {response.Headers.Location?.Host ?? "another page"}, probably the tunnel's sign-in page. Allow anonymous access on the tunnel: local-mcp checks the tokens itself."),
            _ => new(ReachabilityOutcome.ReachedOther,
                $"Something answered {code}, but not local-mcp. Check that the tunnel points at the remote port, not at another server or the local HTTP port."),
        };
    }

    private static string Describe(HttpRequestException ex) => ex.HttpRequestError switch
    {
        HttpRequestError.NameResolutionError => "the name does not resolve",
        HttpRequestError.ConnectionError => "the connection failed",
        HttpRequestError.SecureConnectionError => "the TLS handshake failed",
        _ => ex.Message,
    };
}
