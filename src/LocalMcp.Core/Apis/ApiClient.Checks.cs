using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Apis;

/// <summary>
/// The checks a request passes before anything is sent (PLAN 7i, "Every check before the
/// prompt"). <see cref="PrepareRest"/> and <see cref="PrepareGraphQl"/> are the only place they
/// are made: <see cref="Check(ApiSource, ApiRequest)"/> runs them and discards the result, the
/// send paths use the result, so the two can never refuse different requests.
/// </summary>
internal sealed partial class ApiClient
{
    public void Check(ApiSource source, ApiRequest request)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);
        _ = PrepareRest(source, request);
    }

    public void Check(ApiSource source, GraphQlRequest request)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);
        _ = PrepareGraphQl(source, request);
    }

    /// <summary>A REST request that passed every check: what <see cref="SendAsync"/> sends.</summary>
    private sealed record PreparedRest(HttpMethod Method, ApiTarget Target, List<KeyValuePair<string, string>> Headers, Func<HttpContent?> Content);

    /// <summary>A GraphQL request that passed every check: the endpoint and the JSON body.</summary>
    private sealed record PreparedGraphQl(ApiTarget Target, byte[] Body);

    /// <summary>
    /// Every check of a REST request, in the order <see cref="SendAsync"/> has always made them:
    /// the kind of the source, the method, the path (joined, normalised, under the base and the
    /// allowed paths) and the query, the agent's headers and their values, and the body.
    /// </summary>
    private static PreparedRest PrepareRest(ApiSource source, ApiRequest request)
    {
        if (source.Kind != ApiKind.Rest)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"The API '{source.Name}' is a GraphQL API; send GraphQL queries to it instead.");
        }

        var method = Method(request.Method);
        var target = ApiUrls.Build(source, request.Path, request.Query, checkAllowedPaths: true);
        var headers = AgentHeaders(source, request.Headers);
        var content = Body(method, request.Body);
        return new PreparedRest(method, target, headers, content);
    }

    /// <summary>
    /// Every check of a GraphQL request: the kind of the source, the document (size, syntax, the
    /// chosen operation, no subscriptions), the endpoint, and the body with its variables.
    /// </summary>
    private static PreparedGraphQl PrepareGraphQl(ApiSource source, GraphQlRequest request)
    {
        if (source.Kind != ApiKind.GraphQl)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"The API '{source.Name}' is not a GraphQL API.");
        }

        var operation = GraphQlDocument.Select(request.Query, request.OperationName);
        if (operation.Type == GraphQlOperationType.Subscription)
        {
            throw new LocalMcpException(ErrorCode.Usage, "GraphQL subscriptions are not supported; send a query or a mutation.");
        }

        return GraphQlBody(source, request);
    }

    /// <summary>The endpoint and the body of a GraphQL request (also the app's own introspection query).</summary>
    private static PreparedGraphQl GraphQlBody(ApiSource source, GraphQlRequest request)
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

        var bytes = Serialize(body, MaxRequestBodyDepth + 1, "The GraphQL variables are");
        if (bytes.LongLength > MaxRequestBodyBytes)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"The GraphQL request is larger than {MaxRequestBodyBytes} bytes.");
        }

        return new PreparedGraphQl(target, bytes);
    }

    /// <summary>The deepest nesting of a JSON request body or of GraphQL variables.</summary>
    internal const int MaxRequestBodyDepth = 64;

    /// <summary>UTF-8 JSON of <paramref name="node"/>; <see cref="ErrorCode.Usage"/> when it is nested deeper than <paramref name="maxDepth"/>.</summary>
    private static byte[] Serialize(JsonNode node, int maxDepth, string what)
    {
        try
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = maxDepth }))
            {
                node.WriteTo(writer);
            }

            return buffer.ToArray();
        }
        catch (Exception e) when (e is InvalidOperationException or JsonException)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"{what} nested more than {MaxRequestBodyDepth} levels deep.", e);
        }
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
            var bytes = Serialize(json, MaxRequestBodyDepth, "The request body is");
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
}
