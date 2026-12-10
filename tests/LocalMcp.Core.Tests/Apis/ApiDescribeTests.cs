using System.Net;
using System.Text.Json.Nodes;
using LocalMcp.Core.Apis;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Tests.Apis;

/// <summary><see cref="IApiClient.DescribeAsync"/>: OpenAPI and introspection summaries, details, shortening and caching.</summary>
public sealed class ApiDescribeTests
{
    private static CancellationToken Ct => ApiKit.Ct;

    private const string OpenApi = """
        {
          "openapi": "3.0.3",
          "info": { "title": "Shop API", "version": "2.1", "description": "Customers and orders.\nMore text." },
          "servers": [ { "url": "https://api.example.com/v1" } ],
          "paths": {
            "/customers": {
              "get": {
                "summary": "List customers",
                "operationId": "listCustomers",
                "parameters": [
                  { "name": "limit", "in": "query", "schema": { "type": "integer", "format": "int32" } },
                  { "$ref": "#/components/parameters/Cursor" }
                ],
                "responses": { "200": { "description": "ok", "content": { "application/json": { "schema": { "type": "array", "items": { "$ref": "#/components/schemas/Customer" } } } } } }
              },
              "post": {
                "description": "Creates a customer.\nSecond line.",
                "requestBody": { "required": true, "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Customer" } } } },
                "responses": { "201": { "description": "created" } }
              }
            },
            "/customers/{id}": {
              "parameters": [ { "name": "id", "in": "path", "required": true, "schema": { "type": "string" } } ],
              "get": { "summary": "One customer", "responses": { "200": { "description": "ok" } } },
              "delete": { "summary": "Remove", "deprecated": true, "responses": { "204": { "description": "gone" } } }
            },
            "/orders": {
              "get": { "summary": "List orders", "responses": { "200": { "description": "ok" } } }
            }
          },
          "components": {
            "parameters": { "Cursor": { "name": "cursor", "in": "query", "schema": { "type": "string" } } },
            "schemas": {
              "Customer": { "type": "object", "properties": { "id": { "type": "string" }, "orders": { "type": "array", "items": { "$ref": "#/components/schemas/Order" } } } },
              "Order": { "type": "object", "properties": { "id": { "type": "string" }, "customer": { "$ref": "#/components/schemas/Customer" } } }
            }
          }
        }
        """;

    private static ApiSource RestWithDocs(string openApiUrl = "/openapi.json") =>
        ApiKit.Rest(configure: s => s with { OpenApiUrl = openApiUrl, AllowedPaths = ["/customers"] });

    private static ApiKit OpenApiKit(string document = OpenApi, string mediaType = "application/json") =>
        new(r => r.Uri.AbsolutePath is "/v1/openapi.json" or "/openapi.json" ? Http.Json(document, HttpStatusCode.OK, mediaType) : Http.Status(HttpStatusCode.NotFound));

    [Fact]
    public async Task The_openapi_summary_lists_paths_methods_parameters_and_bodies()
    {
        using var kit = OpenApiKit();
        var summary = await kit.Client.DescribeAsync(RestWithDocs(), null, ApiKit.Options(), Ct);

        Assert.Equal("Shop API", (string?)summary["title"]);
        Assert.Equal("2.1", (string?)summary["version"]);
        Assert.Equal("3.0.3", (string?)summary["openapi"]);
        Assert.Equal("https://api.example.com/v1", (string?)summary["servers"]![0]);
        Assert.Equal(3, (int)summary["pathCount"]!);
        Assert.Null(summary["note"]);

        var customers = summary["paths"]![0]!;
        Assert.Equal("/customers", (string?)customers["path"]);
        var get = customers["operations"]![0]!;
        Assert.Equal("GET", (string?)get["method"]);
        Assert.Equal("List customers", (string?)get["summary"]);
        Assert.Equal("listCustomers", (string?)get["operationId"]);
        Assert.Equal("""["limit (query, integer (int32))","cursor (query, string)"]""", get["parameters"]!.ToJsonString());
        var post = customers["operations"]![1]!;
        Assert.Equal("Creates a customer.", (string?)post["summary"]);
        Assert.Equal("application/json: Customer (required)", (string?)post["body"]);

        var byId = summary["paths"]![1]!["operations"]!;
        Assert.Equal("""["id (path, string, required)"]""", byId[0]!["parameters"]!.ToJsonString());
        Assert.True((bool)byId[1]!["deprecated"]!);
        Assert.Equal("https://api.example.com/v1/openapi.json", kit.Handler.Seen.Single().Uri.AbsoluteUri);
    }

    [Fact]
    public async Task A_detail_shows_one_prefix_in_full_with_refs_resolved_and_cycles_cut()
    {
        using var kit = OpenApiKit();
        var detail = await kit.Client.DescribeAsync(RestWithDocs(), "customers/{id}", ApiKit.Options(), Ct);
        Assert.Equal(["/customers/{id}"], detail["paths"]!.AsObject().Select(p => p.Key));

        var all = await kit.Client.DescribeAsync(RestWithDocs(), "/customers", ApiKit.Options(maxBytes: 1024 * 1024), Ct);
        var paths = all["paths"]!.AsObject();
        Assert.Equal(["/customers", "/customers/{id}"], paths.Select(p => p.Key));

        var items = paths["/customers"]!["get"]!["responses"]!["200"]!["content"]!["application/json"]!["schema"]!["items"]!;
        Assert.Equal("object", (string?)items["type"]);
        var order = items["properties"]!["orders"]!["items"]!;
        Assert.Equal("object", (string?)order["type"]);
        Assert.Equal("#/components/schemas/Customer", (string?)order["properties"]!["customer"]!["$ref"]);
        Assert.Equal("cursor", (string?)paths["/customers"]!["get"]!["parameters"]![1]!["name"]);
    }

    [Fact]
    public async Task A_detail_matching_nothing_is_a_usage_error()
    {
        using var kit = OpenApiKit();
        var e = await Expect.FailsAsync(() => kit.Client.DescribeAsync(RestWithDocs(), "/invoices", ApiKit.Options(), Ct), ErrorCode.Usage);
        Assert.Contains("'/invoices'", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_detail_too_large_falls_back_to_a_summary_with_a_note()
    {
        using var kit = OpenApiKit();
        var full = await kit.Client.DescribeAsync(RestWithDocs(), "/customers", ApiKit.Options(maxBytes: 1024 * 1024), Ct);
        var cap = OpenApiSummary.Size(full) - 1;

        var detail = await kit.Client.DescribeAsync(RestWithDocs(), "/customers", ApiKit.Options(maxBytes: cap), Ct);

        Assert.Contains("this is a summary", (string?)detail["note"], StringComparison.Ordinal);
        Assert.Equal("/customers", (string?)detail["paths"]![0]!["path"]);
        Assert.True(OpenApiSummary.Size(detail) <= cap);
    }

    [Fact]
    public async Task Summaries_are_shortened_step_by_step_to_fit_the_byte_cap()
    {
        using var kit = OpenApiKit();
        var source = RestWithDocs();
        async Task<JsonNode> Describe(long cap)
        {
            var summary = await kit.Client.DescribeAsync(source, null, ApiKit.Options(maxBytes: cap), Ct);
            Assert.True(OpenApiSummary.Size(summary) <= cap, $"{OpenApiSummary.Size(summary)} > {cap}: {summary.ToJsonString()}");
            return summary;
        }

        var full = await Describe(1024 * 1024);
        Assert.Null(full["note"]);

        var noParameters = await Describe(OpenApiSummary.Size(full) - 1);
        Assert.Contains("parameters and request bodies are left out", (string?)noParameters["note"], StringComparison.Ordinal);
        Assert.Equal("List customers", (string?)noParameters["paths"]![0]!["operations"]![0]!["summary"]);

        var methods = await Describe(OpenApiSummary.Size(noParameters) - 1);
        Assert.Contains("only the methods of each path", (string?)methods["note"], StringComparison.Ordinal);
        Assert.Equal("GET, POST", (string?)methods["paths"]![0]!["methods"]);

        var cut = await Describe(OpenApiSummary.Size(methods) - 1);
        Assert.Contains("only the first paths of 3 are listed", (string?)cut["note"], StringComparison.Ordinal);
        Assert.True((int)cut["pathsShown"]! < 3);
    }

    [Fact]
    public async Task The_document_is_cached_for_a_while()
    {
        using var kit = OpenApiKit();
        var source = RestWithDocs();
        await kit.Client.DescribeAsync(source, null, ApiKit.Options(), Ct);
        await kit.Client.DescribeAsync(source, "/orders", ApiKit.Options(), Ct);
        Assert.Single(kit.Handler.Seen);

        kit.Time.Advance(TimeSpan.FromMinutes(11));
        await kit.Client.DescribeAsync(source, null, ApiKit.Options(), Ct);
        Assert.Equal(2, kit.Handler.Seen.Count);

        await kit.Client.DescribeAsync(source with { OpenApiUrl = "https://api.example.com/openapi.json" }, null, ApiKit.Options(), Ct);
        Assert.Equal(3, kit.Handler.Seen.Count);
        Assert.Equal("https://api.example.com/openapi.json", kit.Handler.Seen[^1].Uri.AbsoluteUri);
    }

    [Fact]
    public async Task Swagger_2_documents_are_read_too()
    {
        const string Swagger = """
            { "swagger": "2.0", "info": { "title": "Old" }, "basePath": "/v1",
              "paths": { "/pets": { "post": { "parameters": [ { "name": "pet", "in": "body", "schema": { "$ref": "#/definitions/Pet" } }, { "name": "dry", "in": "query", "type": "boolean", "required": true } ] } } },
              "definitions": { "Pet": { "type": "object" } } }
            """;
        using var kit = OpenApiKit(Swagger);
        var summary = await kit.Client.DescribeAsync(RestWithDocs(), null, ApiKit.Options(), Ct);
        Assert.Equal("2.0", (string?)summary["swagger"]);
        Assert.Equal("/v1", (string?)summary["basePath"]);
        var op = summary["paths"]![0]!["operations"]![0]!;
        Assert.Equal("body: Pet", (string?)op["body"]);
        Assert.Equal("""["dry (query, boolean, required)"]""", op["parameters"]!.ToJsonString());
    }

    [Fact]
    public async Task Missing_or_unusable_documents_are_api_errors()
    {
        using (var none = new ApiKit())
        {
            var e = await Expect.FailsAsync(() => none.Client.DescribeAsync(ApiKit.Rest(), null, ApiKit.Options(), Ct), ErrorCode.ApiError);
            Assert.Contains("no OpenAPI document", e.Message, StringComparison.Ordinal);
            Assert.Empty(none.Handler.Seen);
        }

        using (var missing = OpenApiKit())
        {
            var e = await Expect.FailsAsync(() => missing.Client.DescribeAsync(RestWithDocs("/docs/missing.json"), null, ApiKit.Options(), Ct), ErrorCode.ApiError);
            Assert.Contains("HTTP 404", e.Message, StringComparison.Ordinal);
        }

        using (var yaml = OpenApiKit("openapi: 3.0.0\npaths: {}\n", "application/yaml"))
        {
            var e = await Expect.FailsAsync(() => yaml.Client.DescribeAsync(RestWithDocs(), null, ApiKit.Options(), Ct), ErrorCode.ApiError);
            Assert.Contains("is YAML; local-mcp reads OpenAPI documents in JSON only", e.Message, StringComparison.Ordinal);
        }

        using (var other = OpenApiKit("{\"hello\":\"world\"}"))
        {
            var e = await Expect.FailsAsync(() => other.Client.DescribeAsync(RestWithDocs(), null, ApiKit.Options(), Ct), ErrorCode.ApiError);
            Assert.Contains("not an OpenAPI or Swagger document", e.Message, StringComparison.Ordinal);
        }

        var huge = "{\"openapi\":\"3.0.0\",\"paths\":{},\"x\":\"" + new string('a', 6 * 1024 * 1024) + "\"}";
        using (var big = OpenApiKit(huge))
        {
            var e = await Expect.FailsAsync(() => big.Client.DescribeAsync(RestWithDocs(), null, ApiKit.Options(), Ct), ErrorCode.ApiError);
            Assert.Contains("larger than 5 MiB", e.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_secret_in_the_document_is_redacted()
    {
        using var kit = OpenApiKit(OpenApi.Replace("Customers and orders.", "Key sk-abcdef123456 here.", StringComparison.Ordinal));
        var source = RestWithDocs() with { Auth = new ApiAuth { Kind = ApiAuthKind.Bearer } };
        await kit.Secrets.SetAsync(source.Id, "sk-abcdef123456", Ct);
        var summary = await kit.Client.DescribeAsync(source, null, ApiKit.Options(), Ct);
        Assert.StartsWith("Key [redacted] here.", (string?)summary["description"], StringComparison.Ordinal);
        Assert.Equal("Bearer sk-abcdef123456", kit.Handler.Seen.Single().Headers["Authorization"]);
    }

    private static JsonObject Named(string kind, string name) => new() { ["kind"] = kind, ["name"] = name, ["ofType"] = null };

    private static JsonObject NonNull(JsonObject inner) => new() { ["kind"] = "NON_NULL", ["name"] = null, ["ofType"] = inner };

    private static JsonObject ListOf(JsonObject inner) => new() { ["kind"] = "LIST", ["name"] = null, ["ofType"] = inner };

    private static JsonObject Field(string name, JsonObject type, params JsonObject[] args) =>
        new() { ["name"] = name, ["description"] = null, ["args"] = new JsonArray([.. args]), ["type"] = type, ["isDeprecated"] = false, ["deprecationReason"] = null };

    private static JsonObject Arg(string name, JsonObject type, string? defaultValue = null) =>
        new() { ["name"] = name, ["description"] = null, ["type"] = type, ["defaultValue"] = defaultValue };

    private static JsonObject Type(string kind, string name, string? description = null, JsonArray? fields = null, JsonArray? inputFields = null, JsonArray? enumValues = null, JsonArray? possibleTypes = null) =>
        new()
        {
            ["kind"] = kind,
            ["name"] = name,
            ["description"] = description,
            ["fields"] = fields,
            ["inputFields"] = inputFields,
            ["interfaces"] = new JsonArray(),
            ["enumValues"] = enumValues,
            ["possibleTypes"] = possibleTypes,
        };

    private static JsonObject Schema() => new()
    {
        ["data"] = new JsonObject
        {
            ["__schema"] = new JsonObject
            {
                ["queryType"] = new JsonObject { ["name"] = "Query" },
                ["mutationType"] = new JsonObject { ["name"] = "Mutation" },
                ["subscriptionType"] = null,
                ["types"] = new JsonArray(
                    Type("OBJECT", "Customer", "A customer.", new JsonArray(
                        Field("id", NonNull(Named("SCALAR", "ID"))),
                        Field("status", Named("ENUM", "Status")),
                        Field("orders", ListOf(Named("OBJECT", "Order")), Arg("first", Named("SCALAR", "Int"), "10")))),
                    Type("OBJECT", "Query", null, new JsonArray(
                        Field("customers", NonNull(ListOf(NonNull(Named("OBJECT", "Customer")))), Arg("first", Named("SCALAR", "Int"), "10")),
                        Field("customer", Named("OBJECT", "Customer"), Arg("id", NonNull(Named("SCALAR", "ID")))))),
                    Type("OBJECT", "Mutation", null, new JsonArray(
                        Field("addCustomer", Named("OBJECT", "Customer"), Arg("input", NonNull(Named("INPUT_OBJECT", "CustomerInput")))))),
                    Type("OBJECT", "Order", null, new JsonArray(Field("id", NonNull(Named("SCALAR", "ID"))))),
                    Type("ENUM", "Status", enumValues: new JsonArray(
                        new JsonObject { ["name"] = "ACTIVE", ["description"] = null, ["isDeprecated"] = false, ["deprecationReason"] = null },
                        new JsonObject { ["name"] = "CLOSED", ["description"] = null, ["isDeprecated"] = true, ["deprecationReason"] = "Use ACTIVE" })),
                    Type("INPUT_OBJECT", "CustomerInput", inputFields: new JsonArray(Arg("name", NonNull(Named("SCALAR", "String"))))),
                    Type("UNION", "SearchResult", possibleTypes: new JsonArray(Named("OBJECT", "Customer"), Named("OBJECT", "Order"))),
                    Type("SCALAR", "DateTime"),
                    Type("SCALAR", "String"),
                    Type("SCALAR", "ID"),
                    Type("SCALAR", "Int"),
                    Type("OBJECT", "__Schema", null, new JsonArray())),
            },
        },
    };

    [Fact]
    public async Task The_graphql_summary_lists_types_and_fields_from_introspection()
    {
        using var kit = new ApiKit(_ => Http.Json(Schema()));
        var summary = await kit.Client.DescribeAsync(ApiKit.GraphQl(), null, ApiKit.Options(maxBytes: 100_000), Ct);

        Assert.Equal("Query", (string?)summary["queryType"]);
        Assert.Equal("Mutation", (string?)summary["mutationType"]);
        var types = summary["types"]!.AsArray();
        Assert.Equal(["Query", "Mutation", "Customer", "CustomerInput", "DateTime", "Order", "SearchResult", "Status"], types.Select(t => (string?)t!["name"]));
        Assert.Equal("""["customers(first: Int): [Customer!]!","customer(id: ID!): Customer"]""", types[0]!["fields"]!.ToJsonString());
        Assert.Equal("A customer.", (string?)types[2]!["description"]);
        Assert.Equal("""["name: String!"]""", types[3]!["inputFields"]!.ToJsonString());
        Assert.Equal("""["Customer","Order"]""", types[6]!["possibleTypes"]!.ToJsonString());
        Assert.Equal("""["ACTIVE","CLOSED"]""", types[7]!["values"]!.ToJsonString());

        var seen = kit.Handler.Seen.Single();
        Assert.Equal("POST", seen.Method);
        Assert.Contains("__schema", seen.Body!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_graphql_detail_shows_one_type_in_full()
    {
        using var kit = new ApiKit(_ => Http.Json(Schema()));
        var source = ApiKit.GraphQl();
        var customer = await kit.Client.DescribeAsync(source, "customer", ApiKit.Options(), Ct);
        Assert.Equal("Customer", (string?)customer["name"]);
        Assert.Equal("A customer.", (string?)customer["description"]);
        var orders = customer["fields"]![2]!;
        Assert.Equal("[Order]", (string?)orders["type"]);
        Assert.Equal("10", (string?)orders["args"]![0]!["defaultValue"]);

        var status = await kit.Client.DescribeAsync(source, "Status", ApiKit.Options(), Ct);
        Assert.Equal("Use ACTIVE", (string?)status["enumValues"]![1]!["deprecated"]);
        Assert.Single(kit.Handler.Seen);

        await Expect.FailsAsync(() => kit.Client.DescribeAsync(source, "Nope", ApiKit.Options(), Ct), ErrorCode.Usage);
    }

    [Fact]
    public async Task A_graphql_summary_is_shortened_to_fit()
    {
        using var kit = new ApiKit(_ => Http.Json(Schema()));
        var small = await kit.Client.DescribeAsync(ApiKit.GraphQl(), null, ApiKit.Options(maxBytes: 300), Ct);
        Assert.Contains("Shortened to fit the byte limit", (string?)small["note"], StringComparison.Ordinal);
        Assert.True(OpenApiSummary.Size(small) <= 300, small.ToJsonString());
    }

    [Fact]
    public async Task Introspection_turned_off_is_an_api_error()
    {
        using var kit = new ApiKit(_ => Http.Json("{\"errors\":[{\"message\":\"GraphQL introspection is not allowed\"}]}"));
        var e = await Expect.FailsAsync(() => kit.Client.DescribeAsync(ApiKit.GraphQl(), null, ApiKit.Options(), Ct), ErrorCode.ApiError);
        Assert.Contains("introspection turned off", e.Message, StringComparison.Ordinal);
        Assert.Contains("GraphQL introspection is not allowed", e.Message, StringComparison.Ordinal);
    }
}
