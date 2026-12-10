using System.Text.Json.Nodes;
using LocalMcp.Core.Apis;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Tests.Apis;

/// <summary>The GraphQL operation parser: which operation runs and whether it reads or writes.</summary>
public sealed class GraphQlDocumentTests
{
    private static CancellationToken Ct => ApiKit.Ct;

    private static GraphQlOperationType TypeOf(string document, string? operationName = null)
    {
        using var kit = new ApiKit();
        return kit.Client.ParseOperation(new GraphQlRequest(document) { OperationName = operationName });
    }

    [Theory]
    [InlineData("{ customers { id } }", GraphQlOperationType.Query)]
    [InlineData("query { customers { id } }", GraphQlOperationType.Query)]
    [InlineData("query Q { a }", GraphQlOperationType.Query)]
    [InlineData("mutation { addCustomer(name: \"x\") { id } }", GraphQlOperationType.Mutation)]
    [InlineData("mutation M($n: String!) { add(name: $n) { id } }", GraphQlOperationType.Mutation)]
    [InlineData("subscription { onOrder { id } }", GraphQlOperationType.Subscription)]
    [InlineData("\uFEFF  ,, \r\n query { a }", GraphQlOperationType.Query)]
    public void Operation_types(string document, GraphQlOperationType expected)
    {
        Assert.Equal(expected, TypeOf(document));
    }

    [Theory]
    // "mutation" in comments, strings, block strings, aliases, field names and arguments does not make a mutation.
    [InlineData("# mutation { delete }\n{ a }")]
    [InlineData("{ a(note: \"mutation { deleteAll }\") }")]
    [InlineData("{ a(note: \"\"\"\nmutation {\n  deleteAll\n}\n\"\"\") }")]
    [InlineData("{ a(note: \"\"\"escaped \\\"\"\" mutation { x }\"\"\") }")]
    [InlineData("{ mutation: deleteAll }")]
    [InlineData("{ mutation { id } }")]
    [InlineData("query mutation { a }")]
    [InlineData("query { a(kind: mutation) }")]
    [InlineData("query { a(s: \"\\\"} mutation {\") }")]
    [InlineData("query { a(u: \"\\u0041 \\u{1F600}\") }")]
    [InlineData("query($x: [Int!]! = [1, 2], $y: In = {a: {b: [true, null, ENUM, 1.5e3, -0, \"s\"]}}) @dir(a: 1) { a(x: $x) @include(if: true) { ...F ... on T { b } ... @skip(if: false) { c } } }\nfragment F on T { d }")]
    public void Tricky_queries_are_queries(string document)
    {
        Assert.Equal(GraphQlOperationType.Query, TypeOf(document));
    }

    [Fact]
    public void A_mutation_hidden_after_a_fragment_is_found()
    {
        const string Document = """
            # A fragment first, with "query" and "mutation" in strings.
            fragment Fields on Customer { id name(format: "query { x }") }

            mutation DeleteCustomer($id: ID!) {
              deleteCustomer(id: $id) { ...Fields }
            }
            """;
        Assert.Equal(GraphQlOperationType.Mutation, TypeOf(Document));
    }

    [Fact]
    public void Several_operations_need_a_name_and_the_named_one_decides()
    {
        const string Document = "query Read { a } mutation Write { b } subscription Watch { c }";

        var e = Expect.Fails(() => TypeOf(Document), ErrorCode.Usage);
        Assert.Contains("3 operations", e.Message, StringComparison.Ordinal);
        Assert.Contains("operation_name", e.Message, StringComparison.Ordinal);

        Assert.Equal(GraphQlOperationType.Query, TypeOf(Document, "Read"));
        Assert.Equal(GraphQlOperationType.Mutation, TypeOf(Document, "Write"));
        Assert.Equal(GraphQlOperationType.Subscription, TypeOf(Document, "Watch"));
        Expect.Fails(() => TypeOf(Document, "write"), ErrorCode.Usage);
        Expect.Fails(() => TypeOf(Document, "Missing"), ErrorCode.Usage);
    }

    [Theory]
    [InlineData("query A { a } query A { b }", "more than one operation named 'A'")]
    [InlineData("{ a } mutation M { b }", "anonymous operation")]
    [InlineData("fragment F on T { a }", "no operation")]
    [InlineData("", "empty")]
    [InlineData("   # only a comment", "does not parse")]
    [InlineData("{ a ", "does not parse")]
    [InlineData("{ }", "does not parse")]
    [InlineData("{ a(x: ) }", "does not parse")]
    [InlineData("{ a(x: \"unterminated) }", "unterminated string")]
    [InlineData("{ a(x: \"\"\"unterminated) }", "unterminated block string")]
    [InlineData("{ a(x: \"line\nbreak\") }", "line break")]
    [InlineData("{ a(x: \"\\q\") }", "invalid escape")]
    [InlineData("{ a(x: 01) }", "leading zero")]
    [InlineData("{ a(x: 1.) }", "without digits")]
    [InlineData("{ a(x: 1abc) }", "followed directly")]
    [InlineData("{ a . b }", "lone '.'")]
    [InlineData("query ($x: Int = $y) { a }", "variable cannot be used")]
    [InlineData("type Query { a: Int }", "type system definition")]
    [InlineData("schema { query: Q }", "type system definition")]
    [InlineData("mutation { a } }", "unexpected")]
    [InlineData("fragment on on T { a } { b }", "name other than 'on'")]
    [InlineData("{ a } ;", "unexpected character")]
    public void Invalid_documents_are_refused(string document, string expected)
    {
        var e = Expect.Fails(() => TypeOf(document), ErrorCode.Usage);
        Assert.Contains(expected, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Errors_say_where()
    {
        var e = Expect.Fails(() => TypeOf("query {\n  a(x: )\n}"), ErrorCode.Usage);
        Assert.Contains("(line 2, column 8)", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Deep_nesting_is_refused()
    {
        var deep = string.Concat(Enumerable.Repeat("{ a ", 200)) + string.Concat(Enumerable.Repeat("}", 200));
        var e = Expect.Fails(() => TypeOf(deep), ErrorCode.Usage);
        Assert.Contains("nested more than", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Graphql_posts_query_variables_and_operation_name_as_json()
    {
        using var kit = new ApiKit(_ => Http.Json("{\"data\":{\"a\":1},\"errors\":[{\"message\":\"partial\"}]}"));
        var source = ApiKit.GraphQl();
        var request = new GraphQlRequest("query Q($n: Int) { a(n: $n) } mutation M { b }") { OperationName = "Q", Variables = new JsonObject { ["n"] = 5 } };

        var result = await kit.Client.GraphQlAsync(source, request, ApiKit.Options(), Ct);

        var seen = kit.Handler.Seen.Single();
        Assert.Equal("POST", seen.Method);
        Assert.Equal("https://api.example.com/graphql", seen.Uri.AbsoluteUri);
        Assert.Equal("application/json", seen.ContentType);
        var body = JsonNode.Parse(seen.Body!)!;
        Assert.Equal(request.Query, (string?)body["query"]);
        Assert.Equal(5, (int)body["variables"]!["n"]!);
        Assert.Equal("Q", (string?)body["operationName"]);
        Assert.Equal(1, (int)result.Json!["data"]!["a"]!);
        Assert.Equal("partial", (string?)result.Json!["errors"]![0]!["message"]);
    }

    [Fact]
    public async Task Subscriptions_and_ambiguous_documents_are_refused_before_sending()
    {
        using var kit = new ApiKit();
        await Expect.FailsAsync(() => kit.Client.GraphQlAsync(ApiKit.GraphQl(), new GraphQlRequest("subscription { a }"), ApiKit.Options(), Ct), ErrorCode.Usage);
        await Expect.FailsAsync(() => kit.Client.GraphQlAsync(ApiKit.GraphQl(), new GraphQlRequest("query A { a } query B { b }"), ApiKit.Options(), Ct), ErrorCode.Usage);
        Assert.Empty(kit.Handler.Seen);
    }

    [Fact]
    public async Task Graphql_never_follows_redirects()
    {
        using var kit = new ApiKit(_ => Http.Redirect("/graphql2", System.Net.HttpStatusCode.PermanentRedirect));
        var result = await kit.Client.GraphQlAsync(ApiKit.GraphQl(), new GraphQlRequest("{ a }"), ApiKit.Options(), Ct);
        Assert.Equal(308, result.Status);
        Assert.Single(kit.Handler.Seen);
    }
}
