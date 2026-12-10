using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.Core.Apis;

/// <summary>
/// <see cref="IApiClient"/> with every guard of PLAN 7g (see <see cref="ApiUrls"/> for the URL
/// rules, <see cref="ApiHeaderRules"/> for headers, <see cref="ApiRedactor"/> for secrets).
/// </summary>
/// <remarks>
/// <para>One call: the secret is read, then the call waits for one of the source's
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
        if (source.Kind != ApiKind.Rest)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"The API '{source.Name}' is a GraphQL API; send GraphQL queries to it instead.");
        }

        var method = Method(request.Method);
        var target = ApiUrls.Build(source, request.Path, request.Query, checkAllowedPaths: true);
        var headers = AgentHeaders(source, request.Headers);
        var content = Body(method, request.Body);
        var call = new Call(method, target, headers, content, FollowRedirects: method == HttpMethod.Get || method == HttpMethod.Head, CheckAllowedPaths: true);
        var (raw, redactor, started) = await ExecuteAsync(source, call, limits, cancellationToken).ConfigureAwait(false);
        return ToApiResponse(raw, limits.MaxBytes, redactor, started);
    }

    public async Task<ApiResponse> GraphQlAsync(ApiSource source, GraphQlRequest request, ApiCallOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);
        var limits = CheckOptions(options);
        if (source.Kind != ApiKind.GraphQl)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"The API '{source.Name}' is not a GraphQL API.");
        }

        var operation = GraphQlDocument.Select(request.Query, request.OperationName);
        if (operation.Type == GraphQlOperationType.Subscription)
        {
            throw new LocalMcpException(ErrorCode.Usage, "GraphQL subscriptions are not supported; send a query or a mutation.");
        }

        var (raw, redactor, started) = await PostGraphQlAsync(source, request, limits, cancellationToken).ConfigureAwait(false);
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

    private Task<(RawResponse Raw, ApiRedactor Redactor, long Started)> PostGraphQlAsync(ApiSource source, GraphQlRequest request, ApiLimits limits, CancellationToken cancellationToken)
    {
        var target = ApiUrls.Build(source, null, null, checkAllowedPaths: false);
        var body = new JsonObject { ["query"] = request.Query };
        if (request.Variables is not null)
        {
            body["variables"] = request.Variables.DeepClone();
        }

        if (!string.IsNullOrEmpty(request.OperationName))
        {
            body["operationName"] = request.OperationName;
        }

        var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        if (bytes.LongLength > MaxRequestBodyBytes)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"The GraphQL request is larger than {MaxRequestBodyBytes} bytes.");
        }

        var headers = new List<KeyValuePair<string, string>> { new("Accept", "application/graphql-response+json, application/json;q=0.9") };
        var call = new Call(HttpMethod.Post, target, headers, () => JsonContent(bytes), FollowRedirects: false, CheckAllowedPaths: false);
        return ExecuteAsync(source, call, limits, cancellationToken);
    }

    private static HttpMethod Method(string? method) => method?.Trim().ToUpperInvariant() switch
    {
        "GET" => HttpMethod.Get,
        "HEAD" => HttpMethod.Head,
        "POST" => HttpMethod.Post,
        "PUT" => HttpMethod.Put,
        "PATCH" => HttpMethod.Patch,
        "DELETE" => HttpMethod.Delete,
        _ => throw new LocalMcpException(ErrorCode.Usage, $"The method '{ApiUrls.Shorten(method, 20)}' is not allowed: use GET, HEAD, POST, PUT, PATCH or DELETE."),
    };

    /// <summary>The agent's headers, checked: only the safe set and the source's allowed names, never authentication or framing.</summary>
    private static List<KeyValuePair<string, string>> AgentHeaders(ApiSource source, IReadOnlyDictionary<string, string>? headers)
    {
        var result = new List<KeyValuePair<string, string>>();
        if (headers is null)
        {
            return result;
        }

        foreach (var (name, value) in headers)
        {
            if (!ApiHeaderRules.IsToken(name))
            {
                throw new LocalMcpException(ErrorCode.Usage, $"'{ApiUrls.Shorten(name, 60)}' is not a valid header name.");
            }

            var authHeader = source.Auth.Kind == ApiAuthKind.ApiKeyHeader && string.Equals(name, source.Auth.Name, StringComparison.OrdinalIgnoreCase);
            if (ApiHeaderRules.IsForbidden(name) || authHeader)
            {
                throw new LocalMcpException(ErrorCode.Usage, $"The header '{name}' is set by local-mcp and cannot be set by a request.");
            }

            if (!ApiHeaderRules.AgentMaySet(name, source.AllowedRequestHeaders))
            {
                var allowed = ApiHeaderRules.SafeRequestHeaders.Concat(source.AllowedRequestHeaders);
                throw new LocalMcpException(ErrorCode.Usage, $"The header '{name}' is not allowed for the API '{source.Name}'. Allowed: {string.Join(", ", allowed)}.");
            }

            if (!ApiHeaderRules.IsValidValue(value))
            {
                throw new LocalMcpException(ErrorCode.Usage, $"The value of the header '{name}' has a line break or control character, or is longer than {ApiHeaderRules.MaxValueLength} characters.");
            }

            result.Add(new(name, value));
        }

        return result;
    }

    private static Func<HttpContent?> Body(HttpMethod method, ApiBody? body)
    {
        if (body is null || (body.Json is null && body.Form is null))
        {
            return () => null;
        }

        if (method == HttpMethod.Get || method == HttpMethod.Head)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"A {method.Method} request has no body.");
        }

        if (body.Json is { } json)
        {
            var bytes = Encoding.UTF8.GetBytes(json.ToJsonString());
            if (bytes.LongLength > MaxRequestBodyBytes)
            {
                throw new LocalMcpException(ErrorCode.Usage, $"The request body is larger than {MaxRequestBodyBytes} bytes.");
            }

            return () => JsonContent(bytes);
        }

        var form = body.Form!.Select(p => new KeyValuePair<string, string>(p.Key ?? string.Empty, p.Value ?? string.Empty)).ToList();
        if (form.Any(p => p.Key.Length == 0))
        {
            throw new LocalMcpException(ErrorCode.Usage, "A form field has an empty name.");
        }

        if (form.Sum(p => (long)p.Key.Length + p.Value.Length) > MaxRequestBodyBytes / 3)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"The form body is larger than the limit of a request body.");
        }

        return () => new FormUrlEncodedContent(form);
    }

    private static ByteArrayContent JsonContent(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return content;
    }

    private SourceState State(ApiSource source) =>
        _states.GetOrAdd(source.Id, static (_, args) => new SourceState(args.Time, args.PerMinute), (Time: _time, PerMinute: source.RequestsPerMinute));

    /// <summary>
    /// Sends <paramref name="call"/> with every guard and limit and reads the body (at most the cap
    /// plus one byte). Returns the raw response, the redactor with every secret of the call, and
    /// the call's start.
    /// </summary>
    private async Task<(RawResponse Raw, ApiRedactor Redactor, long Started)> ExecuteAsync(ApiSource source, Call call, ApiLimits limits, CancellationToken cancellationToken)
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
            var auth = await AuthAsync(source, redactor, token).ConfigureAwait(false);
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

                        var raw = await ReadAsync(response, call.Method == HttpMethod.Head, limits.MaxBytes, redactor, token).ConfigureAwait(false);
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
    private sealed record Call(HttpMethod Method, ApiTarget Target, IReadOnlyList<KeyValuePair<string, string>> Headers, Func<HttpContent?> Content, bool FollowRedirects, bool CheckAllowedPaths);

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
