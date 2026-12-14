using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Apis;

internal sealed partial class ApiClient
{
    /// <summary>The largest OpenAPI document or introspection answer read.</summary>
    public const long MaxDescriptionBytes = 5L * 1024 * 1024;

    /// <summary>How long a fetched description is reused.</summary>
    internal static readonly TimeSpan DescriptionLifetime = TimeSpan.FromMinutes(10);

    internal const string IntrospectionQuery = """
        query LocalMcpIntrospection {
          __schema {
            queryType { name }
            mutationType { name }
            subscriptionType { name }
            types {
              kind name description
              fields(includeDeprecated: true) {
                name description
                args { name description type { ...TypeRef } defaultValue }
                type { ...TypeRef }
                isDeprecated deprecationReason
              }
              inputFields { name description type { ...TypeRef } defaultValue }
              interfaces { ...TypeRef }
              enumValues(includeDeprecated: true) { name description isDeprecated deprecationReason }
              possibleTypes { ...TypeRef }
            }
          }
        }
        fragment TypeRef on __Type {
          kind name
          ofType { kind name ofType { kind name ofType { kind name ofType { kind name ofType { kind name ofType { kind name ofType { kind name } } } } } } }
        }
        """;

    /// <summary>A description document (redacted), kept per source for <see cref="DescriptionLifetime"/>.</summary>
    private sealed record CachedDescription(string Key, byte[] Document, DateTimeOffset Until);

    public async Task<JsonNode> DescribeAsync(ApiSource source, string? detail, ApiCallOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        var limits = CheckOptions(options);
        var state = State(source);
        var key = DescriptionKey(source);

        // A call with an overridden secret (the APIs page's Test) always asks the API, and what it
        // gets is not kept: the cache holds only what the stored secret was given.
        var overridden = options.SecretOverride is not null;
        var document = !overridden && state.Description is { } cached && cached.Key == key && _time.GetUtcNow() < cached.Until
            ? cached.Document
            : null;
        if (document is null)
        {
            var fetchLimits = limits with { MaxBytes = MaxDescriptionBytes };
            document = source.Kind == ApiKind.GraphQl
                ? await FetchIntrospectionAsync(source, fetchLimits, options.SecretOverride, cancellationToken).ConfigureAwait(false)
                : await FetchOpenApiAsync(source, fetchLimits, options.SecretOverride, cancellationToken).ConfigureAwait(false);
            if (!overridden)
            {
                state.Description = new CachedDescription(key, document, _time.GetUtcNow() + DescriptionLifetime);
            }
        }

        using var parsed = JsonDocument.Parse(document, new JsonDocumentOptions { MaxDepth = 256 });
        return source.Kind == ApiKind.GraphQl
            ? GraphQlSchemaSummary.Build(source, parsed.RootElement, detail, limits.MaxBytes)
            : OpenApiSummary.Build(source, parsed.RootElement, detail, limits.MaxBytes);
    }

    private static string DescriptionKey(ApiSource source) =>
        string.Join('\n', source.Kind, source.BaseUrl, source.OpenApiUrl, source.Auth.Kind, source.Auth.Name, source.Auth.UserName, source.Auth.TokenUrl);

    private async Task<byte[]> FetchOpenApiAsync(ApiSource source, ApiLimits limits, string? secretOverride, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(source.OpenApiUrl))
        {
            throw new LocalMcpException(ErrorCode.ApiError, $"The API '{source.Name}' has no OpenAPI document set up, so there is no description. Use the API's own documentation, or ask the user to add the OpenAPI URL in the app.");
        }

        var target = OpenApiTarget(source, source.OpenApiUrl.Trim());
        var headers = new List<KeyValuePair<string, string>> { new("Accept", OpenApiAccept) };
        var call = new Call(HttpMethod.Get, target, headers, () => null, FollowRedirects: true, CheckAllowedPaths: false, ReadAnyBody: true);
        var (raw, redactor, _) = await ExecuteAsync(source, call, limits, secretOverride, cancellationToken).ConfigureAwait(false);
        if (raw.Status is < 200 or >= 300)
        {
            throw new LocalMcpException(ErrorCode.ApiError, $"The OpenAPI document of the API '{source.Name}' could not be fetched: HTTP {raw.Status}.{Excerpt(raw, redactor)}");
        }

        if (raw.Body is null || raw.Bytes > MaxDescriptionBytes)
        {
            throw new LocalMcpException(ErrorCode.ApiError, $"The OpenAPI document of the API '{source.Name}' is larger than {MaxDescriptionBytes / (1024 * 1024)} MiB, which local-mcp does not read.");
        }

        // JSON by its content type is read as JSON only. Anything else that starts like JSON is
        // tried as JSON first; YAML by its content type or the URL's extension, and a document with
        // a generic type (none, text/plain, octet-stream), is read as YAML.
        var text = Decode(raw.Body, raw.Charset, truncated: false);
        var media = raw.MediaType;
        if (IsJsonMediaType(media))
        {
            return OpenApiJson(source, text, redactor, mustBeJson: true)!;
        }

        if (text.AsSpan().TrimStart().StartsWith("{", StringComparison.Ordinal) && OpenApiJson(source, text, redactor, mustBeJson: false) is { } json)
        {
            return json;
        }

        if (media is null || YamlMediaTypes.Contains(media) || GenericMediaTypes.Contains(media)
            || target.Relative.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || target.Relative.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
        {
            return OpenApiYaml(source, text, redactor);
        }

        throw new LocalMcpException(ErrorCode.ApiError, $"The OpenAPI document of the API '{source.Name}' is not JSON or YAML ({media}).");
    }

    /// <summary>What the OpenAPI document is asked for as: JSON first, YAML too.</summary>
    private const string OpenApiAccept = "application/json, application/vnd.oai.openapi+json;q=0.9, application/yaml;q=0.8, application/vnd.oai.openapi;q=0.8, */*;q=0.5";

    /// <summary>Content types of a YAML document (<c>application/vnd.oai.openapi</c> is OpenAPI's own, in YAML).</summary>
    private static readonly string[] YamlMediaTypes = ["application/yaml", "application/x-yaml", "text/yaml", "text/x-yaml", "application/vnd.oai.openapi"];

    /// <summary>Content types that say nothing about the format: the document is sniffed.</summary>
    private static readonly string[] GenericMediaTypes = ["text/plain", "application/octet-stream", "binary/octet-stream"];

    private static bool IsJsonMediaType(string? media) =>
        media is "application/json" or "text/json" || (media is not null && media.EndsWith("+json", StringComparison.Ordinal));

    /// <summary>
    /// The document as JSON, redacted. Null when it is not valid JSON and <paramref name="mustBeJson"/>
    /// is false (a YAML document that starts like JSON is then read as YAML).
    /// </summary>
    private static byte[]? OpenApiJson(ApiSource source, string text, ApiRedactor redactor, bool mustBeJson)
    {
        var bytes = Encoding.UTF8.GetBytes(redactor.Redact(text).TrimStart());
        try
        {
            using var check = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 256 });
            return bytes;
        }
        catch (JsonException) when (!mustBeJson)
        {
            return null;
        }
        catch (JsonException)
        {
            throw new LocalMcpException(ErrorCode.ApiError, $"The OpenAPI document of the API '{source.Name}' is not valid JSON.");
        }
    }

    /// <summary>The YAML document converted to JSON under the caps of <see cref="YamlJson"/>, redacted.</summary>
    private static byte[] OpenApiYaml(ApiSource source, string text, ApiRedactor redactor)
    {
        JsonNode? node;
        try
        {
            node = YamlJson.Parse(text);
        }
        catch (InvalidDataException e)
        {
            throw new LocalMcpException(ErrorCode.ApiError, redactor.Redact($"The OpenAPI document of the API '{source.Name}' {e.Message}"), e);
        }

        return YamlJson.ToUtf8(redactor.Redact(node));
    }

    private static ApiTarget OpenApiTarget(ApiSource source, string openApiUrl)
    {
        if (Uri.TryCreate(openApiUrl, UriKind.Absolute, out var absolute) && (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps))
        {
            if (!ApiUrls.IsAllowedEndpoint(openApiUrl, allowQuery: true, out var uri) || !ApiUrls.SameOrigin(uri!, ApiUrls.BaseOf(source)))
            {
                throw new LocalMcpException(ErrorCode.ApiError, $"The OpenAPI URL of the API '{source.Name}' is not on the API's own host; fix it in the app.");
            }

            var query = uri!.Query.TrimStart('?');
            return new ApiTarget(uri.GetLeftPart(UriPartial.Path) + (query.Length > 0 ? "?" + query : string.Empty), uri.AbsolutePath, query);
        }

        if (!OpenApiRelative.TrySplit(openApiUrl, out var path, out var rawQuery))
        {
            throw new LocalMcpException(ErrorCode.ApiError, $"The OpenAPI URL of the API '{source.Name}' is not valid; fix it in the app.");
        }

        var built = ApiUrls.Build(source, path, null, checkAllowedPaths: false);
        return rawQuery.Length == 0 ? built : new ApiTarget(built.Text + "?" + rawQuery, built.Relative, rawQuery);
    }

    private async Task<byte[]> FetchIntrospectionAsync(ApiSource source, ApiLimits limits, string? secretOverride, CancellationToken cancellationToken)
    {
        var introspection = GraphQlBody(source, new GraphQlRequest(IntrospectionQuery) { OperationName = "LocalMcpIntrospection" });
        var (raw, redactor, _) = await PostGraphQlAsync(source, introspection, limits, secretOverride, cancellationToken).ConfigureAwait(false);
        if (raw.Body is null || raw.Bytes > MaxDescriptionBytes)
        {
            throw new LocalMcpException(ErrorCode.ApiError, $"The schema of the GraphQL API '{source.Name}' is larger than {MaxDescriptionBytes / (1024 * 1024)} MiB, which local-mcp does not read.");
        }

        var text = redactor.Redact(Decode(raw.Body, raw.Charset, truncated: false));
        var bytes = Encoding.UTF8.GetBytes(text);
        string? problem;
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 256 });
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("__schema", out var schema) && schema.ValueKind == JsonValueKind.Object
                && schema.TryGetProperty("types", out var types) && types.ValueKind == JsonValueKind.Array)
            {
                return Encoding.UTF8.GetBytes(schema.GetRawText());
            }

            problem = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array
                && errors.GetArrayLength() > 0 && errors[0].ValueKind == JsonValueKind.Object && errors[0].TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.String
                    ? " " + ApiUrls.Shorten(message.GetString(), 200)
                    : null;
        }
        catch (JsonException)
        {
            problem = null;
        }

        throw new LocalMcpException(
            ErrorCode.ApiError,
            $"The GraphQL API '{source.Name}' did not answer the introspection query with a schema (HTTP {raw.Status}); it may have introspection turned off.{problem ?? Excerpt(raw, redactor)}");
    }

    /// <summary>A short, redacted start of the body for an error message, with a leading space; empty when there is none.</summary>
    private static string Excerpt(RawResponse raw, ApiRedactor redactor)
    {
        if (raw.Body is not { Length: > 0 } body || KindOf(raw.MediaType) == BodyKind.Other)
        {
            return string.Empty;
        }

        var start = body.AsSpan(0, Math.Min(body.Length, 600));
        var text = redactor.RedactPrefix(Decode(start, raw.Charset, truncated: start.Length < body.Length));
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length == 0 ? string.Empty : " " + ApiUrls.Shorten(text, 200);
    }

    /// <summary>The same excerpt for an <see cref="ApiResponse"/> (the loader's error messages).</summary>
    internal static string Excerpt(ApiResponse response)
    {
        var text = response.Json?.ToJsonString() ?? response.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        text = text.Length > 1000 ? text[..1000] : text;
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return " " + ApiUrls.Shorten(text, 200);
    }
}
