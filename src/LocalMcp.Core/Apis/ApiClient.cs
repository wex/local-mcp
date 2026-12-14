using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Authentication;
using System.Text;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.Core.Apis;

/// <summary>
/// <see cref="IApiClient"/> with every guard of PLAN 7g (see <see cref="ApiUrls"/> for the URL
/// rules, <see cref="ApiHeaderRules"/> for headers, <see cref="ApiRedactor"/> for secrets).
/// </summary>
/// <remarks>
/// <para>Checks: every refusal of a request is made before anything is sent, by the code
/// <see cref="Check(ApiSource, ApiRequest)"/> runs too (ApiClient.Checks.cs).</para>
/// <para>One call: the secret is read (or <see cref="ApiCallOptions.SecretOverride"/> is used
/// instead, without reading the store and without touching the shared token and description
/// caches), then the call waits for one of the source's
/// <see cref="MaxConcurrentPerSource"/> slots and for the rate limit, and sends. The call's
/// timeout covers all of it, including redirects, a token request, the retry after a 401 or a
/// 429 and reading the body.</para>
/// <para>Retries: with client credentials, a 401 drops the cached token and the request is sent
/// once more with a new one. A 429 with <c>Retry-After</c> that ends within the time left is
/// waited out once; otherwise the 429 is the result.</para>
/// <para>Redirects: only GET and HEAD follow them, only to the same origin under the base path
/// and the allowed paths, at most <see cref="MaxRedirects"/>; any other redirect is the result
/// (status and <c>Location</c>). A POST that reads is not followed either.</para>
/// <para>Bodies: at most the byte cap plus one byte is read. JSON (<c>application/json</c>,
/// <c>*/*+json</c>, or no content type and a body that parses) is parsed when it is complete;
/// text (<c>text/*</c>, XML, YAML, CSV, ...) is returned, cut at the cap; other types are
/// described by type and size only.</para>
/// </remarks>
internal sealed partial class ApiClient : IApiClient, IDisposable
{
    public const int MaxConcurrentPerSource = 4;
    public const int MaxRedirects = 5;
    public const long MaxRequestBodyBytes = 16L * 1024 * 1024;

    /// <summary>The largest byte cap a call may ask for.</summary>
    public const long MaxResponseCap = 64L * 1024 * 1024;

    private const string DefaultAccept = "application/json, text/plain;q=0.9, */*;q=0.8";

    private readonly ISecretStore _secrets;
    private readonly TimeProvider _time;
    private readonly HttpMessageInvoker _http;
    private readonly ConcurrentDictionary<Guid, SourceState> _states = new();

    public ApiClient(ISecretStore secrets, TimeProvider time)
        : this(secrets, time, ApiHttp.SharedHandler, disposeHandler: false)
    {
    }

    /// <summary>For tests: a handler of their own instead of the process-wide one.</summary>
    internal ApiClient(ISecretStore secrets, TimeProvider time, HttpMessageHandler handler, bool disposeHandler = true)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(handler);
        _secrets = secrets;
        _time = time;
        _http = new HttpMessageInvoker(handler, disposeHandler);
    }

    public void Dispose() => _http.Dispose();

    public ApiOperation Classify(ApiSource source, ApiRequest request)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);
        var method = Method(request.Method);
        if (method == HttpMethod.Get || method == HttpMethod.Head)
        {
            return ApiOperation.Read;
        }

        if (method == HttpMethod.Post)
        {
            var relative = ApiUrls.Canonicalize(request.Path, out var problem)
                ?? throw new LocalMcpException(ErrorCode.Usage, $"The path '{ApiUrls.Shorten(request.Path)}' cannot be used: {problem}.");
            return ApiUrls.UnderAny(relative, source.ReadPostPaths, emptyAllowsAll: false) ? ApiOperation.Read : ApiOperation.Write;
        }

        return ApiOperation.Write;
    }

    public GraphQlOperationType ParseOperation(GraphQlRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return GraphQlDocument.Select(request.Query, request.OperationName).Type;
    }

    public string DisplayUrl(ApiSource source, ApiRequest request)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);
        var target = ApiUrls.Build(source, request.Path, request.Query, checkAllowedPaths: source.Kind == ApiKind.Rest);
        return ApiUrls.Display(source, target);
    }

    public async Task<ApiResponse> SendAsync(ApiSource source, ApiRequest request, ApiCallOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);
        var limits = CheckOptions(options);
        var prepared = PrepareRest(source, request);
        var call = new Call(prepared.Method, prepared.Target, prepared.Headers, prepared.Content, FollowRedirects: prepared.Method == HttpMethod.Get || prepared.Method == HttpMethod.Head, CheckAllowedPaths: true);
        var (raw, redactor, started) = await ExecuteAsync(source, call, limits, options.SecretOverride, cancellationToken).ConfigureAwait(false);
        return ToApiResponse(raw, limits.MaxBytes, redactor, started);
    }

    public async Task<ApiResponse> GraphQlAsync(ApiSource source, GraphQlRequest request, ApiCallOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);
        var limits = CheckOptions(options);
        var prepared = PrepareGraphQl(source, request);
        var (raw, redactor, started) = await PostGraphQlAsync(source, prepared, limits, options.SecretOverride, cancellationToken).ConfigureAwait(false);
        return ToApiResponse(raw, limits.MaxBytes, redactor, started);
    }

    private static ApiLimits CheckOptions(ApiCallOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var limits = options.Limits ?? throw new LocalMcpException(ErrorCode.Usage, "The call has no limits.");
        if (limits.MaxBytes <= 0 || limits.Timeout <= TimeSpan.Zero)
        {
            throw new LocalMcpException(ErrorCode.Usage, "The byte and time limits of an API call must be positive.");
        }

        return limits.MaxBytes > MaxResponseCap ? limits with { MaxBytes = MaxResponseCap } : limits;
    }

    private Task<(RawResponse Raw, ApiRedactor Redactor, long Started)> PostGraphQlAsync(ApiSource source, PreparedGraphQl prepared, ApiLimits limits, string? secretOverride, CancellationToken cancellationToken)
    {
        var headers = new List<KeyValuePair<string, string>> { new("Accept", "application/graphql-response+json, application/json;q=0.9") };
        var bytes = prepared.Body;
        var call = new Call(HttpMethod.Post, prepared.Target, headers, () => JsonContent(bytes), FollowRedirects: false, CheckAllowedPaths: false);
        return ExecuteAsync(source, call, limits, secretOverride, cancellationToken);
    }

    private SourceState State(ApiSource source) =>
        _states.GetOrAdd(source.Id, static (_, args) => new SourceState(args.Time, args.PerMinute), (Time: _time, PerMinute: source.RequestsPerMinute));

    /// <summary>
    /// Sends <paramref name="call"/> with every guard and limit and reads the body (at most the cap
    /// plus one byte). Returns the raw response, the redactor with every secret of the call, and
    /// the call's start.
    /// </summary>
    /// <param name="secretOverride">The secret to use instead of the stored one (<see cref="ApiCallOptions.SecretOverride"/>), or null.</param>
    private async Task<(RawResponse Raw, ApiRedactor Redactor, long Started)> ExecuteAsync(ApiSource source, Call call, ApiLimits limits, string? secretOverride, CancellationToken cancellationToken)
    {
        var started = _time.GetTimestamp();
        var state = State(source);
        using var timer = new CancellationTokenSource(limits.Timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        var token = linked.Token;
        var redactor = new ApiRedactor();
        var target = call.Target;
        try
        {
            var auth = await AuthAsync(source, secretOverride, redactor, token).ConfigureAwait(false);
            await state.Concurrency.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var redirects = 0;
                var retried401 = false;
                var retried429 = false;
                while (true)
                {
                    await WaitForRateAsync(source, state, started, limits.Timeout, token).ConfigureAwait(false);
                    var accessToken = source.Auth.Kind == ApiAuthKind.ClientCredentials
                        ? await GetTokenAsync(source, state, auth, redactor, token).ConfigureAwait(false)
                        : null;

                    using var request = BuildRequest(source, call, target, auth, accessToken);
                    var response = await _http.SendAsync(request, token).ConfigureAwait(false);
                    try
                    {
                        var status = (int)response.StatusCode;
                        if (status == 401 && accessToken is not null && !retried401)
                        {
                            retried401 = true;
                            state.DropToken(accessToken);
                            continue;
                        }

                        if (status == 429 && !retried429 && RetryAfter(response) is { } wait
                            && wait <= limits.Timeout - _time.GetElapsedTime(started))
                        {
                            retried429 = true;
                            await Task.Delay(wait, _time, token).ConfigureAwait(false);
                            continue;
                        }

                        if (call.FollowRedirects && status is 301 or 302 or 303 or 307 or 308 && redirects < MaxRedirects
                            && response.Headers.Location is { } location
                            && ApiUrls.FromApi(source, target.Uri, location.OriginalString, call.CheckAllowedPaths) is { } next)
                        {
                            redirects++;
                            target = next;
                            continue;
                        }

                        var raw = await ReadAsync(response, call.Method == HttpMethod.Head, limits.MaxBytes, redactor, token, call.ReadAnyBody).ConfigureAwait(false);
                        return (raw, redactor, started);
                    }
                    finally
                    {
                        response.Dispose();
                    }
                }
            }
            finally
            {
                state.Concurrency.Release();
            }
        }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or IOException && cancellationToken.IsCancellationRequested)
        {
            throw new LocalMcpException(ErrorCode.Cancelled, $"The request to the API '{source.Name}' was cancelled.", e);
        }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or IOException && timer.IsCancellationRequested)
        {
            throw TimedOut(source, limits.Timeout, e);
        }
        catch (OperationCanceledException e)
        {
            throw TimedOut(source, limits.Timeout, e);
        }
        catch (HttpRequestException e)
        {
            throw ConnectionFailed(source, target.Uri, e);
        }
        catch (IOException e)
        {
            throw CoreText.Error(ErrorCode.ConnectionFailed, e, "Api.ConnectionFailed", source.Name, target.Uri.Authority);
        }
    }

    private static LocalMcpException TimedOut(ApiSource source, TimeSpan timeout, Exception inner) =>
        new(ErrorCode.Timeout, $"The API '{source.Name}' did not answer within {Seconds(timeout)} s.", inner);

    private static LocalMcpException ConnectionFailed(ApiSource source, Uri uri, HttpRequestException e)
    {
        var name = e.InnerException is AuthenticationException ? "Api.TlsFailed" : e.HttpRequestError switch
        {
            HttpRequestError.NameResolutionError => "Api.DnsFailed",
            HttpRequestError.ConnectionError => "Api.ConnectFailed",
            HttpRequestError.SecureConnectionError => "Api.TlsFailed",
            HttpRequestError.ProxyTunnelError => "Api.ProxyFailed",
            _ => "Api.ConnectionFailed",
        };
        return CoreText.Error(ErrorCode.ConnectionFailed, e, name, source.Name, uri.Authority);
    }

    internal static string Seconds(TimeSpan time) => time.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);

    private async Task WaitForRateAsync(ApiSource source, SourceState state, long started, TimeSpan timeout, CancellationToken token)
    {
        var left = timeout - _time.GetElapsedTime(started);
        if (state.Rate.TryReserve(source.RequestsPerMinute, left < TimeSpan.Zero ? TimeSpan.Zero : left, out var wait) is null)
        {
            throw new LocalMcpException(
                ErrorCode.Timeout,
                $"local-mcp sends at most {source.RequestsPerMinute} requests per minute to the API '{source.Name}', and the next one could start only in {Seconds(wait)} s, after the time limit of {Seconds(timeout)} s. Try again later.");
        }

        if (wait > TimeSpan.Zero)
        {
            try
            {
                await Task.Delay(wait, _time, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                state.Rate.Refund();
                throw;
            }
        }
    }

    private TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        if (retry?.Delta is { } delta)
        {
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }

        if (retry?.Date is { } date)
        {
            var wait = date - _time.GetUtcNow();
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        return null;
    }

    private static HttpRequestMessage BuildRequest(ApiSource source, Call call, ApiTarget target, AuthContext auth, string? accessToken)
    {
        var uri = ApiUrls.ForSending(source, target, source.Auth.Kind == ApiAuthKind.ApiKeyQuery ? auth.Secret : null);
        var request = new HttpRequestMessage(call.Method, uri) { Content = call.Content() };
        foreach (var (name, value) in source.DefaultHeaders)
        {
            SetHeader(request, name, value);
        }

        foreach (var (name, value) in call.Headers)
        {
            SetHeader(request, name, value);
        }

        if (!request.Headers.Contains("Accept"))
        {
            request.Headers.TryAddWithoutValidation("Accept", DefaultAccept);
        }

        request.Headers.Remove("User-Agent");
        request.Headers.TryAddWithoutValidation("User-Agent", ApiHttp.UserAgent);

        switch (source.Auth.Kind)
        {
            case ApiAuthKind.ApiKeyHeader:
                SetHeader(request, source.Auth.Name!, auth.Secret!);
                break;
            case ApiAuthKind.Bearer:
                SetHeader(request, "Authorization", "Bearer " + auth.Secret);
                break;
            case ApiAuthKind.Basic:
                SetHeader(request, "Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{source.Auth.UserName}:{auth.Secret}")));
                break;
            case ApiAuthKind.ClientCredentials:
                SetHeader(request, "Authorization", "Bearer " + accessToken);
                break;
            default:
                break;
        }

        return request;
    }

    /// <summary>Sets a header, replacing an earlier value; content headers go to the content (and are dropped without one).</summary>
    private static void SetHeader(HttpRequestMessage request, string name, string value)
    {
        request.Headers.Remove(name);
        if (!request.Headers.TryAddWithoutValidation(name, value) && request.Content is { } content)
        {
            content.Headers.Remove(name);
            content.Headers.TryAddWithoutValidation(name, value);
        }
    }

    /// <param name="CheckAllowedPaths">Whether redirects must stay under the allowed paths (not for the app's own requests: the OpenAPI document, GraphQL).</param>
    /// <param name="ReadAnyBody">Read the body whatever its content type (the OpenAPI document, which may come as <c>application/vnd.oai.openapi</c> or <c>application/octet-stream</c>).</param>
    private sealed record Call(HttpMethod Method, ApiTarget Target, IReadOnlyList<KeyValuePair<string, string>> Headers, Func<HttpContent?> Content, bool FollowRedirects, bool CheckAllowedPaths, bool ReadAnyBody = false);

    /// <summary>What the client keeps per source, for all sessions: the concurrency slots, the rate, the token and the description cache.</summary>
    private sealed class SourceState(TimeProvider time, int perMinute)
    {
        public SemaphoreSlim Concurrency { get; } = new(MaxConcurrentPerSource, MaxConcurrentPerSource);

        public ApiRateLimiter Rate { get; } = new(time, perMinute);

        public SemaphoreSlim TokenGate { get; } = new(1, 1);

        public CachedToken? Token { get; set; }

        /// <summary>The token endpoint wanted the client credentials as HTTP Basic, not in the form.</summary>
        public bool TokenByBasic { get; set; }

        public CachedDescription? Description { get; set; }

        public void DropToken(string value)
        {
            if (Token is { } token && string.Equals(token.Value, value, StringComparison.Ordinal))
            {
                Token = null;
            }
        }
    }
}
