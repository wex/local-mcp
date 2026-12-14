using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LocalMcp.Core.Apis;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.Core.Tests.Apis;

/// <summary>A request as the handler saw it (the message itself is disposed after sending).</summary>
internal sealed record SeenRequest(string Method, Uri Uri, Dictionary<string, string> Headers, string? Body, string? ContentType);

/// <summary>An <see cref="HttpMessageHandler"/> that answers from a script and records every request.</summary>
internal sealed class ScriptedHandler : HttpMessageHandler
{
    private readonly ConcurrentQueue<SeenRequest> _seen = new();

    public ScriptedHandler(Func<SeenRequest, CancellationToken, Task<HttpResponseMessage>> respond)
    {
        Respond = respond;
    }

    public ScriptedHandler(Func<SeenRequest, HttpResponseMessage> respond)
        : this((r, _) => Task.FromResult(respond(r)))
    {
    }

    public Func<SeenRequest, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; }

    public IReadOnlyList<SeenRequest> Seen => _seen.ToArray();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in request.Headers)
        {
            headers[name] = string.Join(", ", values);
        }

        string? body = null;
        string? contentType = null;
        if (request.Content is { } content)
        {
            foreach (var (name, values) in content.Headers)
            {
                headers[name] = string.Join(", ", values);
            }

            body = await content.ReadAsStringAsync(cancellationToken);
            contentType = content.Headers.ContentType?.MediaType;
        }

        var seen = new SeenRequest(request.Method.Method, request.RequestUri!, headers, body, contentType);
        _seen.Enqueue(seen);
        var response = await Respond(seen, cancellationToken);
        response.RequestMessage ??= request;
        return response;
    }
}

internal static class Http
{
    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK, string mediaType = "application/json") =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, mediaType) };

    public static HttpResponseMessage Json(JsonNode json, HttpStatusCode status = HttpStatusCode.OK) => Json(json.ToJsonString(), status);

    public static HttpResponseMessage Text(string text, string mediaType = "text/plain", HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(text, Encoding.UTF8, mediaType) };

    public static HttpResponseMessage Bytes(byte[] bytes, string? mediaType)
    {
        var content = new ByteArrayContent(bytes);
        if (mediaType is not null)
        {
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
        }

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    public static HttpResponseMessage Redirect(string location, HttpStatusCode status = HttpStatusCode.Found)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(string.Empty) };
        response.Headers.TryAddWithoutValidation("Location", location);
        return response;
    }

    public static HttpResponseMessage Status(HttpStatusCode status) => new(status) { Content = new StringContent(string.Empty) };
}

/// <summary>Sources and a client wired to a scripted handler, a fake clock and an in-memory secret store.</summary>
internal sealed class ApiKit : IDisposable
{
    public ApiKit(Func<SeenRequest, HttpResponseMessage>? respond = null)
    {
        Handler = new ScriptedHandler(respond ?? (_ => Http.Json("{}")));
        Client = new ApiClient(Secrets, Time, Handler);
    }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));

    public InMemorySecretStore Secrets { get; } = new();

    public ScriptedHandler Handler { get; }

    public ApiClient Client { get; }

    public static ApiCallOptions Options(long maxBytes = 32 * 1024, int seconds = 30) => new(new ApiLimits(maxBytes, TimeSpan.FromSeconds(seconds)));

    public static ApiSource Rest(string baseUrl = "https://api.example.com/v1", Func<ApiSource, ApiSource>? configure = null)
    {
        var source = new ApiSource { Name = "shop", Kind = ApiKind.Rest, BaseUrl = baseUrl, RequestsPerMinute = 6000 };
        return configure is null ? source : configure(source);
    }

    public static ApiSource GraphQl(string endpoint = "https://api.example.com/graphql", Func<ApiSource, ApiSource>? configure = null)
    {
        var source = new ApiSource { Name = "graph", Kind = ApiKind.GraphQl, BaseUrl = endpoint, RequestsPerMinute = 6000 };
        return configure is null ? source : configure(source);
    }

    public Task<ApiResponse> GetAsync(ApiSource source, string path, ApiCallOptions? options = null, IReadOnlyList<KeyValuePair<string, string>>? query = null, IReadOnlyDictionary<string, string>? headers = null) =>
        Client.SendAsync(
            source,
            new ApiRequest("GET", path) { Query = query ?? [], Headers = headers ?? new Dictionary<string, string>() },
            options ?? Options(),
            Ct);

    /// <summary>Lets the fake clock run until <paramref name="task"/> completes (timers fire in steps of <paramref name="step"/>).</summary>
    public async Task<T> RunAsync<T>(Task<T> task, TimeSpan step, int maxSteps = 10_000)
    {
        for (var i = 0; i < maxSteps && !task.IsCompleted; i++)
        {
            await Task.Delay(1, Ct);
            if (!task.IsCompleted)
            {
                Time.Advance(step);
            }
        }

        return await task;
    }

    public void Dispose() => Client.Dispose();
}

internal static class Expect
{
    public static async Task<LocalMcpException> FailsAsync(Func<Task> action, ErrorCode code)
    {
        var e = await Assert.ThrowsAsync<LocalMcpException>(action);
        Assert.True(e.Code == code, $"Expected {code} but got {e.Code}: {e.Message}");
        return e;
    }

    public static LocalMcpException Fails(Action action, ErrorCode code)
    {
        var e = Assert.Throws<LocalMcpException>(action);
        Assert.True(e.Code == code, $"Expected {code} but got {e.Code}: {e.Message}");
        return e;
    }
}

/// <summary>A secret store that counts reads and can fail them (to prove a call never reads it).</summary>
internal sealed class CountingSecretStore : ISecretStore
{
    private readonly InMemorySecretStore _inner = new();
    private int _reads;

    public int Reads => _reads;

    /// <summary>When true, a read fails the test.</summary>
    public bool FailReads { get; set; }

    public Task SetAsync(Guid profileId, SecretKind kind, string secret, CancellationToken cancellationToken = default) =>
        _inner.SetAsync(profileId, kind, secret, cancellationToken);

    public Task<string?> GetAsync(Guid profileId, SecretKind kind, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _reads);
        if (FailReads)
        {
            Assert.Fail("The secret store was read.");
        }

        return _inner.GetAsync(profileId, kind, cancellationToken);
    }

    public Task RemoveAsync(Guid profileId, SecretKind kind, CancellationToken cancellationToken = default) =>
        _inner.RemoveAsync(profileId, kind, cancellationToken);

    public Task RemoveAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        _inner.RemoveAsync(profileId, cancellationToken);
}

/// <summary>A secret store whose every read fails the test.</summary>
internal sealed class FailingSecretStore : ISecretStore
{
    public Task SetAsync(Guid profileId, SecretKind kind, string secret, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<string?> GetAsync(Guid profileId, SecretKind kind, CancellationToken cancellationToken = default)
    {
        Assert.Fail("The secret store was read.");
        return Task.FromResult<string?>(null);
    }

    public Task RemoveAsync(Guid profileId, SecretKind kind, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task RemoveAsync(Guid profileId, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
