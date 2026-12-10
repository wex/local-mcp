using System.Globalization;
using System.Net;
using System.Net.Http;
using LocalMcp.App.Localization;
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
/// (decision 0001, 4.3, 4.4), which nothing else on the way is likely to send. The request
/// carries <c>ngrok-skip-browser-warning</c>, so ngrok's free plan does not answer with its
/// browser warning page instead of passing the request on.
/// </summary>
internal sealed class HttpReachabilityProbe : IReachabilityProbe, IDisposable
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The header that makes ngrok skip its browser warning page (any value works).</summary>
    public const string NgrokSkipBrowserWarningHeader = "ngrok-skip-browser-warning";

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
        request.Headers.Add(NgrokSkipBrowserWarningHeader, "1");

        HttpResponseMessage response;
        try
        {
            response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(ReachabilityOutcome.NotReached,
                T.Format("Clients.ProbeTimeout", url.Host, (int)Math.Round(_client.Timeout.TotalSeconds)));
        }
        catch (HttpRequestException ex)
        {
            return new(ReachabilityOutcome.NotReached, T.Format("Clients.ProbeUnreachable", url.Host, Describe(ex)));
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
            return new(ReachabilityOutcome.ReachedApp, oauth ? T.Get("Clients.ProbeReachedOAuth") : T.Get("Clients.ProbeReached"));
        }

        var code = string.Create(CultureInfo.InvariantCulture, $"HTTP {status}");
        return response.StatusCode switch
        {
            HttpStatusCode.Forbidden => new(ReachabilityOutcome.ReachedOther, T.Format("Clients.ProbeForbidden", code)),
            HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout or (HttpStatusCode)530 =>
                new(ReachabilityOutcome.ReachedOther, T.Format("Clients.ProbeGateway", code)),
            _ when status is >= 300 and < 400 => new(ReachabilityOutcome.ReachedOther, response.Headers.Location?.Host is { Length: > 0 } host
                ? T.Format("Clients.ProbeRedirect", code, host)
                : T.Format("Clients.ProbeRedirectElsewhere", code)),
            _ => new(ReachabilityOutcome.ReachedOther, T.Format("Clients.ProbeOther", code)),
        };
    }

    private static string Describe(HttpRequestException ex) => ex.HttpRequestError switch
    {
        HttpRequestError.NameResolutionError => T.Get("Clients.ProbeNameDoesNotResolve"),
        HttpRequestError.ConnectionError => T.Get("Clients.ProbeConnectionFailed"),
        HttpRequestError.SecureConnectionError => T.Get("Clients.ProbeTlsFailed"),
        _ => ex.Message,
    };
}
