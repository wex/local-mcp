using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Apis;

/// <summary>
/// What <c>api_describe</c> shows for a REST API: a summary of an OpenAPI 3.x or Swagger 2.0
/// document (paths, methods, parameters, request bodies, short descriptions), or one path
/// prefix in full with <c>$ref</c>s resolved (<see cref="MaxRefDepth"/> levels, cycles left as
/// <c>$ref</c>). Output that would exceed the byte cap is shortened step by step, and says so.
/// </summary>
internal static class OpenApiSummary
{
    public const int MaxRefDepth = 8;

    /// <summary>The most JSON nodes a detail builds before it stops resolving.</summary>
    public const int MaxNodes = 100_000;

    private static readonly string[] Methods = ["get", "put", "post", "delete", "options", "head", "patch", "trace"];

    public static JsonNode Build(ApiSource source, JsonElement root, string? detail, long maxBytes)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("paths", out var paths) || paths.ValueKind != JsonValueKind.Object
            || !(root.TryGetProperty("openapi", out _) || root.TryGetProperty("swagger", out _)))
        {
            throw new LocalMcpException(ErrorCode.ApiError, $"The OpenAPI document of the API '{source.Name}' is not an OpenAPI or Swagger document (it has no 'openapi' or 'swagger' version and 'paths').");
        }

        var items = paths.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Object).Select(p => (p.Name, p.Value)).ToList();
        if (string.IsNullOrWhiteSpace(detail))
        {
            return Summary(root, items, maxBytes, null);
        }

        var prefix = detail.Trim();
        if (!prefix.StartsWith('/'))
        {
            prefix = "/" + prefix;
        }

        if (prefix.Length > 1)
        {
            prefix = prefix.TrimEnd('/');
        }

        var matched = items.Where(p => Under(p.Name, prefix, StringComparison.Ordinal)).ToList();
        if (matched.Count == 0)
        {
            matched = items.Where(p => Under(p.Name, prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (matched.Count == 0)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"No path in the OpenAPI document of the API '{source.Name}' is '{ApiUrls.Shorten(prefix, 100)}' or under it. Describe the API without a detail to see its paths.");
        }

        var budget = MaxNodes;
        var full = Header(root);
        var detailed = new JsonObject();
        foreach (var (name, item) in matched)
        {
            detailed[name] = Resolve(item, root, 0, [], ref budget);
        }

        full["paths"] = detailed;
        if (budget < 0)
        {
            full["note"] = "The description was cut: it references more schemas than local-mcp expands. Parts not expanded are left as $ref.";
        }

        var size = Size(full);
        if (size <= maxBytes)
        {
            return full;
        }

        return Summary(root, matched, maxBytes, string.Create(CultureInfo.InvariantCulture, $"The full description of these paths is {size} bytes, more than the limit of {maxBytes}; this is a summary. Ask for a longer path prefix, or a larger max_bytes."));
    }

    internal static long Size(JsonNode node) => Encoding.UTF8.GetByteCount(node.ToJsonString());

    private static bool Under(string path, string prefix, StringComparison comparison) =>
        prefix == "/" || string.Equals(path, prefix, comparison) || string.Equals(path.TrimEnd('/'), prefix, comparison)
        || (path.Length > prefix.Length && path.StartsWith(prefix, comparison) && path[prefix.Length] == '/');

    private static JsonObject Header(JsonElement root)
    {
        var header = new JsonObject();
        if (root.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object)
        {
            AddString(header, "title", info, "title", 200);
            AddString(header, "version", info, "version", 60);
            AddString(header, "description", info, "description", 300);
        }

        if (root.TryGetProperty("openapi", out var openapi) && openapi.ValueKind == JsonValueKind.String)
        {
            header["openapi"] = openapi.GetString();
        }
        else if (root.TryGetProperty("swagger", out var swagger) && swagger.ValueKind == JsonValueKind.String)
        {
            header["swagger"] = swagger.GetString();
        }

        if (root.TryGetProperty("servers", out var servers) && servers.ValueKind == JsonValueKind.Array)
        {
            var urls = new JsonArray();
            foreach (var server in servers.EnumerateArray().Take(10))
            {
                if (server.ValueKind == JsonValueKind.Object && server.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String)
                {
                    urls.Add(ApiUrls.Shorten(url.GetString(), 200));
                }
            }

            header["servers"] = urls;
        }
        else if (root.TryGetProperty("basePath", out var basePath) && basePath.ValueKind == JsonValueKind.String)
        {
            header["basePath"] = basePath.GetString();
        }

        header["pathsNote"] = "Paths are as the document writes them, relative to its server URL (servers or basePath); send them relative to the API's base URL.";
        return header;
    }

    /// <summary>The summary of <paramref name="items"/>, shortened step by step until it fits <paramref name="maxBytes"/>.</summary>
    private static JsonObject Summary(JsonElement root, List<(string Name, JsonElement Item)> items, long maxBytes, string? note)
    {
        var operations = items.Select(p => (p.Name, Operations: Operations(root, p.Item))).ToList();
        for (var level = 1; level <= 3; level++)
        {
            var summary = Header(root);
            summary["pathCount"] = items.Count;
            var list = new JsonArray();
            foreach (var (name, ops) in operations)
            {
                list.Add(PathEntry(name, ops, level));
            }

            summary["paths"] = list;
            var levelNote = level switch
            {
                1 => null,
                2 => "Shortened to fit the byte limit: parameters and request bodies are left out.",
                _ => "Shortened to fit the byte limit: only the methods of each path.",
            };
            SetNote(summary, note, levelNote, "Ask for one path prefix as the detail to see its operations in full.");
            if (Size(summary) <= maxBytes)
            {
                return summary;
            }
        }

        // Level 4: as many paths (methods only) as fit.
        var cut = Header(root);
        cut["pathCount"] = items.Count;
        var shown = new JsonArray();
        cut["paths"] = shown;
        SetNote(cut, note, string.Create(CultureInfo.InvariantCulture, $"Shortened to fit the byte limit: only the first paths of {items.Count} are listed."), "Ask for one path prefix as the detail to see its operations in full.");
        var used = Size(cut) + 64;
        var count = 0;
        foreach (var (name, ops) in operations)
        {
            var entry = PathEntry(name, ops, 3);
            var size = Size(entry) + 1;
            if (used + size > maxBytes)
            {
                break;
            }

            shown.Add(entry);
            used += size;
            count++;
        }

        cut["pathsShown"] = count;
        return cut;
    }

    private static void SetNote(JsonObject summary, string? note, string? levelNote, string hint)
    {
        var parts = new[] { note, levelNote, levelNote is null && note is null ? null : hint }.Where(p => p is not null);
        var text = string.Join(" ", parts);
        if (text.Length > 0)
        {
            summary["note"] = text;
        }
    }

    private static JsonObject PathEntry(string name, List<Operation> operations, int level)
    {
        var entry = new JsonObject { ["path"] = name };
        if (level >= 3)
        {
            entry["methods"] = string.Join(", ", operations.Select(o => o.Method));
            return entry;
        }

        var list = new JsonArray();
        foreach (var op in operations)
        {
            var node = new JsonObject { ["method"] = op.Method };
            if (op.Summary is not null)
            {
                node["summary"] = op.Summary;
            }

            if (level == 1)
            {
                if (op.OperationId is not null)
                {
                    node["operationId"] = op.OperationId;
                }

                if (op.Parameters.Count > 0)
                {
                    node["parameters"] = new JsonArray([.. op.Parameters.Select(p => (JsonNode)JsonValue.Create(p))]);
                }

                if (op.Body is not null)
                {
                    node["body"] = op.Body;
                }
            }

            if (op.Deprecated)
            {
                node["deprecated"] = true;
            }

            list.Add(node);
        }

        entry["operations"] = list;
        return entry;
    }

    private sealed record Operation(string Method, string? Summary, string? OperationId, List<string> Parameters, string? Body, bool Deprecated);

    private static List<Operation> Operations(JsonElement root, JsonElement item)
    {
        var shared = item.TryGetProperty("parameters", out var p) && p.ValueKind == JsonValueKind.Array ? p.EnumerateArray().ToList() : [];
        var result = new List<Operation>();
        foreach (var method in Methods)
        {
            if (!item.TryGetProperty(method, out var op) || op.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var summary = Text(op, "summary") ?? FirstLine(Text(op, "description"));
            var parameters = new List<string>();
            string? body = null;
            var own = op.TryGetProperty("parameters", out var ps) && ps.ValueKind == JsonValueKind.Array ? ps.EnumerateArray().ToList() : [];
            foreach (var raw in shared.Concat(own))
            {
                var parameter = Deref(root, raw);
                if (parameter.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var name = Text(parameter, "name") ?? "?";
                var location = Text(parameter, "in") ?? "?";
                if (location == "body")
                {
                    body = "body: " + SchemaName(root, parameter.TryGetProperty("schema", out var bodySchema) ? bodySchema : default);
                    continue;
                }

                var type = parameter.TryGetProperty("schema", out var schema) ? SchemaName(root, schema) : Text(parameter, "type") ?? "?";
                var required = parameter.TryGetProperty("required", out var r) && r.ValueKind == JsonValueKind.True;
                var text = $"{name} ({location}, {type}{(required ? ", required" : string.Empty)})";
                parameters.RemoveAll(x => x.StartsWith(name + " (" + location + ",", StringComparison.Ordinal));
                parameters.Add(text);
            }

            if (op.TryGetProperty("requestBody", out var requestBody))
            {
                body = RequestBody(root, Deref(root, requestBody));
            }

            var deprecated = op.TryGetProperty("deprecated", out var d) && d.ValueKind == JsonValueKind.True;
            result.Add(new Operation(method.ToUpperInvariant(), summary is null ? null : ApiUrls.Shorten(summary, 160), Text(op, "operationId"), parameters, body, deprecated));
        }

        return result;
    }

    private static string? RequestBody(JsonElement root, JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var parts = content.EnumerateObject()
            .Select(c => c.Name + ": " + (c.Value.ValueKind == JsonValueKind.Object && c.Value.TryGetProperty("schema", out var s) ? SchemaName(root, s) : "?"))
            .Take(5);
        var required = body.TryGetProperty("required", out var r) && r.ValueKind == JsonValueKind.True;
        return string.Join("; ", parts) + (required ? " (required)" : string.Empty);
    }

    /// <summary>A short name for a schema: the last part of its <c>$ref</c>, or its type (<c>array of X</c>).</summary>
    private static string SchemaName(JsonElement root, JsonElement schema, int depth = 0)
    {
        if (schema.ValueKind != JsonValueKind.Object || depth > 4)
        {
            return "?";
        }

        if (schema.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String)
        {
            var text = reference.GetString()!;
            return text[(text.LastIndexOf('/') + 1)..];
        }

        var type = schema.TryGetProperty("type", out var t)
            ? t.ValueKind == JsonValueKind.String ? t.GetString() : t.ValueKind == JsonValueKind.Array ? string.Join("|", t.EnumerateArray().Select(x => x.ToString())) : null
            : null;
        if (type == "array" && schema.TryGetProperty("items", out var items))
        {
            return "array of " + SchemaName(root, items, depth + 1);
        }

        if (type is null)
        {
            foreach (var combinator in new[] { "oneOf", "anyOf", "allOf" })
            {
                if (schema.TryGetProperty(combinator, out var options) && options.ValueKind == JsonValueKind.Array)
                {
                    return combinator + "(" + string.Join(", ", options.EnumerateArray().Take(5).Select(o => SchemaName(root, o, depth + 1))) + ")";
                }
            }
        }

        var format = Text(schema, "format");
        return (type ?? "object") + (format is null ? string.Empty : $" ({format})");
    }

    private static JsonElement Deref(JsonElement root, JsonElement element)
    {
        for (var i = 0; i < MaxRefDepth && element.ValueKind == JsonValueKind.Object && element.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String; i++)
        {
            if (Pointer(root, reference.GetString()!) is not { } target)
            {
                break;
            }

            element = target;
        }

        return element;
    }

    /// <summary>The element a local JSON pointer reference (<c>#/components/schemas/X</c>) names, or null.</summary>
    private static JsonElement? Pointer(JsonElement root, string reference)
    {
        if (!reference.StartsWith("#/", StringComparison.Ordinal))
        {
            return null;
        }

        var current = root;
        foreach (var raw in reference[2..].Split('/'))
        {
            string part;
            try
            {
                part = Uri.UnescapeDataString(raw).Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            }
            catch (UriFormatException)
            {
                return null;
            }

            if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(part, out var next))
            {
                current = next;
            }
            else if (current.ValueKind == JsonValueKind.Array && int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < current.GetArrayLength())
            {
                current = current[index];
            }
            else
            {
                return null;
            }
        }

        return current;
    }

    /// <summary>A copy of <paramref name="element"/> with local <c>$ref</c>s replaced by what they name.</summary>
    private static JsonNode? Resolve(JsonElement element, JsonElement root, int depth, HashSet<string> stack, ref int budget)
    {
        budget--;
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                {
                    if (element.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String)
                    {
                        var text = reference.GetString()!;
                        if (budget > 0 && depth < MaxRefDepth && !stack.Contains(text) && Pointer(root, text) is { } target)
                        {
                            stack.Add(text);
                            var resolved = Resolve(target, root, depth + 1, stack, ref budget);
                            stack.Remove(text);
                            return resolved;
                        }

                        return new JsonObject { ["$ref"] = text };
                    }

                    var obj = new JsonObject();
                    foreach (var property in element.EnumerateObject())
                    {
                        if (budget <= 0)
                        {
                            obj["..."] = "cut";
                            break;
                        }

                        obj[property.Name] = Resolve(property.Value, root, depth, stack, ref budget);
                    }

                    return obj;
                }

            case JsonValueKind.Array:
                {
                    var array = new JsonArray();
                    foreach (var item in element.EnumerateArray())
                    {
                        if (budget <= 0)
                        {
                            array.Add("...");
                            break;
                        }

                        array.Add(Resolve(item, root, depth, stack, ref budget));
                    }

                    return array;
                }

            default:
                return JsonNode.Parse(element.GetRawText());
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static void AddString(JsonObject target, string name, JsonElement source, string property, int max)
    {
        if (Text(source, property) is { } text)
        {
            target[name] = ApiUrls.Shorten(text, max);
        }
    }

    private static string? FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var line = text.Trim().Split('\n')[0].Trim();
        return line.Length == 0 ? null : line;
    }
}
