using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LocalMcp.Core.Apis;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Tests.Apis;

/// <summary>
/// OpenAPI documents in YAML (PLAN 7i): found by content type, extension or sniffing, read into
/// the same model as JSON, under every cap, with YAML 1.2 core schema scalars.
/// </summary>
public sealed class YamlOpenApiTests
{
    private static CancellationToken Ct => ApiKit.Ct;

    private const string Yaml = """
        openapi: 3.0.3
        info:
          title: Shop API
          version: "2.1"
          description: |
            Customers and orders.
            More text.
        servers:
          - url: https://api.example.com/v1
        paths:
          /customers:
            get:
              summary: List customers
              operationId: listCustomers
              tags: [customers]
              parameters:
                - name: limit
                  in: query
                  schema: { type: integer, format: int32, minimum: 1, maximum: 100, default: 20 }
                - $ref: '#/components/parameters/Cursor'
              responses:
                '200':
                  description: ok
                  content:
                    application/json:
                      schema:
                        type: array
                        items:
                          $ref: '#/components/schemas/Customer'
                default: &error
                  description: An error.
                  content:
                    application/json:
                      schema:
                        $ref: "#/components/schemas/Error"
            post:
              description: >-
                Creates a customer.
                Second sentence.
              requestBody:
                required: true
                content:
                  application/json:
                    schema: { $ref: '#/components/schemas/Customer' }
              responses:
                201: { description: created }
                default: *error
          /customers/{id}:
            parameters:
              - name: id
                in: path
                required: true
                schema:
                  type: string
            get:
              summary: One customer
              responses:
                "200": {description: ok}
                default: *error
            delete:
              summary: Remove
              deprecated: true
              responses:
                "204":
                  description: gone
          /orders:
            get:
              summary: List orders
              parameters:
                - name: status
                  in: query
                  schema:
                    type: string
                    enum: [open, closed, on, off, yes, no]
                - name: since
                  in: query
                  schema: {type: string, format: date, example: 2026-12-14}
              responses:
                '200':
                  description: ok
        components:
          parameters:
            Cursor:
              name: cursor
              in: query
              schema:
                type: string
                nullable: true
                maxLength: 0x40
          schemas:
            Customer:
              type: object
              required: [id]
              properties:
                id: {type: string}
                score: {type: number, minimum: -1.5e2, maximum: .5}
                active: {type: boolean, default: True}
                note: {type: string, default: ~}
                orders:
                  type: array
                  items:
                    $ref: '#/components/schemas/Order'
            Order:
              type: object
              properties:
                id: { type: string }
                customer: { $ref: '#/components/schemas/Customer' }
            Error:
              type: object
              properties:
                message: {type: string}
        """;

    private const string Error = """{ "description": "An error.", "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Error" } } } }""";

    private static readonly string Json = """
        {
          "openapi": "3.0.3",
          "info": { "title": "Shop API", "version": "2.1", "description": "Customers and orders.\nMore text.\n" },
          "servers": [ { "url": "https://api.example.com/v1" } ],
          "paths": {
            "/customers": {
              "get": {
                "summary": "List customers",
                "operationId": "listCustomers",
                "tags": [ "customers" ],
                "parameters": [
                  { "name": "limit", "in": "query", "schema": { "type": "integer", "format": "int32", "minimum": 1, "maximum": 100, "default": 20 } },
                  { "$ref": "#/components/parameters/Cursor" }
                ],
                "responses": {
                  "200": { "description": "ok", "content": { "application/json": { "schema": { "type": "array", "items": { "$ref": "#/components/schemas/Customer" } } } } },
                  "default": ERROR
                }
              },
              "post": {
                "description": "Creates a customer. Second sentence.",
                "requestBody": { "required": true, "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Customer" } } } },
                "responses": { "201": { "description": "created" }, "default": ERROR }
              }
            },
            "/customers/{id}": {
              "parameters": [ { "name": "id", "in": "path", "required": true, "schema": { "type": "string" } } ],
              "get": { "summary": "One customer", "responses": { "200": { "description": "ok" }, "default": ERROR } },
              "delete": { "summary": "Remove", "deprecated": true, "responses": { "204": { "description": "gone" } } }
            },
            "/orders": {
              "get": {
                "summary": "List orders",
                "parameters": [
                  { "name": "status", "in": "query", "schema": { "type": "string", "enum": [ "open", "closed", "on", "off", "yes", "no" ] } },
                  { "name": "since", "in": "query", "schema": { "type": "string", "format": "date", "example": "2026-12-14" } }
                ],
                "responses": { "200": { "description": "ok" } }
              }
            }
          },
          "components": {
            "parameters": { "Cursor": { "name": "cursor", "in": "query", "schema": { "type": "string", "nullable": true, "maxLength": 64 } } },
            "schemas": {
              "Customer": {
                "type": "object",
                "required": [ "id" ],
                "properties": {
                  "id": { "type": "string" },
                  "score": { "type": "number", "minimum": -1.5e2, "maximum": 0.5 },
                  "active": { "type": "boolean", "default": true },
                  "note": { "type": "string", "default": null },
                  "orders": { "type": "array", "items": { "$ref": "#/components/schemas/Order" } }
                }
              },
              "Order": { "type": "object", "properties": { "id": { "type": "string" }, "customer": { "$ref": "#/components/schemas/Customer" } } },
              "Error": { "type": "object", "properties": { "message": { "type": "string" } } }
            }
          }
        }
        """.Replace("ERROR", Error, StringComparison.Ordinal);

    private static ApiSource Source(string path) => ApiKit.Rest(configure: s => s with { OpenApiUrl = path });

    /// <summary>A kit that serves <paramref name="body"/> at every path, with <paramref name="mediaType"/> (none when null).</summary>
    private static ApiKit Serve(string body, string? mediaType) =>
        new(_ => Http.Bytes(Encoding.UTF8.GetBytes(body), mediaType));

    private static async Task<JsonNode> DescribeAsync(string body, string? mediaType = "application/yaml", string path = "/openapi.yaml", string? detail = null)
    {
        using var kit = Serve(body, mediaType);
        return await kit.Client.DescribeAsync(Source(path), detail, ApiKit.Options(maxBytes: 1024 * 1024), Ct);
    }

    private static async Task<LocalMcpException> RefusedAsync(string body, string? mediaType = "application/yaml")
    {
        using var kit = Serve(body, mediaType);
        return await Expect.FailsAsync(() => kit.Client.DescribeAsync(Source("/openapi.yaml"), null, ApiKit.Options(), Ct), ErrorCode.ApiError);
    }

    [Fact]
    public void The_yaml_document_reads_into_the_same_model_as_its_json_form()
    {
        var fromYaml = YamlJson.Parse(Yaml);
        var fromJson = JsonNode.Parse(Json);
        Assert.True(JsonNode.DeepEquals(fromJson, fromYaml), fromYaml!.ToJsonString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/customers")]
    [InlineData("/orders")]
    public async Task Yaml_and_json_give_the_same_description(string? detail)
    {
        var json = await DescribeAsync(Json, "application/json", "/openapi.json", detail);
        var yaml = await DescribeAsync(Yaml, "application/yaml", "/openapi.yaml", detail);

        Assert.Equal(json.ToJsonString(), yaml.ToJsonString());
        Assert.Equal("Shop API", (string?)yaml["title"]);
    }

    [Fact]
    public async Task Refs_and_anchors_resolve_in_a_yaml_detail()
    {
        var detail = await DescribeAsync(Yaml, detail: "/customers");
        var get = detail["paths"]!["/customers"]!["get"]!;
        Assert.Equal("object", (string?)get["responses"]!["200"]!["content"]!["application/json"]!["schema"]!["items"]!["type"]);
        Assert.Equal("An error.", (string?)detail["paths"]!["/customers/{id}"]!["get"]!["responses"]!["default"]!["description"]);
        Assert.Equal("cursor", (string?)get["parameters"]![1]!["name"]);
    }

    [Theory]
    [InlineData("application/yaml", "/openapi")]
    [InlineData("application/x-yaml", "/openapi")]
    [InlineData("text/yaml", "/openapi")]
    [InlineData("text/x-yaml", "/openapi")]
    [InlineData("application/vnd.oai.openapi", "/openapi")]
    [InlineData("text/plain", "/openapi.yaml")]
    [InlineData("application/octet-stream", "/docs/openapi.YML")]
    [InlineData("text/plain", "/openapi")]
    [InlineData(null, "/openapi")]
    [InlineData("text/html", "/openapi.yaml")]
    public async Task Yaml_is_found_by_content_type_extension_or_sniffing(string? mediaType, string path)
    {
        var summary = await DescribeAsync(Yaml, mediaType, path);
        Assert.Equal("Shop API", (string?)summary["title"]);
        Assert.Equal(3, (int)summary["pathCount"]!);
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("application/vnd.oai.openapi+json")]
    [InlineData("application/yaml")]
    [InlineData("text/plain")]
    [InlineData("application/octet-stream")]
    [InlineData(null)]
    public async Task Json_is_read_as_json_whatever_the_type_says(string? mediaType)
    {
        var summary = await DescribeAsync(Json, mediaType, "/openapi.yaml");
        Assert.Equal("Shop API", (string?)summary["title"]);
    }

    [Fact]
    public async Task Yaml_served_as_json_is_not_valid_json()
    {
        var e = await RefusedAsync(Yaml, "application/json");
        Assert.Contains("is not valid JSON", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Other_types_are_neither_json_nor_yaml()
    {
        using var kit = Serve(Yaml, "text/html");
        var e = await Expect.FailsAsync(() => kit.Client.DescribeAsync(Source("/openapi"), null, ApiKit.Options(), Ct), ErrorCode.ApiError);
        Assert.Equal("The OpenAPI document of the API 'shop' is not JSON or YAML (text/html).", e.Message);
    }

    [Fact]
    public async Task The_request_asks_for_json_first_and_yaml_too()
    {
        using var kit = Serve(Yaml, "application/yaml");
        await kit.Client.DescribeAsync(Source("/openapi.yaml"), null, ApiKit.Options(), Ct);
        var accept = kit.Handler.Seen.Single().Headers["Accept"];
        Assert.StartsWith("application/json", accept, StringComparison.Ordinal);
        Assert.Contains("application/yaml", accept, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_secret_in_a_yaml_document_is_redacted_after_parsing()
    {
        var document = "openapi: 3.0.0\ninfo:\n  title: sk-abcdef123456\n  description: Key sk-abcdef123456 here.\npaths: {}\n";
        using var kit = Serve(document, "application/yaml");
        var source = Source("/openapi.yaml") with { Auth = new ApiAuth { Kind = ApiAuthKind.Bearer } };
        await kit.Secrets.SetAsync(source.Id, "sk-abcdef123456", Ct);

        var summary = await kit.Client.DescribeAsync(source, null, ApiKit.Options(), Ct);

        // Redacting the text first would have made the title a YAML sequence: [redacted].
        Assert.Equal("[redacted]", (string?)summary["title"]);
        Assert.StartsWith("Key [redacted] here.", (string?)summary["description"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_yaml_document_over_5_mib_is_refused()
    {
        var huge = "openapi: 3.0.0\npaths: {}\nx: " + new string('a', 5 * 1024 * 1024) + "\n";
        var e = await RefusedAsync(huge);
        Assert.Contains("larger than 5 MiB", e.Message, StringComparison.Ordinal);
    }

    private static string Nested(int depth) => new string('[', depth) + new string(']', depth);

    /// <summary>Block mappings <paramref name="depth"/> levels deep; the deepest starts on line <paramref name="depth"/>.</summary>
    private static string Block(int depth) =>
        string.Concat(Enumerable.Range(0, depth - 1).Select(i => new string(' ', i * 2) + "a:\n")) + new string(' ', (depth - 1) * 2) + "b: 1\n";

    [Fact]
    public async Task Nesting_deeper_than_64_levels_is_refused()
    {
        Assert.NotNull(YamlJson.Parse(Nested(YamlJson.MaxDepth)));
        Assert.NotNull(YamlJson.Parse(Block(YamlJson.MaxDepth)));

        var e = await RefusedAsync(Nested(YamlJson.MaxDepth + 1));
        Assert.Equal("The OpenAPI document of the API 'shop' is nested more than 64 levels deep (line 1), which is local-mcp's limit for YAML.", e.Message);

        var block = await RefusedAsync(Block(YamlJson.MaxDepth + 1));
        Assert.Contains("nested more than 64 levels deep (line 65)", block.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_alias_that_would_nest_too_deep_is_refused()
    {
        var anchored = "a: &deep " + Nested(60) + "\nb: " + new string('[', 4) + "*deep" + new string(']', 4) + "\n";
        var e = await RefusedAsync(anchored);
        Assert.Contains("nested more than 64 levels deep (line 2)", e.Message, StringComparison.Ordinal);
    }

    private static string Aliases(int count) => "a: &x 1\nb: [" + string.Join(", ", Enumerable.Repeat("*x", count)) + "]\n";

    [Fact]
    public async Task More_than_100_aliases_are_refused()
    {
        Assert.Equal(YamlJson.MaxAliases, YamlJson.Parse(Aliases(YamlJson.MaxAliases))!["b"]!.AsArray().Count);

        var e = await RefusedAsync(Aliases(YamlJson.MaxAliases + 1));
        Assert.Equal("The OpenAPI document of the API 'shop' uses more than 100 YAML aliases, which is local-mcp's limit.", e.Message);
    }

    [Fact]
    public async Task A_billion_laughs_is_refused_before_it_is_expanded()
    {
        var lines = new StringBuilder("a: &a [" + string.Join(", ", Enumerable.Repeat("\"lol\"", 10)) + "]\n");
        for (var level = 'b'; level <= 'i'; level++)
        {
            var previous = (char)(level - 1);
            lines.Append(level).Append(": &").Append(level).Append(" [").AppendJoin(", ", Enumerable.Repeat("*" + previous, 10)).Append("]\n");
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var e = await RefusedAsync(lines.ToString());
        Assert.Equal("The OpenAPI document of the API 'shop' would grow by more than 100,000 nodes once its YAML aliases are expanded, which is local-mcp's limit.", e.Message);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), watch.Elapsed.ToString());
    }

    [Fact]
    public async Task Aliases_that_would_add_more_than_5_mib_of_text_are_refused()
    {
        var big = "a: &s " + new string('x', 1024 * 1024) + "\nb: [*s, *s, *s, *s, *s]\n";
        Assert.Equal(5, YamlJson.Parse(big)!["b"]!.AsArray().Count);

        var e = await RefusedAsync("a: &s " + new string('x', 1024 * 1024) + "\nb: [*s, *s, *s, *s, *s, *s]\n");
        Assert.Contains("would grow by more than 5 MiB of text once its YAML aliases are expanded", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a: !foo bar\n", "!foo")]
    [InlineData("a: !!python/object:os.system x\n", "tag:yaml.org,2002:python/object:os.system")]
    [InlineData("a: !<tag:example.com,2026:x> 1\n", "tag:example.com,2026:x")]
    [InlineData("a: !set {x: 1}\n", "!set")]
    [InlineData("--- !shape\n- 1\n", "!shape")]
    [InlineData("!key a: 1\n", "!key")]
    [InlineData("a: !!str {x: 1}\n", "tag:yaml.org,2002:str")]
    [InlineData("a: !!binary aGk=\n", "tag:yaml.org,2002:binary")]
    [InlineData("a: !!timestamp 2026-12-14\n", "tag:yaml.org,2002:timestamp")]
    public async Task Custom_tags_are_refused(string document, string tag)
    {
        var e = await RefusedAsync(document);
        Assert.Contains($"uses the YAML tag '{tag}' (line ", e.Message, StringComparison.Ordinal);
        Assert.EndsWith("local-mcp reads YAML without custom tags.", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Core_schema_tags_are_read()
    {
        var node = YamlJson.Parse("a: !!str 12\nb: !!int \"12\"\nc: ! 12\nd: !!map {x: !!null ~}\ne: !!seq [!!bool true]\nf: !!float 1\ng: !!float '2.5'\n");
        Assert.Equal("""{"a":"12","b":12,"c":"12","d":{"x":null},"e":[true],"f":1,"g":2.5}""", node!.ToJsonString());
    }

    [Theory]
    [InlineData("a: !!int abc\n")]
    [InlineData("a: !!bool yes\n")]
    [InlineData("a: !!null 0\n")]
    public async Task A_core_tag_on_a_value_that_is_not_of_its_type_is_refused(string document)
    {
        var e = await RefusedAsync(document);
        Assert.Contains("tagged 'tag:yaml.org,2002:", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a: 1\n---\nb: 2\n")]
    [InlineData("---\na: 1\n...\n---\nb: 2\n")]
    [InlineData("a: 1\n--- \n")]
    public async Task More_than_one_document_is_refused(string document)
    {
        var e = await RefusedAsync(document);
        Assert.Equal("The OpenAPI document of the API 'shop' has more than one YAML document; local-mcp reads a single document.", e.Message);
    }

    [Fact]
    public void One_document_with_markers_is_read()
    {
        Assert.Equal("""{"a":1}""", YamlJson.Parse("%YAML 1.2\n---\na: 1\n...\n")!.ToJsonString());
    }

    [Theory]
    [InlineData("a: 1\nb: 2\na: 3\n", "a", 3)]
    [InlineData("x: {k: 1, k: 2}\n", "k", 1)]
    [InlineData("200: ok\n'200': again\n", "200", 2)]
    public async Task Duplicate_keys_are_refused(string document, string key, int line)
    {
        var e = await RefusedAsync(document);
        Assert.Equal($"The OpenAPI document of the API 'shop' has the key '{key}' twice in one mapping (line {line}).", e.Message);
    }

    [Theory]
    [InlineData("? [a, b]\n: c\n")]
    [InlineData("? {a: 1}\n: c\n")]
    [InlineData("{[a]: 1}\n")]
    [InlineData("a: &k key\n*k : v\n")]
    public async Task Keys_that_are_not_scalars_are_refused(string document)
    {
        var e = await RefusedAsync(document);
        Assert.Contains("has a mapping key that is not a plain or quoted scalar", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a: *nope\n", "*nope")]
    [InlineData("a: &x [1, *x]\n", "*x")]
    public async Task Aliases_without_an_anchor_before_them_are_refused(string document, string alias)
    {
        var e = await RefusedAsync(document);
        Assert.Contains($"uses the alias '{alias}' (line 1) without an anchor before it", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a: [1, 2\n")]
    [InlineData("a: 'unterminated\n")]
    [InlineData("a:\n  - 1\n b: 2\n")]
    [InlineData("a: b: c\n")]
    [InlineData("a: \"\\q\"\n")]
    [InlineData("a: 1\n- 2\n")]
    public async Task Invalid_yaml_is_refused_with_its_position(string document)
    {
        var e = await RefusedAsync(document);
        Assert.Contains("is not valid YAML (line ", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("# only a comment\n")]
    public async Task An_empty_yaml_document_is_refused(string document)
    {
        var e = await RefusedAsync(document, "application/yaml");
        Assert.Contains("is empty", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Scalars_follow_the_yaml_1_2_core_schema()
    {
        const string Document = """
            yes: yes
            no: no
            on: on
            off: off
            y: Y
            t1: true
            t2: True
            t3: TRUE
            b1: false
            b2: FALSE
            b3: tRUE
            n1: null
            n2: Null
            n3: ~
            n4:
            i1: 42
            i2: -17
            i3: +12
            i4: 0o17
            i5: 0x1F
            i6: 017
            i7: 123456789012345678901234567890
            i8: 0x1FFFFFFFFFFFFFFFFF
            i9: 0o
            r1: 1.5
            r2: -1.5e3
            r3: .5
            r4: 1.
            r5: 6.02E+23
            r6: -00.25
            inf: .inf
            ninf: -.Inf
            nan: .NaN
            s1: "true"
            s2: '123'
            s3: 1_000
            s4: 2026-12-14
            s5: 0b101
            s6: |
              block 1
            s7: >
              folded
              text
            s8: 12:30
            s9: 1e5x
            s10: "null"
            s11: ''
            s12: +.5e-3
            """;

        var node = YamlJson.Parse(Document);

        Assert.Equal(
            """{"yes":"yes","no":"no","on":"on","off":"off","y":"Y","t1":true,"t2":true,"t3":true,"b1":false,"b2":false,"b3":"tRUE","n1":null,"n2":null,"n3":null,"n4":null,"i1":42,"i2":-17,"i3":12,"i4":15,"i5":31,"i6":17,"i7":123456789012345678901234567890,"i8":"0x1FFFFFFFFFFFFFFFFF","i9":"0o","r1":1.5,"r2":-1.5e3,"r3":0.5,"r4":1,"r5":6.02e+23,"r6":-0.25,"inf":".inf","ninf":"-.Inf","nan":".NaN","s1":"true","s2":"123","s3":"1_000","s4":"2026-12-14","s5":"0b101","s6":"block 1\n","s7":"folded text\n","s8":"12:30","s9":"1e5x","s10":"null","s11":"","s12":0.5e-3}""",
            node!.ToJsonString());
    }

    [Fact]
    public void Mangled_documents_fail_only_as_refusals()
    {
        var random = new Random(20261214);
        var alphabet = "[]{}:,-?&*!|>'\"#%@` \t\n.0123456789abcxyz~\\<>";
        for (var i = 0; i < 3000; i++)
        {
            var text = new StringBuilder(Yaml);
            for (var edits = random.Next(1, 6); edits > 0; edits--)
            {
                var at = random.Next(text.Length);
                switch (random.Next(3))
                {
                    case 0:
                        text.Insert(at, alphabet[random.Next(alphabet.Length)]);
                        break;
                    case 1:
                        text.Remove(at, Math.Min(random.Next(1, 20), text.Length - at));
                        break;
                    default:
                        text[at] = alphabet[random.Next(alphabet.Length)];
                        break;
                }
            }

            try
            {
                _ = YamlJson.ToUtf8(YamlJson.Parse(text.ToString()));
            }
            catch (InvalidDataException)
            {
                // A refusal, as expected for many of them.
            }
        }
    }

    [Fact]
    public void Merge_keys_are_ordinary_keys_in_yaml_1_2()
    {
        var node = YamlJson.Parse("base: &b {x: 1}\nmore:\n  <<: *b\n  y: 2\n");
        Assert.Equal(["<<", "y"], node!["more"]!.AsObject().Select(p => p.Key));
        Assert.Equal("""{"x":1}""", node["more"]!["<<"]!.ToJsonString());
    }

    [Fact]
    public async Task A_yaml_document_is_cached_as_json()
    {
        using var kit = Serve(Yaml, "application/yaml");
        var source = Source("/openapi.yaml");
        var first = await kit.Client.DescribeAsync(source, null, ApiKit.Options(), Ct);
        var second = await kit.Client.DescribeAsync(source, "/orders", ApiKit.Options(maxBytes: 1024 * 1024), Ct);
        Assert.Single(kit.Handler.Seen);
        Assert.Equal("Shop API", (string?)first["title"]);
        Assert.Equal("2026-12-14", (string?)second["paths"]!["/orders"]!["get"]!["parameters"]![1]!["schema"]!["example"]);
    }

    [Fact]
    public async Task A_not_found_yaml_document_is_still_an_http_error()
    {
        using var kit = new ApiKit(_ => Http.Status(HttpStatusCode.NotFound));
        var e = await Expect.FailsAsync(() => kit.Client.DescribeAsync(Source("/openapi.yaml"), null, ApiKit.Options(), Ct), ErrorCode.ApiError);
        Assert.Contains("HTTP 404", e.Message, StringComparison.Ordinal);
    }
}
