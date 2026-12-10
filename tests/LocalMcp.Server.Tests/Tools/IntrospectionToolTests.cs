using LocalMcp.Core.Contracts;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools;

public sealed class IntrospectionToolTests
{
    private static readonly TableDescription Orders = new(
        "public",
        "orders",
        TableKind.Table,
        [new ColumnDescription("id", "INT8", false, null), new ColumnDescription("customer_id", "INT8", true, "0")],
        ["id"],
        [new ForeignKeyInfo("orders_customer_fk", ["customer_id"], "public", "customers", ["id"])],
        [new IndexInfo("orders_pkey", ["id"], true)]);

    [Fact]
    public async Task Db_tables_lists_tables_and_views()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        (string Profile, string? Schema)? seen = null;
        server.Runner.OnListTables = (profile, schema, _) =>
        {
            seen = (profile, schema);
            return Task.FromResult<IReadOnlyList<TableInfo>>([new TableInfo(null, "t", TableKind.Table), new TableInfo("s", "v", TableKind.View)]);
        };
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("db_tables", Args(("profile", "local"), ("schema", "s")), cancellationToken: ct));

        Assert.Equal("""{"tables":[{"name":"t","kind":"table"},{"schema":"s","name":"v","kind":"view"}]}""", json.GetRawText());
        Assert.Equal(("local", "s"), seen);
        var entry = Assert.Single(server.Activity.Entries);
        Assert.Equal(2, entry.RowCount);
        Assert.Null(entry.Statement);
        Assert.Equal("""{"schema":"s"}""", entry.ArgumentsJson);
    }

    [Fact]
    public async Task Db_tables_without_schema_passes_null()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        string? seenSchema = "unset";
        server.Runner.OnListTables = (_, schema, _) =>
        {
            seenSchema = schema;
            return Task.FromResult<IReadOnlyList<TableInfo>>([]);
        };
        var client = await server.ConnectAsync("x", ct);

        Success(await client.CallToolAsync("db_tables", Args(("profile", "local"), ("schema", "")), cancellationToken: ct));
        Assert.Null(seenSchema);
        Assert.Null(server.Activity.Entries.Single().ArgumentsJson);
    }

    [Fact]
    public async Task Db_describe_returns_columns_keys_and_indexes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Runner.OnDescribe = (_, table, _) => Task.FromResult(Orders with { Name = table });
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("db_describe", Args(("profile", "local"), ("table", "orders")), cancellationToken: ct));

        Assert.Equal(
            """{"schema":"public","name":"orders","kind":"table","columns":[{"name":"id","type":"INT8","nullable":false},{"name":"customer_id","type":"INT8","nullable":true,"default":"0"}],"primary_key":["id"],"foreign_keys":[{"name":"orders_customer_fk","columns":["customer_id"],"referenced_schema":"public","referenced_table":"customers","referenced_columns":["id"]}],"indexes":[{"name":"orders_pkey","columns":["id"],"unique":true}]}""",
            json.GetRawText());
        var entry = server.Activity.Entries.Single();
        Assert.Null(entry.Statement);
        Assert.Equal("""{"table":"orders"}""", entry.ArgumentsJson);
        Assert.Equal("local", entry.Profile);
    }

    [Fact]
    public async Task Db_describe_of_a_missing_table_is_USAGE()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Runner.OnDescribe = (_, table, _) => throw new LocalMcpException(ErrorCode.Usage, $"Table '{table}' does not exist.");
        var client = await server.ConnectAsync("x", ct);

        var message = Error(await client.CallToolAsync("db_describe", Args(("profile", "local"), ("table", "nope")), cancellationToken: ct), "USAGE");
        Assert.Equal("Table 'nope' does not exist.", message);

        Error(await client.CallToolAsync("db_describe", Args(("profile", "local")), cancellationToken: ct), "USAGE");
    }

    [Fact]
    public async Task Db_schema_reports_truncation_and_omitted_tables()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        RequestedLimits? seenLimits = null;
        server.Runner.OnSchema = (_, _, limits, _) =>
        {
            seenLimits = limits;
            return Task.FromResult(new SchemaResult([Orders], true, ["customers", "items"]));
        };
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("db_schema", Args(("profile", "local"), ("max_bytes", 1000)), cancellationToken: ct));

        Assert.True(json.GetProperty("truncated").GetBoolean());
        Assert.Equal(["customers", "items"], json.GetProperty("omitted_tables").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("orders", json.GetProperty("tables")[0].GetProperty("name").GetString());
        Assert.Equal(new RequestedLimits(MaxBytes: 1000), seenLimits);
        Assert.Equal("""{"max_bytes":1000}""", server.Activity.Entries.Single().ArgumentsJson);
    }

    [Fact]
    public async Task Db_schema_logs_its_schema_as_an_argument()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Runner.OnSchema = (_, _, _, _) => Task.FromResult(new SchemaResult([Orders], false, []));
        var client = await server.ConnectAsync("x", ct);

        Success(await client.CallToolAsync("db_schema", Args(("profile", "local"), ("schema", "public")), cancellationToken: ct));

        var entry = server.Activity.Entries.Single();
        Assert.Null(entry.Statement);
        Assert.Equal("""{"schema":"public"}""", entry.ArgumentsJson);
        Assert.Equal(1, entry.RowCount);
    }

    [Theory]
    [InlineData("db_tables", ErrorCode.UnknownProfile, "UNKNOWN_PROFILE")]
    [InlineData("db_tables", ErrorCode.ConnectionFailed, "CONNECTION_FAILED")]
    [InlineData("db_describe", ErrorCode.QueryError, "QUERY_ERROR")]
    [InlineData("db_describe", ErrorCode.Timeout, "TIMEOUT")]
    [InlineData("db_schema", ErrorCode.UnknownProfile, "UNKNOWN_PROFILE")]
    [InlineData("db_schema", ErrorCode.ConnectionFailed, "CONNECTION_FAILED")]
    public async Task Introspection_failures_map_to_their_code(string tool, ErrorCode code, string wire)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Runner.OnListTables = (_, _, _) => throw new LocalMcpException(code, "x");
        server.Runner.OnDescribe = (_, _, _) => throw new LocalMcpException(code, "x");
        server.Runner.OnSchema = (_, _, _, _) => throw new LocalMcpException(code, "x");
        var client = await server.ConnectAsync("x", ct);

        Error(await client.CallToolAsync(tool, Args(("profile", "local"), ("table", "t")), cancellationToken: ct), wire);
        Assert.Equal(code, server.Activity.Entries.Single().Error);
    }
}
