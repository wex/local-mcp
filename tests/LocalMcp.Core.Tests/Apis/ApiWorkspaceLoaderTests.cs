using System.Net;
using System.Text.Json.Nodes;
using LocalMcp.Core.Apis;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Tests.Workspace;
using LocalMcp.Core.Workspace;

namespace LocalMcp.Core.Tests.Apis;

/// <summary>A workspace that records the table a loader creates and the rows it appends.</summary>
internal sealed class RecordingWorkspace : IWorkspace
{
    public string SessionId => "s1";

    public long SizeBytes => 0;

    public string? Table { get; private set; }

    public IReadOnlyList<WorkspaceColumn> Columns { get; private set; } = [];

    public bool Replace { get; private set; }

    public SourceProfile? Source { get; private set; }

    public List<object?[]> Rows { get; } = [];

    public bool Completed { get; private set; }

    public bool Disposed { get; private set; }

    /// <summary>The value of <paramref name="column"/> in row <paramref name="row"/>.</summary>
    public object? Value(int row, string column) => Rows[row][Columns.Select(c => c.Name).ToList().IndexOf(column)];

    public Task<IWorkspaceTableWriter> CreateTableAsync(string table, IReadOnlyList<WorkspaceColumn> columns, bool replace, SourceProfile source, CancellationToken cancellationToken)
    {
        Table = table;
        Columns = columns;
        Replace = replace;
        Source = source;
        return Task.FromResult<IWorkspaceTableWriter>(new Writer(this));
    }

    public Task<IWorkspaceTableWriter> CreateTableAsync(string table, IReadOnlyList<WorkspaceColumn> columns, bool replace, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("An API load must record its source.");

    public Task<IReadOnlyList<WorkspaceTableInfo>> ListTablesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<QueryResult> QueryAsync(string sql, IReadOnlyList<object?> parameters, RequestedLimits? limits, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<WorkspaceTableInfo> ImportAsync(string table, ResolvedPath file, FileFormat format, bool replace, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<ExportResult> ExportAsync(string sql, IReadOnlyList<object?> parameters, ResolvedPath file, FileFormat format, CancellationToken cancellationToken) => throw new NotSupportedException();

    private sealed class Writer(RecordingWorkspace owner) : IWorkspaceTableWriter
    {
        public long RowCount => owner.Rows.Count;

        public void AppendRow(ReadOnlySpan<object?> values) => owner.Rows.Add(values.ToArray());

        public Task<WorkspaceTableInfo> CompleteAsync(CancellationToken cancellationToken)
        {
            owner.Completed = true;
            return Task.FromResult(new WorkspaceTableInfo(owner.Table!, [.. owner.Columns.Select(c => new ColumnInfo(c.Name, c.DuckDbType))], owner.Rows.Count));
        }

        public ValueTask DisposeAsync()
        {
            owner.Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>The API form of <c>workspace_load</c>: pagination, typing, ignored fields, limits and the source record.</summary>
public sealed class ApiWorkspaceLoaderTests
{
    private static CancellationToken Ct => ApiKit.Ct;

    private static ApiWorkspaceLoader Loader(ApiKit kit) => new(kit.Client, kit.Time);

    private static ApiLoadRequest Get(string path, ApiPagination? pagination = null, string? records = null, params (string, string)[] query) =>
        new("orders")
        {
            Request = new ApiRequest("GET", path) { Query = [.. query.Select(q => new KeyValuePair<string, string>(q.Item1, q.Item2))] },
            Pagination = pagination ?? new ApiPagination(ApiPaginationStyle.None),
            RecordsPath = records,
        };

    private static Dictionary<string, string> QueryOf(SeenRequest r) =>
        ApiUrls.ParseQuery(r.Uri.Query).ToDictionary(p => p.Key, p => p.Value);

    [Fact]
    public async Task One_page_becomes_a_typed_table_that_records_the_api_as_its_source()
    {
        using var kit = new ApiKit(_ => Http.Json("""
            {"data":{"items":[
              {"id":1,"name":"a","price":1.5,"active":true,"tags":["x"],"meta":{"k":1},"big":9007199254740993,"mixed":1,"none":null},
              {"id":2,"name":"b","price":2,"active":false,"tags":[],"meta":null,"big":1,"mixed":"two","none":null}
            ]}}
            """));
        var ws = new RecordingWorkspace();
        var source = ApiKit.Rest();

        var result = await Loader(kit).LoadAsync(ws, source, Get("orders", records: "data.items") with { Replace = true }, Ct);

        Assert.Equal("orders", ws.Table);
        Assert.True(ws.Replace);
        Assert.Equal(new SourceProfile(source.Id, "shop", SourceKind.Api), ws.Source);
        Assert.Equal(
            ["id BIGINT", "name VARCHAR", "price DOUBLE", "active BOOLEAN", "tags VARCHAR", "meta VARCHAR", "big VARCHAR", "mixed VARCHAR", "none VARCHAR"],
            ws.Columns.Select(c => $"{c.Name} {c.DuckDbType}"));
        Assert.Equal([1L, "a", 1.5, true, "[\"x\"]", "{\"k\":1}", "9007199254740993", "1", null], ws.Rows[0]);
        Assert.Equal([2L, "b", 2.0, false, "[]", null, "1", "two", null], ws.Rows[1]);
        Assert.True(ws.Completed);
        Assert.Equal(2, result.Table.RowCount);
        Assert.False(result.Truncated);
        Assert.Equal(1, result.Pages);
        Assert.Empty(result.IgnoredFields);
    }

    [Fact]
    public async Task Values_that_do_not_fit_their_column_become_null_and_late_fields_are_ignored()
    {
        var first = new JsonArray([.. Enumerable.Range(0, 3).Select(i => (JsonNode)new JsonObject { ["n"] = i, ["ok"] = true, ["x"] = 0.5 })]);
        var page = 0;
        using var kit = new ApiKit(_ => ++page switch
        {
            1 => Http.Json(first),
            2 => Http.Json("""[{"n":"seven","ok":1,"x":"y","extra":1,"N":5},{"n":2.5,"ok":null,"x":3,"other":2}]"""),
            _ => Http.Json("[]"),
        });
        var ws = new RecordingWorkspace();

        var result = await Loader(kit).LoadAsync(ws, ApiKit.Rest(), Get("items", new ApiPagination(ApiPaginationStyle.Page) { Parameter = "page" }), Ct);

        Assert.Equal(["n BIGINT", "ok BOOLEAN", "x DOUBLE"], ws.Columns.Select(c => $"{c.Name} {c.DuckDbType}"));
        Assert.Equal([null, null, null], ws.Rows[3]);
        Assert.Equal([null, null, 3.0], ws.Rows[4]);
        Assert.Equal(["extra", "N", "other"], result.IgnoredFields);
        Assert.Equal(2, result.Pages);
        Assert.Equal(5, result.Table.RowCount);
    }

    [Fact]
    public async Task Columns_come_from_the_first_page_with_case_clashes_renamed()
    {
        using var kit = new ApiKit(_ => Http.Json("""[{"id":1},{"ID":2,"":"blank","a\nb":3}]"""));
        var ws = new RecordingWorkspace();
        await Loader(kit).LoadAsync(ws, ApiKit.Rest(), Get("items"), Ct);
        Assert.Equal(["id", "ID_2", "column_3", "a_b"], ws.Columns.Select(c => c.Name));
    }

    [Fact]
    public async Task A_single_object_is_one_record_and_scalars_are_values()
    {
        using var one = new ApiKit(_ => Http.Json("""{"id":7,"name":"x"}"""));
        var ws = new RecordingWorkspace();
        await Loader(one).LoadAsync(ws, ApiKit.Rest(), Get("me"), Ct);
        Assert.Single(ws.Rows);

        using var scalars = new ApiKit(_ => Http.Json("""{"ids":[3,4,5]}"""));
        var ws2 = new RecordingWorkspace();
        await Loader(scalars).LoadAsync(ws2, ApiKit.Rest(), Get("ids", records: "ids"), Ct);
        Assert.Equal(["value BIGINT"], ws2.Columns.Select(c => $"{c.Name} {c.DuckDbType}"));
        Assert.Equal([5L], ws2.Rows[2]);
    }

    [Fact]
    public async Task Link_header_pagination_follows_next_links_on_the_same_origin()
    {
        using var kit = new ApiKit(r =>
        {
            var page = QueryOf(r).GetValueOrDefault("page", "1");
            var response = Http.Json($$"""[{"page":{{page}}}]""");
            if (page != "3")
            {
                response.Headers.TryAddWithoutValidation("Link", $"<https://api.example.com/v1/items?page={int.Parse(page, System.Globalization.CultureInfo.InvariantCulture) + 1}&per_page=1>; rel=\"next\", <https://api.example.com/v1/items?page=3>; rel=\"last\"");
            }

            return response;
        });
        var ws = new RecordingWorkspace();

        var result = await Loader(kit).LoadAsync(ws, ApiKit.Rest(), Get("items", new ApiPagination(ApiPaginationStyle.LinkHeader)), Ct);

        Assert.Equal(3, result.Pages);
        Assert.Equal([1L, 2L, 3L], ws.Rows.Select(r => r[0]));
        Assert.Equal("https://api.example.com/v1/items?page=2&per_page=1", kit.Handler.Seen[1].Uri.AbsoluteUri);
    }

    [Fact]
    public async Task A_next_link_to_another_origin_fails_the_load()
    {
        using var kit = new ApiKit(_ =>
        {
            var response = Http.Json("""[{"a":1}]""");
            response.Headers.TryAddWithoutValidation("Link", "<https://evil.example/v1/items?page=2>; rel=next");
            return response;
        });
        var ws = new RecordingWorkspace();
        var e = await Expect.FailsAsync(() => Loader(kit).LoadAsync(ws, ApiKit.Rest(), Get("items", new ApiPagination(ApiPaginationStyle.LinkHeader)), Ct), ErrorCode.ApiError);
        Assert.Contains("leads outside", e.Message, StringComparison.Ordinal);
        Assert.Single(kit.Handler.Seen);
        Assert.True(ws.Disposed);
        Assert.False(ws.Completed);
    }

    [Fact]
    public async Task Cursor_pagination_reads_the_next_cursor_from_the_body()
    {
        using var kit = new ApiKit(r =>
        {
            var cursor = QueryOf(r).GetValueOrDefault("after");
            return cursor switch
            {
                null => Http.Json("""{"items":[{"v":1},{"v":2}],"meta":{"next":"c2"}}"""),
                "c2" => Http.Json("""{"items":[{"v":3}],"meta":{"next":"c3"}}"""),
                _ => Http.Json("""{"items":[{"v":4}],"meta":{"next":null}}"""),
            };
        });
        var ws = new RecordingWorkspace();
        var pagination = new ApiPagination(ApiPaginationStyle.Cursor) { Parameter = "after", CursorPath = "meta.next", SizeParameter = "limit", Size = 2 };

        var result = await Loader(kit).LoadAsync(ws, ApiKit.Rest(), Get("items", pagination, "items"), Ct);

        Assert.Equal(3, result.Pages);
        Assert.Equal(4, result.Table.RowCount);
        Assert.All(kit.Handler.Seen, r => Assert.Equal("2", QueryOf(r)["limit"]));
        Assert.Equal(["", "c2", "c3"], kit.Handler.Seen.Select(r => QueryOf(r).GetValueOrDefault("after", string.Empty)));
    }

    [Fact]
    public async Task A_repeated_cursor_stops_the_load()
    {
        using var kit = new ApiKit(_ => Http.Json("""{"items":[{"v":1}],"next":"same"}"""));
        var result = await Loader(kit).LoadAsync(new RecordingWorkspace(), ApiKit.Rest(), Get("items", new ApiPagination(ApiPaginationStyle.Cursor) { Parameter = "c", CursorPath = "next" }, "items"), Ct);
        Assert.Equal(2, result.Pages);
    }

    [Fact]
    public async Task Page_pagination_counts_pages_and_stops_at_an_empty_one()
    {
        using var kit = new ApiKit(r => int.Parse(QueryOf(r)["p"], System.Globalization.CultureInfo.InvariantCulture) < 3 ? Http.Json("""[{"a":1},{"a":2}]""") : Http.Json("[]"));
        var result = await Loader(kit).LoadAsync(new RecordingWorkspace(), ApiKit.Rest(), Get("items", new ApiPagination(ApiPaginationStyle.Page) { Parameter = "p" }), Ct);

        Assert.Equal(["1", "2", "3"], kit.Handler.Seen.Select(r => QueryOf(r)["p"]));
        Assert.Equal(2, result.Pages);
        Assert.Equal(4, result.Table.RowCount);
        Assert.False(result.Truncated);
    }

    [Fact]
    public async Task Offset_pagination_steps_by_the_records_received()
    {
        using var kit = new ApiKit(r => QueryOf(r)["offset"] switch
        {
            "10" => Http.Json("""[{"a":1},{"a":2},{"a":3}]"""),
            "13" => Http.Json("""[{"a":4}]"""),
            _ => Http.Json("[]"),
        });
        var result = await Loader(kit).LoadAsync(new RecordingWorkspace(), ApiKit.Rest(), Get("items", new ApiPagination(ApiPaginationStyle.Offset) { Parameter = "offset", Start = 10 }), Ct);

        Assert.Equal(["10", "13", "14"], kit.Handler.Seen.Select(r => QueryOf(r)["offset"]));
        Assert.Equal(4, result.Table.RowCount);
    }

    [Fact]
    public async Task The_page_cap_truncates_the_load()
    {
        using var kit = new ApiKit(_ => Http.Json("""[{"a":1}]"""));
        var result = await Loader(kit).LoadAsync(new RecordingWorkspace(), ApiKit.Rest(), Get("items", new ApiPagination(ApiPaginationStyle.Page) { Parameter = "p", MaxPages = 3 }), Ct);
        Assert.True(result.Truncated);
        Assert.Equal(3, result.Pages);
        Assert.Equal(3, kit.Handler.Seen.Count);
    }

    [Fact]
    public async Task Row_and_byte_limits_truncate_and_keep_what_was_loaded()
    {
        using var kit = new ApiKit(_ => Http.Json("""[{"s":"aaaa"},{"s":"bbbb"},{"s":"cccc"}]"""));

        var ws = new RecordingWorkspace();
        var rows = await Loader(kit).LoadAsync(ws, ApiKit.Rest(), Get("items") with { Limits = new RequestedLoadLimits(MaxRows: 2) }, Ct);
        Assert.True(rows.Truncated);
        Assert.Equal(2, ws.Rows.Count);

        var ws2 = new RecordingWorkspace();
        var bytes = await Loader(kit).LoadAsync(ws2, ApiKit.Rest(configure: s => s with { LoadCeiling = new LoadLimits(null, 9, TimeSpan.FromMinutes(1)) }), Get("items"), Ct);
        Assert.True(bytes.Truncated);
        Assert.Equal(2, ws2.Rows.Count);
    }

    [Fact]
    public async Task The_load_timeout_fails_the_load()
    {
        using var kit = new ApiKit();
        kit.Handler.Respond = async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return Http.Json("[]");
        };
        var source = ApiKit.Rest(configure: s => s with { LoadCeiling = new LoadLimits(null, 1 << 20, TimeSpan.FromSeconds(10)) });
        var ws = new RecordingWorkspace();
        var load = Loader(kit).LoadAsync(ws, source, Get("items"), Ct);
        for (var i = 0; i < 200 && kit.Handler.Seen.Count == 0; i++)
        {
            await Task.Delay(5, Ct);
        }

        kit.Time.Advance(TimeSpan.FromSeconds(10));

        await Expect.FailsAsync(() => load, ErrorCode.Timeout);
    }

    [Fact]
    public async Task An_error_page_fails_with_its_status_and_a_redacted_excerpt()
    {
        using var kit = new ApiKit(_ => Http.Json("""{"error":"key abcd-secret-1 is not allowed here"}""", HttpStatusCode.Forbidden));
        var source = ApiKit.Rest(configure: s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.ApiKeyQuery, Name = "key" } });
        await kit.Secrets.SetAsync(source.Id, "abcd-secret-1", Ct);

        var e = await Expect.FailsAsync(() => Loader(kit).LoadAsync(new RecordingWorkspace(), source, Get("items"), Ct), ErrorCode.ApiError);

        Assert.Equal("Page 1 from the API 'shop' failed with HTTP 403. {\"error\":\"key [redacted] is not allowed here\"}", e.Message);
    }

    [Theory]
    [InlineData("""{"data":[]}""", "data.items", "has no 'data.items'")]
    [InlineData("""{"items":"nope"}""", "items", "is not an array or object")]
    [InlineData("""[]""", null, "returned no records")]
    [InlineData("""not json""", null, "is not JSON")]
    public async Task Unusable_pages_are_api_errors(string body, string? records, string expected)
    {
        using var kit = new ApiKit(_ => Http.Json(body));
        var e = await Expect.FailsAsync(() => Loader(kit).LoadAsync(new RecordingWorkspace(), ApiKit.Rest(), Get("items", records: records), Ct), ErrorCode.ApiError);
        Assert.Contains(expected, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Graphql_loads_page_with_variables_and_refuse_errors_and_mutations()
    {
        using var kit = new ApiKit(r =>
        {
            var after = JsonNode.Parse(r.Body!)!["variables"]?["after"];
            return after is null
                ? Http.Json("""{"data":{"orders":{"nodes":[{"id":1},{"id":2}],"pageInfo":{"endCursor":"x"}}}}""")
                : Http.Json("""{"data":{"orders":{"nodes":[],"pageInfo":{"endCursor":null}}}}""");
        });
        var source = ApiKit.GraphQl();
        var request = new ApiLoadRequest("orders")
        {
            GraphQl = new GraphQlRequest("query($after: String, $first: Int) { orders(after: $after, first: $first) { nodes { id } pageInfo { endCursor } } }"),
            Pagination = new ApiPagination(ApiPaginationStyle.Cursor) { Parameter = "after", CursorPath = "data.orders.pageInfo.endCursor", SizeParameter = "first", Size = 50 },
            RecordsPath = "data.orders.nodes",
        };

        var ws = new RecordingWorkspace();
        var result = await Loader(kit).LoadAsync(ws, source, request, Ct);

        Assert.Equal(2, result.Table.RowCount);
        Assert.Equal(2, kit.Handler.Seen.Count);
        Assert.Equal(50, (int)JsonNode.Parse(kit.Handler.Seen[1].Body!)!["variables"]!["first"]!);
        Assert.Equal("x", (string?)JsonNode.Parse(kit.Handler.Seen[1].Body!)!["variables"]!["after"]);
        Assert.Equal(SourceKind.Api, ws.Source!.Kind);

        using var failing = new ApiKit(_ => Http.Json("""{"data":null,"errors":[{"message":"Field 'x' not found"}]}"""));
        var e = await Expect.FailsAsync(() => Loader(failing).LoadAsync(new RecordingWorkspace(), source, request, Ct), ErrorCode.ApiError);
        Assert.Contains("Field 'x' not found", e.Message, StringComparison.Ordinal);

        await Expect.FailsAsync(() => Loader(kit).LoadAsync(new RecordingWorkspace(), source, request with { GraphQl = new GraphQlRequest("mutation { a }") }, Ct), ErrorCode.Usage);
    }

    public static TheoryData<string, Func<ApiLoadRequest, ApiLoadRequest>> BadRequests => new()
    {
        { "not a valid workspace table name", r => r with { Table = "1bad" } },
        { "not both", r => r with { GraphQl = new GraphQlRequest("{ a }") } },
        { "not both", r => r with { Request = null } },
        { "A load only reads", r => r with { Request = new ApiRequest("POST", "items") } },
        { "A load only reads", r => r with { Request = new ApiRequest("DELETE", "items") } },
        { "HEAD request has no body", r => r with { Request = new ApiRequest("HEAD", "items") } },
        { "needs the parameter", r => r with { Pagination = new ApiPagination(ApiPaginationStyle.Page) } },
        { "path of the next cursor", r => r with { Pagination = new ApiPagination(ApiPaginationStyle.Cursor) { Parameter = "c" } } },
        { "page cap", r => r with { Pagination = new ApiPagination(ApiPaginationStyle.None) { MaxPages = 0 } } },
        { "page size needs", r => r with { Pagination = new ApiPagination(ApiPaginationStyle.None) { SizeParameter = "limit" } } },
        { "page size needs", r => r with { Pagination = new ApiPagination(ApiPaginationStyle.None) { SizeParameter = "limit", Size = 0 } } },
        { "cannot be negative", r => r with { Pagination = new ApiPagination(ApiPaginationStyle.Offset) { Parameter = "o", Start = -1 } } },
        { "cannot be used", r => r with { Request = new ApiRequest("GET", "../admin") } },
    };

    [Theory]
    [MemberData(nameof(BadRequests))]
    public async Task Bad_load_requests_are_refused_before_sending(string expected, Func<ApiLoadRequest, ApiLoadRequest> change)
    {
        using var kit = new ApiKit();
        var e = await Expect.FailsAsync(() => Loader(kit).LoadAsync(new RecordingWorkspace(), ApiKit.Rest(), change(Get("items")), Ct), ErrorCode.Usage);
        Assert.Contains(expected, e.Message, StringComparison.Ordinal);
        Assert.Empty(kit.Handler.Seen);
    }

    [Fact]
    public async Task A_read_post_path_can_be_loaded()
    {
        using var kit = new ApiKit(_ => Http.Json("""[{"a":1}]"""));
        var source = ApiKit.Rest(configure: s => s with { ReadPostPaths = ["/search"] });
        var request = new ApiLoadRequest("hits") { Request = new ApiRequest("POST", "search") { Body = new ApiBody { Json = new JsonObject { ["q"] = "x" } } } };
        var result = await Loader(kit).LoadAsync(new RecordingWorkspace(), source, request, Ct);
        Assert.Equal(1, result.Table.RowCount);
        Assert.Equal("POST", kit.Handler.Seen.Single().Method);
    }

    [Fact]
    public async Task A_load_into_a_real_workspace_keeps_types_and_the_api_source()
    {
        using var kit = new ApiKit(_ => Http.Json("""[{"id":1,"name":"a","price":1.25,"ok":true,"tags":[1,2]},{"id":2,"name":"b","price":3,"ok":false,"tags":null}]"""));
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var source = ApiKit.Rest();

        await Loader(kit).LoadAsync(ws, source, Get("items"), Ct);

        var result = await ws.QueryAsync("SELECT id, name, price, ok, tags FROM orders ORDER BY id");
        Assert.Equal(["BIGINT", "VARCHAR", "DOUBLE", "BOOLEAN", "VARCHAR"], result.Columns.Select(c => c.Type));
        Assert.Equal("[1,2]", (string?)result.Rows[0]["tags"]);
        Assert.Equal(3.0, (double)result.Rows[1]["price"]!);
        var recorded = (await ((DuckDbWorkspace)ws).ListSourcesAsync(Ct)).Single(s => s.Table == "orders");
        Assert.Equal([new SourceProfile(source.Id, "shop", SourceKind.Api)], recorded.Profiles);
        Assert.False(recorded.UnknownOrigin);
    }
}
