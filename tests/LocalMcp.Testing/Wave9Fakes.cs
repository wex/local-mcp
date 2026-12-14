using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Testing;

/// <summary>An <see cref="IApiSourceStore"/> in memory, with the uniqueness rule among API sources (PLAN 7g, step 9-0).</summary>
public sealed class InMemoryApiSourceStore : IApiSourceStore
{
    private readonly ConcurrentDictionary<Guid, ApiSource> _sources = new();

    public InMemoryApiSourceStore(params ApiSource[] sources)
    {
        foreach (var s in sources)
        {
            _sources[s.Id] = s;
        }
    }

    public event EventHandler? Changed;

    public Task<IReadOnlyList<ApiSource>> ListAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ApiSource>>(_sources.Values.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList());

    public Task<ApiSource?> FindAsync(string name, CancellationToken cancellationToken = default) =>
        Task.FromResult(_sources.Values.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)));

    public Task SaveAsync(ApiSource source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (_sources.Values.Any(s => s.Id != source.Id && string.Equals(s.Name, source.Name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new LocalMcpException(ErrorCode.Usage, $"An API named '{source.Name}' already exists.");
        }

        _sources[source.Id] = source;
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task RemoveAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (_sources.TryRemove(id, out _))
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// An <see cref="IApiClient"/> that answers from a script and records every call, for tests
/// above the client (tools, pages). Reads are GET and HEAD; a document starting with
/// <c>mutation</c> or <c>subscription</c> is that operation type. It applies no guards.
/// </summary>
public sealed class FakeApiClient : IApiClient
{
    private readonly ConcurrentQueue<(string Kind, ApiSource Source, object Request)> _calls = new();

    /// <summary>Answers REST requests; the default returns 200 with <c>{}</c>.</summary>
    public Func<ApiSource, ApiRequest, ApiResponse> OnSend { get; set; } = (_, _) => Json(HttpStatusCode.OK, new JsonObject());

    /// <summary>Answers GraphQL requests; the default returns 200 with <c>{"data":{}}</c>.</summary>
    public Func<ApiSource, GraphQlRequest, ApiResponse> OnGraphQl { get; set; } = (_, _) => Json(HttpStatusCode.OK, new JsonObject { ["data"] = new JsonObject() });

    /// <summary>Answers <see cref="DescribeAsync"/>; the default returns an empty object.</summary>
    public Func<ApiSource, string?, JsonNode> OnDescribe { get; set; } = (_, _) => new JsonObject();

    /// <summary>Every call: kind (<c>send</c>, <c>graphql</c>, <c>describe</c>), source and request.</summary>
    public IReadOnlyList<(string Kind, ApiSource Source, object Request)> Calls => _calls.ToArray();

    public static ApiResponse Json(HttpStatusCode status, JsonNode body) =>
        new((int)status, [new("Content-Type", "application/json")], "application/json", body, null, false, body.ToJsonString().Length, 1);

    public ApiOperation Classify(ApiSource source, ApiRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Method.ToUpperInvariant() is "GET" or "HEAD" ? ApiOperation.Read : ApiOperation.Write;
    }

    public GraphQlOperationType ParseOperation(GraphQlRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var text = request.Query.TrimStart();
        return text.StartsWith("mutation", StringComparison.Ordinal) ? GraphQlOperationType.Mutation
            : text.StartsWith("subscription", StringComparison.Ordinal) ? GraphQlOperationType.Subscription
            : GraphQlOperationType.Query;
    }

    /// <summary>Called by <see cref="Check(ApiSource, ApiRequest)"/>; throw from it to refuse. The default accepts everything.</summary>
    public Action<ApiSource, ApiRequest> OnCheck { get; set; } = (_, _) => { };

    /// <summary>Requests passed to <see cref="Check(ApiSource, ApiRequest)"/> (PLAN 7i).</summary>
    public IReadOnlyList<ApiRequest> Checked => _checked.ToArray();

    private readonly ConcurrentQueue<ApiRequest> _checked = new();

    public void Check(ApiSource source, ApiRequest request)
    {
        _checked.Enqueue(request);
        OnCheck(source, request);
    }

    /// <summary>Called by <see cref="Check(ApiSource, GraphQlRequest)"/>; throw from it to refuse. The default accepts everything.</summary>
    public Action<ApiSource, GraphQlRequest> OnCheckGraphQl { get; set; } = (_, _) => { };

    public void Check(ApiSource source, GraphQlRequest request) => OnCheckGraphQl(source, request);

    public string DisplayUrl(ApiSource source, ApiRequest request)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);
        return source.BaseUrl.TrimEnd('/') + "/" + request.Path.TrimStart('/');
    }

    public Task<ApiResponse> SendAsync(ApiSource source, ApiRequest request, ApiCallOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _calls.Enqueue(("send", source, request));
        return Task.FromResult(OnSend(source, request));
    }

    public Task<ApiResponse> GraphQlAsync(ApiSource source, GraphQlRequest request, ApiCallOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _calls.Enqueue(("graphql", source, request));
        return Task.FromResult(OnGraphQl(source, request));
    }

    public Task<JsonNode> DescribeAsync(ApiSource source, string? detail, ApiCallOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _calls.Enqueue(("describe", source, (object?)detail ?? string.Empty));
        return Task.FromResult(OnDescribe(source, detail));
    }
}
