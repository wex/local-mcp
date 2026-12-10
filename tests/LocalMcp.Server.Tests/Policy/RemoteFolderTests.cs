using LocalMcp.Core.Contracts;
using LocalMcp.Server.Policy;
using LocalMcp.Server.Tests.Tools.Workspace;
using LocalMcp.Server.Tools;
using Microsoft.Extensions.DependencyInjection;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Policy;

/// <summary>Remote clients never write to shared folders, and read them only with the per-client opt-in.</summary>
public sealed class RemoteFolderTests : IDisposable
{
    private readonly TempFolder _folder = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Dispose();

    private async Task<PolicyHarness> StartAsync(ClientPolicy policy)
    {
        var harness = await PolicyHarness.StartAsync();
        await harness.Server.Folders.SaveAsync(new SharedFolder { Name = "reports", Path = _folder.Path, Access = FolderAccess.ReadWrite }, Ct);
        _folder.File("sales.csv");
        _folder.File("old.duckdb", "x");
        harness.Server.Workspaces.OnSave = (_, _, _, _) => Task.FromResult(new WorkspaceSaveResult([Samples.Orders(2)], 4096, 1));
        harness.Server.Workspaces.OnOpen = (_, _, _, _) => Task.FromResult(new WorkspaceOpenResult([Samples.Orders(2)], 1));
        harness.Server.Workspaces.Configure = w => w.OnImport = (table, _, _, _, _) => Task.FromResult(Samples.Orders(2) with { Name = table });
        await harness.SetPolicyAsync(policy);
        return harness;
    }

    [Fact]
    public async Task Export_is_refused_for_every_remote_session_even_when_called_past_the_list()
    {
        await using var harness = await StartAsync(new ClientPolicy { ReadSharedFolders = true, AllowWrites = true });
        var remote = await harness.RemoteAsync(Ct);
        Assert.DoesNotContain("workspace_export", await remote.ToolNamesAsync(Ct));

        // The tool is not in the session's list, so call the executor the way the tool would.
        var executor = harness.Server.Services.GetRequiredService<ToolExecutor>();
        var ran = false;
        var result = await executor.RunAsync<object>(
            new ToolCall(remote.Session, "workspace_export"),
            server: null,
            _ =>
            {
                ran = true;
                return Task.FromResult(new object());
            },
            Ct);

        Assert.Equal(SessionPolicy.FolderWriteRefused, Error(result, "NOT_ALLOWED_FOR_CLIENT"));
        Assert.False(ran);
        Assert.Equal(ClientOrigin.Remote, Assert.Single(harness.Server.Activity.Entries).Origin);
    }

    [Theory]
    [InlineData("reports/copy.duckdb")]
    [InlineData("nosuch/copy.duckdb")]
    [InlineData("reports/../../escape.duckdb")]
    public async Task Saving_to_a_path_is_refused_without_revealing_what_exists(string path)
    {
        await using var harness = await StartAsync(new ClientPolicy { ReadSharedFolders = true, AllowWrites = true });
        var remote = await harness.RemoteAsync(Ct);

        // workspace_save is not offered to remote clients at all (saved workspaces), so the
        // call is refused before the path is looked at.
        await AssertRefusedAsync(() => remote.Client.CallToolAsync("workspace_save", Args(("path", path)), cancellationToken: Ct));
        Assert.False(File.Exists(Path.Combine(_folder.Path, "copy.duckdb")));
    }

    [Fact]
    public async Task Saved_workspaces_are_not_offered_to_remote_clients()
    {
        // A saved workspace does not record its source profiles, so a remote client could
        // otherwise open data from a profile outside its allowlist.
        await using var harness = await StartAsync(new ClientPolicy { ReadSharedFolders = true, AllowWrites = true });
        var remote = await harness.RemoteAsync(Ct);

        var names = await remote.ToolNamesAsync(Ct);
        Assert.DoesNotContain("list_saved_workspaces", names);
        Assert.DoesNotContain("workspace_save", names);
        Assert.DoesNotContain("workspace_open", names);
        await AssertRefusedAsync(() => remote.Client.CallToolAsync("list_saved_workspaces", cancellationToken: Ct));
        await AssertRefusedAsync(() => remote.Client.CallToolAsync("workspace_save", Args(("name", "sales_2026")), cancellationToken: Ct));
        await AssertRefusedAsync(() => remote.Client.CallToolAsync("workspace_open", Args(("name", "sales_2026")), cancellationToken: Ct));
    }

    [Fact]
    public async Task Without_the_opt_in_the_reading_tools_are_hidden_and_opening_a_path_is_refused()
    {
        await using var harness = await StartAsync(ClientPolicy.RemoteDefault);
        var remote = await harness.RemoteAsync(Ct);

        var names = await remote.ToolNamesAsync(Ct);
        Assert.DoesNotContain("list_shared_folders", names);
        Assert.DoesNotContain("list_shared_files", names);
        Assert.DoesNotContain("workspace_import", names);

        foreach (var path in new[] { "reports/old.duckdb", "nosuch/old.duckdb" })
        {
            await AssertRefusedAsync(() => remote.Client.CallToolAsync("workspace_open", Args(("path", path)), cancellationToken: Ct));
        }
    }

    [Fact]
    public async Task With_the_opt_in_a_remote_session_reads_shared_folders()
    {
        await using var harness = await StartAsync(new ClientPolicy { ReadSharedFolders = true });
        var remote = await harness.RemoteAsync(Ct);

        var folders = Success(await remote.Client.CallToolAsync("list_shared_folders", cancellationToken: Ct));
        Assert.Equal("reports", Assert.Single(folders.GetProperty("folders").EnumerateArray()).GetProperty("name").GetString());
        Success(await remote.Client.CallToolAsync("list_shared_files", Args(("path", "reports")), cancellationToken: Ct));
        Success(await remote.Client.CallToolAsync("workspace_import", Args(("path", "reports/sales.csv"), ("table", "sales")), cancellationToken: Ct));
    }

    [Fact]
    public async Task Withdrawing_the_opt_in_refuses_the_reading_tools_at_the_next_call()
    {
        await using var harness = await StartAsync(new ClientPolicy { ReadSharedFolders = true });
        var remote = await harness.RemoteAsync(Ct);
        Success(await remote.Client.CallToolAsync("list_shared_folders", cancellationToken: Ct));

        await harness.SetPolicyAsync(ClientPolicy.RemoteDefault);

        Assert.Equal(SessionPolicy.FolderReadRefused, Error(await remote.Client.CallToolAsync("list_shared_folders", cancellationToken: Ct), "NOT_ALLOWED_FOR_CLIENT"));
        Error(await remote.Client.CallToolAsync("list_shared_files", Args(("path", "reports")), cancellationToken: Ct), "NOT_ALLOWED_FOR_CLIENT");
        Error(await remote.Client.CallToolAsync("workspace_import", Args(("path", "reports/sales.csv"), ("table", "sales")), cancellationToken: Ct), "NOT_ALLOWED_FOR_CLIENT");
        await AssertRefusedAsync(() => remote.Client.CallToolAsync("workspace_open", Args(("path", "reports/old.duckdb")), cancellationToken: Ct));
    }

    /// <summary>A hidden tool is unknown to the client's server, so the call fails as a protocol error or as NOT_ALLOWED_FOR_CLIENT.</summary>
    private static async Task AssertRefusedAsync(Func<ValueTask<ModelContextProtocol.Protocol.CallToolResult>> call)
    {
        try
        {
            var result = await call();
            Error(result, "NOT_ALLOWED_FOR_CLIENT");
        }
        catch (ModelContextProtocol.McpException)
        {
            // Unknown tool: refused before any tool code ran.
        }
    }

    [Fact]
    public async Task A_local_session_keeps_every_folder_tool()
    {
        await using var harness = await StartAsync(ClientPolicy.RemoteDefault);
        harness.Server.Workspaces.Configure = w =>
        {
            w.OnImport = (table, _, _, _, _) => Task.FromResult(Samples.Orders(2) with { Name = table });
            w.OnExport = (_, _, file, format, _) => Task.FromResult(new ExportResult(file.FullPath, format, 2, 10, 1));
        };
        var local = await harness.LocalAsync(Ct);

        Success(await local.CallToolAsync("list_shared_folders", cancellationToken: Ct));
        Success(await local.CallToolAsync("workspace_import", Args(("path", "reports/sales.csv"), ("table", "sales")), cancellationToken: Ct));
        Success(await local.CallToolAsync("workspace_export", Args(("sql", "select 1"), ("path", "reports/out.csv")), cancellationToken: Ct));
        Success(await local.CallToolAsync("workspace_save", Args(("path", "reports/copy.duckdb")), cancellationToken: Ct));
    }
}
