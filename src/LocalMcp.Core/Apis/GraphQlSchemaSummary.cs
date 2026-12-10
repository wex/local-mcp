using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Apis;

/// <summary>
/// What <c>api_describe</c> shows for a GraphQL API, from the introspected <c>__schema</c>: the
/// root types and every type with its fields (<c>name(args): Type</c>), or one type in full.
/// Introspection types (<c>__*</c>) and the built-in scalars are left out. Output that would
/// exceed the byte cap is shortened step by step, and says so.
/// </summary>
internal static class GraphQlSchemaSummary
{
    private static readonly HashSet<string> BuiltInScalars = new(StringComparer.Ordinal) { "String", "Int", "Float", "Boolean", "ID" };

    public static JsonNode Build(ApiSource source, JsonElement schema, string? detail, long maxBytes)
    {
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("types", out var typesElement) || typesElement.ValueKind != JsonValueKind.Array)
        {
            throw new LocalMcpException(ErrorCode.ApiError, $"The GraphQL API '{source.Name}' returned a schema without types.");
        }

        var types = typesElement.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.Object && Text(t, "name") is { } n && !n.StartsWith("__", StringComparison.Ordinal)).ToList();
        var query = RootName(schema, "queryType");
        var mutation = RootName(schema, "mutationType");
        var subscription = RootName(schema, "subscriptionType");

        if (!string.IsNullOrWhiteSpace(detail))
        {
            var name = detail.Trim();
            var type = types.FirstOrDefault(t => string.Equals(Text(t, "name"), name, StringComparison.Ordinal));
            if (type.ValueKind == JsonValueKind.Undefined)
            {
                type = types.FirstOrDefault(t => string.Equals(Text(t, "name"), name, StringComparison.OrdinalIgnoreCase));
            }

            if (type.ValueKind == JsonValueKind.Undefined)
            {
                throw new LocalMcpException(ErrorCode.Usage, $"The GraphQL API '{source.Name}' has no type named '{ApiUrls.Shorten(name, 100)}'. Describe the API without a detail to see its types.");
            }

            return Detail(type, maxBytes);
        }

        var listed = types
            .Where(t => !(Text(t, "kind") == "SCALAR" && BuiltInScalars.Contains(Text(t, "name")!)))
            .OrderBy(t => Text(t, "name") == query ? 0 : Text(t, "name") == mutation ? 1 : 2)
            .ThenBy(t => Text(t, "name"), StringComparer.Ordinal)
            .ToList();

        for (var level = 1; level <= 3; level++)
        {
            var summary = Header(query, mutation, subscription, listed.Count);
            var list = new JsonArray();
            foreach (var type in listed)
            {
                list.Add(TypeEntry(type, level));
            }

            summary["types"] = list;
            var note = level switch
            {
                1 => null,
                2 => "Shortened to fit the byte limit: descriptions and field arguments are left out. Ask for one type as the detail to see it in full.",
                _ => "Shortened to fit the byte limit: only type names and kinds. Ask for one type as the detail to see it in full.",
            };
            if (note is not null)
            {
                summary["note"] = note;
            }

            if (OpenApiSummary.Size(summary) <= maxBytes)
            {
                return summary;
            }
        }

        var cut = Header(query, mutation, subscription, listed.Count);
        var shown = new JsonArray();
        cut["types"] = shown;
        cut["note"] = string.Create(CultureInfo.InvariantCulture, $"Shortened to fit the byte limit: only the first types of {listed.Count} are listed. Ask for one type as the detail to see it in full.");
        var used = OpenApiSummary.Size(cut) + 64;
        foreach (var type in listed)
        {
            var entry = TypeEntry(type, 3);
            var size = OpenApiSummary.Size(entry) + 1;
            if (used + size > maxBytes)
            {
                break;
            }

            shown.Add(entry);
            used += size;
        }

        cut["typesShown"] = shown.Count;
        return cut;
    }

    private static JsonObject Header(string? query, string? mutation, string? subscription, int count)
    {
        var header = new JsonObject { ["queryType"] = query, ["mutationType"] = mutation };
        if (subscription is not null)
        {
            header["subscriptionType"] = subscription;
            header["subscriptionsNote"] = "Subscriptions are not supported by local-mcp.";
        }

        header["typeCount"] = count;
        return header;
    }

    private static JsonObject TypeEntry(JsonElement type, int level)
    {
        var kind = Text(type, "kind");
        var entry = new JsonObject { ["name"] = Text(type, "name"), ["kind"] = kind };
        if (level == 1 && Text(type, "description") is { } description)
        {
            entry["description"] = ApiUrls.Shorten(description, 120);
        }

        var fields = Array(type, "fields");
        var inputs = Array(type, "inputFields");
        var values = Array(type, "enumValues");
        var possible = Array(type, "possibleTypes");
        if (level >= 3)
        {
            var count = fields.Count + inputs.Count + values.Count + possible.Count;
            if (count > 0)
            {
                entry[kind == "ENUM" ? "valueCount" : kind == "UNION" ? "memberCount" : "fieldCount"] = count;
            }

            return entry;
        }

        if (fields.Count > 0)
        {
            entry["fields"] = Strings(fields.Select(f => FieldText(f, withArgs: level == 1)));
        }

        if (inputs.Count > 0)
        {
            entry["inputFields"] = Strings(inputs.Select(f => $"{Text(f, "name")}: {TypeRef(f)}"));
        }

        if (values.Count > 0)
        {
            entry["values"] = Strings(values.Select(v => Text(v, "name") ?? "?"));
        }

        if (possible.Count > 0)
        {
            entry["possibleTypes"] = Strings(possible.Select(p => Text(p, "name") ?? "?"));
        }

        return entry;
    }

    private static JsonObject Detail(JsonElement type, long maxBytes)
    {
        foreach (var withDescriptions in new[] { true, false })
        {
            var full = new JsonObject { ["name"] = Text(type, "name"), ["kind"] = Text(type, "kind") };
            if (withDescriptions && Text(type, "description") is { } description)
            {
                full["description"] = description;
            }

            var fields = Array(type, "fields");
            if (fields.Count > 0)
            {
                var list = new JsonArray();
                foreach (var field in fields)
                {
                    var node = new JsonObject { ["name"] = Text(field, "name"), ["type"] = TypeRef(field) };
                    var args = Array(field, "args");
                    if (args.Count > 0)
                    {
                        node["args"] = new JsonArray([.. args.Select(a => (JsonNode)InputValue(a, withDescriptions))]);
                    }

                    AddDescription(node, field, withDescriptions);
                    AddDeprecation(node, field);
                    list.Add(node);
                }

                full["fields"] = list;
            }

            var inputs = Array(type, "inputFields");
            if (inputs.Count > 0)
            {
                full["inputFields"] = new JsonArray([.. inputs.Select(i => (JsonNode)InputValue(i, withDescriptions))]);
            }

            var values = Array(type, "enumValues");
            if (values.Count > 0)
            {
                var list = new JsonArray();
                foreach (var value in values)
                {
                    var node = new JsonObject { ["name"] = Text(value, "name") };
                    AddDescription(node, value, withDescriptions);
                    AddDeprecation(node, value);
                    list.Add(node);
                }

                full["enumValues"] = list;
            }

            var interfaces = Array(type, "interfaces");
            if (interfaces.Count > 0)
            {
                full["interfaces"] = Strings(interfaces.Select(i => Text(i, "name") ?? "?"));
            }

            var possible = Array(type, "possibleTypes");
            if (possible.Count > 0)
            {
                full["possibleTypes"] = Strings(possible.Select(p => Text(p, "name") ?? "?"));
            }

            if (!withDescriptions)
            {
                full["note"] = "Descriptions are left out to fit the byte limit.";
            }

            if (OpenApiSummary.Size(full) <= maxBytes)
            {
                return full;
            }
        }

        var entry = TypeEntry(type, 2);
        entry["note"] = "The type is too large for the byte limit; its fields are listed without arguments. Ask for a larger max_bytes to see it in full.";
        return entry;
    }

    private static JsonObject InputValue(JsonElement value, bool withDescription)
    {
        var node = new JsonObject { ["name"] = Text(value, "name"), ["type"] = TypeRef(value) };
        if (Text(value, "defaultValue") is { } defaultValue)
        {
            node["defaultValue"] = defaultValue;
        }

        AddDescription(node, value, withDescription);
        return node;
    }

    private static void AddDescription(JsonObject node, JsonElement element, bool withDescription)
    {
        if (withDescription && Text(element, "description") is { } description)
        {
            node["description"] = description;
        }
    }

    private static void AddDeprecation(JsonObject node, JsonElement element)
    {
        if (element.TryGetProperty("isDeprecated", out var deprecated) && deprecated.ValueKind == JsonValueKind.True)
        {
            node["deprecated"] = Text(element, "deprecationReason") ?? "yes";
        }
    }

    private static string FieldText(JsonElement field, bool withArgs)
    {
        var args = withArgs ? Array(field, "args") : [];
        var argText = args.Count > 0 ? "(" + string.Join(", ", args.Select(a => $"{Text(a, "name")}: {TypeRef(a)}")) + ")" : string.Empty;
        return $"{Text(field, "name")}{argText}: {TypeRef(field)}";
    }

    /// <summary><c>[Order!]!</c> from an introspected type reference (the element's <c>type</c>, or the element itself).</summary>
    private static string TypeRef(JsonElement element, int depth = 0)
    {
        var type = element.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.Object ? t : element;
        return Ref(type, depth);

        static string Ref(JsonElement type, int depth)
        {
            if (type.ValueKind != JsonValueKind.Object || depth > 10)
            {
                return "?";
            }

            var inner = type.TryGetProperty("ofType", out var of) && of.ValueKind == JsonValueKind.Object ? of : default;
            return Text(type, "kind") switch
            {
                "NON_NULL" => Ref(inner, depth + 1) + "!",
                "LIST" => "[" + Ref(inner, depth + 1) + "]",
                _ => Text(type, "name") ?? "?",
            };
        }
    }

    private static string? RootName(JsonElement schema, string property) =>
        schema.TryGetProperty(property, out var root) && root.ValueKind == JsonValueKind.Object ? Text(root, "name") : null;

    private static List<JsonElement> Array(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToList() : [];

    private static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode)JsonValue.Create(v))]);

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
