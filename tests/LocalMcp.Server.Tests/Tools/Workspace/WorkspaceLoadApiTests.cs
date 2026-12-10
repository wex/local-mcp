using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Runtime;
using LocalMcp.Server.Tests.Tools.Apis;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Workspace;

/// <summary>
/// The API form of <c>workspace_load</c> (PLAN 7g) through the real server, the real Core
/// workspace (DuckDB) and the real API client and loader: pages followed, the table's source
/// recorded as the API, and a saved workspace with API sources listed and checked for remote clients.
/// </summary>
public sealed class WorkspaceLoadApiTests : IDisposable
{
    private readonly AppPaths _paths = AppPaths.ForTemp();

    // Registered before Core's modules, so it is the server's activity log.
    private readonly RecordingActivityLog _activity = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path.GetDirectoryName(_paths.SettingsDirectory)!, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private Task<ApiHarness> StartAsync() =>
        ApiHarness.StartAsync(configure: services =>
        {
            services.AddSingleton(_paths);
            services.AddSingleton<IActivityLog>(_activity);
            services.AddServiceModules(typeof(CoreText).Assembly);
        });

    [Fact]
    public async Task A_paged_rest_load_becomes_a_table_whose_source_is_the_api_and_survives_a_save()
    {
        await using var harness = await StartAsync();
        var client = await harness.LocalAsync(Ct);

        var load = Success(await client.CallToolAsync(
            "workspace_load",
            Args(
                ("api", "shop"),
                ("path", "v1/pages"),
                ("paginate", Json("""{"style": "page", "parameter": "page"}""")),
                ("records_path", "data.items"),
                ("table", "orders")),
            cancellationToken: Ct));

        Assert.Equal("orders", load.GetProperty("table").GetString());
        Assert.Equal(6, load.GetProperty("row_count").GetInt64());
        Assert.Equal(3, load.GetProperty("pages").GetInt32());
        Assert.False(load.GetProperty("truncated").GetBoolean());
        Assert.Equal(["id", "status"], load.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("name").GetString()));
        Assert.Equal(4, harness.Http.Requests.Count);
        Assert.All(harness.Http.Requests, r => Assert.Contains($"api_key={TestApiServer.ApiKey}", r.PathAndQuery, StringComparison.Ordinal));

        var entry = _activity.Entries.Single(e => e.Tool == "workspace_load");
        Assert.Equal("shop", entry.Profile);
        Assert.Equal($"GET {harness.Http.Base}/api/v1/pages?api_key=[redacted]", entry.Statement);
        Assert.Equal(6, entry.RowCount);
        Assert.Contains("\"paginate\":{\"style\":\"page\"", entry.ArgumentsJson, StringComparison.Ordinal);

        var count = Success(await client.CallToolAsync("workspace_query", Args(("sql", "select count(*) as n from orders where status = 'paid'")), cancellationToken: Ct));
        Assert.Equal(3, count.GetProperty("rows")[0].GetProperty("n").GetInt64());

        Success(await client.CallToolAsync("workspace_save", Args(("name", "api-orders")), cancellationToken: Ct));
        var listed = Success(await client.CallToolAsync("list_saved_workspaces", Args(), cancellationToken: Ct)).GetProperty("workspaces").EnumerateArray().Single(w => w.GetProperty("name").GetString() == "api-orders");
        Assert.Equal(["shop"], listed.GetProperty("source_apis").EnumerateArray().Select(a => a.GetString()));
        Assert.Empty(listed.GetProperty("source_profiles").EnumerateArray());
        Assert.False(listed.TryGetProperty("unknown_origin", out _));

        // A remote client lists and opens it only when the API is on its policy (matched by id, so a rename keeps it).
        await harness.SetPolicyAsync(new ClientPolicy { AllowedApis = ["graph"] });
        var other = await harness.RemoteAsync(Ct);
        Assert.Empty(Success(await other.Client.CallToolAsync("list_saved_workspaces", Args(), cancellationToken: Ct)).GetProperty("workspaces").EnumerateArray());
        Error(await other.Client.CallToolAsync("workspace_open", Args(("name", "api-orders")), cancellationToken: Ct), "USAGE");

        await harness.Apis.SaveAsync(harness.Shop with { Name = "webshop" }, Ct);
        await harness.SetPolicyAsync(new ClientPolicy { AllowedApis = ["webshop"] });
        var allowed = await harness.RemoteAsync(Ct);
        var seen = Success(await allowed.Client.CallToolAsync("list_saved_workspaces", Args(), cancellationToken: Ct)).GetProperty("workspaces").EnumerateArray().Single();
        Assert.Equal(["webshop"], seen.GetProperty("source_apis").EnumerateArray().Select(a => a.GetString()));
        Success(await allowed.Client.CallToolAsync("workspace_open", Args(("name", "api-orders")), cancellationToken: Ct));

        // Disabled for agents: unknown again.
        await harness.Apis.SaveAsync(harness.Shop with { Name = "webshop", EnabledForAgents = false }, Ct);
        Assert.Empty(Success(await allowed.Client.CallToolAsync("list_saved_workspaces", Args(), cancellationToken: Ct)).GetProperty("workspaces").EnumerateArray());
    }

    [Fact]
    public async Task A_graphql_load_reads_the_records_and_a_write_or_mixed_form_is_refused()
    {
        await using var harness = await StartAsync();
        var client = await harness.LocalAsync(Ct);

        var load = Success(await client.CallToolAsync(
            "workspace_load",
            Args(("api", "graph"), ("graphql", "query { orders { id status } }"), ("records_path", "data.orders"), ("table", "g")),
            cancellationToken: Ct));
        Assert.Equal(1, load.GetProperty("row_count").GetInt64());
        Assert.Equal(1, load.GetProperty("pages").GetInt32());

        Error(await client.CallToolAsync("workspace_load", Args(("api", "graph"), ("graphql", "mutation { addOrder { id } }"), ("table", "m")), cancellationToken: Ct), "USAGE");
        Error(await client.CallToolAsync("workspace_load", Args(("api", "shop"), ("path", "v1/orders"), ("method", "DELETE"), ("table", "d")), cancellationToken: Ct), "USAGE");
        Error(await client.CallToolAsync("workspace_load", Args(("api", "shop"), ("profile", "sales"), ("sql", "select 1"), ("table", "x")), cancellationToken: Ct), "USAGE");
        Error(await client.CallToolAsync("workspace_load", Args(("api", "shop"), ("table", "x")), cancellationToken: Ct), "USAGE");
        Error(await client.CallToolAsync("workspace_load", Args(("profile", "sales"), ("sql", "select 1"), ("path", "v1"), ("table", "x")), cancellationToken: Ct), "USAGE");
        Error(await client.CallToolAsync("workspace_load", Args(("api", "shop"), ("path", "v1/pages"), ("paginate", Json("""{"style": "sideways"}""")), ("table", "x")), cancellationToken: Ct), "USAGE");
        Error(await client.CallToolAsync("workspace_load", Args(("api", "nope"), ("path", "v1/pages"), ("table", "x")), cancellationToken: Ct), "UNKNOWN_API");
        Assert.Single(harness.Http.Requests);
    }

    [Fact]
    public async Task The_page_cap_truncates_the_load()
    {
        await using var harness = await StartAsync();
        var client = await harness.LocalAsync(Ct);

        var load = Success(await client.CallToolAsync(
            "workspace_load",
            Args(("api", "shop"), ("path", "v1/pages"), ("paginate", Json("""{"style": "page", "parameter": "page", "max_pages": 2}""")), ("records_path", "data.items"), ("table", "two")),
            cancellationToken: Ct));

        Assert.True(load.GetProperty("truncated").GetBoolean());
        Assert.Equal(4, load.GetProperty("row_count").GetInt64());
        Assert.Contains("max_pages", load.GetProperty("note").GetString(), StringComparison.Ordinal);
    }
}
