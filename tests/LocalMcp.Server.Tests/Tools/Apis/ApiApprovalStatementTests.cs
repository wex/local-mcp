using LocalMcp.Core.Contracts;
using LocalMcp.Server.Tools.Apis;

namespace LocalMcp.Server.Tests.Tools.Apis;

/// <summary>What the user approves shows everything an identical retry must repeat (integration 9).</summary>
public sealed class ApiApprovalStatementTests
{
    [Fact]
    public void An_http_write_lists_the_agents_headers_after_the_url_sorted()
    {
        var headers = new Dictionary<string, string> { ["If-Match"] = "\"v7\"", ["Accept"] = "application/json" };

        var statement = ApiAccess.HttpStatement("PATCH", "https://api.example.com/v1/orders/1", headers);

        Assert.Equal("PATCH https://api.example.com/v1/orders/1\nAccept: application/json\nIf-Match: \"v7\"", statement);
    }

    [Fact]
    public void An_http_write_without_headers_is_the_method_and_url()
    {
        Assert.Equal("DELETE https://api.example.com/v1/orders/1", ApiAccess.HttpStatement("DELETE", "https://api.example.com/v1/orders/1", new Dictionary<string, string>()));
    }

    [Fact]
    public void A_graphql_mutation_names_the_chosen_operation()
    {
        const string Document = "mutation A { a } mutation B { b }";

        Assert.Equal("# operation: B\n" + Document, ApiAccess.GraphQlStatement(new GraphQlRequest(Document) { OperationName = "B" }));
        Assert.Equal(Document, ApiAccess.GraphQlStatement(new GraphQlRequest(Document)));
    }
}
