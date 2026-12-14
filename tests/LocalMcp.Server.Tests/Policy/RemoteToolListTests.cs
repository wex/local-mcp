using LocalMcp.Core.Contracts;
using LocalMcp.Server.Policy;
using LocalMcp.Server.Sessions;
using LocalMcp.Server.Tools;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LocalMcp.Server.Tests.Policy;

public sealed class RemoteToolListTests
{
    private static readonly string[] AllTools =
    [
        "api_describe", "api_get", "api_request", "db_describe", "db_exec", "db_query", "db_schema", "db_tables", "graphql", "list_apis", "list_profiles", "list_saved_scripts", "list_saved_workspaces",
        "list_shared_files", "list_shared_folders", "run_js", "run_saved_script", "workspace_export", "workspace_import", "workspace_load",
        "workspace_open", "workspace_query", "workspace_save", "workspace_tables",
    ];

    private static readonly string[] RemoteDefaultTools =
    [
        "db_describe", "db_query", "db_schema", "db_tables", "list_profiles", "list_saved_scripts", "list_saved_workspaces",
        "run_js", "run_saved_script", "workspace_load", "workspace_open", "workspace_query", "workspace_save", "workspace_tables",
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Local_sessions_see_every_tool_whatever_the_stored_policies_say()
    {
        await using var harness = await PolicyHarness.StartAsync();
        await harness.SetPolicyAsync(ClientPolicy.RemoteDefault);
        var client = await harness.LocalAsync(Ct);

        var names = (await client.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name).Order(StringComparer.Ordinal);

        Assert.Equal(AllTools, names);
    }

    [Fact]
    public async Task Local_http_sessions_with_a_principal_are_not_restricted()
    {
        await using var harness = await PolicyHarness.StartAsync();
        await using var http = await RemoteSession.ConnectAsync(
            harness.Server, new SessionIdentity("vscode", ClientOrigin.Http, PolicyHarness.Principal), Ct);

        Assert.Equal(AllTools, await http.ToolNamesAsync(Ct));
    }

    [Fact]
    public async Task A_remote_session_with_the_default_policy_gets_no_writes_and_no_shared_folders()
    {
        await using var harness = await PolicyHarness.StartAsync();
        var remote = await harness.RemoteAsync(Ct);

        Assert.Equal(RemoteDefaultTools, await remote.ToolNamesAsync(Ct));
    }

    [Fact]
    public async Task Reading_shared_folders_adds_the_reading_tools_but_never_export()
    {
        await using var harness = await PolicyHarness.StartAsync();
        await harness.SetPolicyAsync(new ClientPolicy { ReadSharedFolders = true });
        var remote = await harness.RemoteAsync(Ct);

        var names = await remote.ToolNamesAsync(Ct);

        Assert.Equal(RemoteDefaultTools.Concat(["list_shared_files", "list_shared_folders", "workspace_import"]).Order(StringComparer.Ordinal), names);
        Assert.DoesNotContain("workspace_export", names);
        Assert.DoesNotContain("db_exec", names);
    }

    [Fact]
    public async Task Allowing_writes_shows_db_exec_and_still_not_export()
    {
        await using var harness = await PolicyHarness.StartAsync();
        await harness.SetPolicyAsync(new ClientPolicy { AllowWrites = true, ReadSharedFolders = true, AllowedApis = ["shop"] });
        await harness.Server.Apis.SaveAsync(new ApiSource { Name = "shop", Kind = ApiKind.Rest, BaseUrl = "https://shop.example.com/api" }, Ct);
        var remote = await harness.RemoteAsync(Ct);

        var names = await remote.ToolNamesAsync(Ct);

        Assert.Contains("db_exec", names);
        Assert.Contains("api_request", names);
        Assert.DoesNotContain("workspace_export", names);
        // Everything but workspace_export.
        Assert.Equal(AllTools.Length - 1, names.Count);
    }

    [Fact]
    public async Task A_hidden_tool_cannot_be_called_at_all()
    {
        await using var harness = await PolicyHarness.StartAsync([TestProfiles.Sqlite("sales", writeMode: WriteMode.Allow)]);
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"] });
        harness.Server.Runner.OnExec = (_, _) => Task.FromResult(new ExecResult(1, 1));
        var remote = await harness.RemoteAsync(Ct);

        var refused = false;
        try
        {
            var result = await remote.Client.CallToolAsync("db_exec", ToolResultAssert.Args(("profile", "sales"), ("sql", "delete from t")), cancellationToken: Ct);
            refused = result.IsError == true;
        }
        catch (ModelContextProtocol.McpException)
        {
            refused = true;
        }

        Assert.True(refused);
        Assert.Empty(harness.Server.Runner.Requests);
    }

    [Fact]
    public void Every_catalog_tool_has_a_remote_rule_and_every_rule_a_tool()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var catalog = new ToolCatalog(services);

        Assert.Equal(catalog.Names.Order(StringComparer.Ordinal), RemoteToolRules.KnownTools.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_tool_without_a_rule_is_never_available_remotely()
    {
        var everything = SessionPolicy.ForRemote(new ClientPolicy { AllowWrites = true, ReadSharedFolders = true, AllowedProfiles = ["sales"] });

        Assert.Equal(RemoteToolRule.Never, RemoteToolRules.For("future_tool"));
        Assert.False(everything.AllowsTool("future_tool"));
        Assert.Equal(ErrorCode.NotAllowedForClient, everything.Refusal("future_tool")!.Code);
        Assert.True(SessionPolicy.Unrestricted.AllowsTool("future_tool"));
        Assert.Null(SessionPolicy.Unrestricted.Refusal("workspace_export"));
    }

    [Fact]
    public void A_remote_session_fails_closed_without_a_principal_a_store_or_a_working_store()
    {
        var withoutStore = new ClientPolicies([], NullLogger<ClientPolicies>.Instance);
        var throwing = new ClientPolicies([new ThrowingStore()], NullLogger<ClientPolicies>.Instance);
        var store = new InMemoryClientPolicyStore();
        var working = new ClientPolicies([store], NullLogger<ClientPolicies>.Instance);
        _ = store.SaveAsync(PolicyHarness.Principal, new ClientPolicy { AllowedProfiles = ["sales"], ReadSharedFolders = true }, Ct);

        Assert.Same(ClientPolicy.RemoteDefault, withoutStore.For(new SessionIdentity("x", ClientOrigin.Remote, PolicyHarness.Principal)).Remote);
        Assert.Same(ClientPolicy.RemoteDefault, throwing.For(new SessionIdentity("x", ClientOrigin.Remote, PolicyHarness.Principal)).Remote);
        Assert.Same(ClientPolicy.RemoteDefault, working.For(new SessionIdentity("x", ClientOrigin.Remote, null)).Remote);
        Assert.True(working.For(new SessionIdentity("x", ClientOrigin.Remote, PolicyHarness.Principal)).AllowsProfile("SALES"));
        Assert.False(working.For(new SessionIdentity("x", ClientOrigin.Pipe, null)).IsRemote);
        Assert.False(working.For(new SessionIdentity("x", ClientOrigin.Http, PolicyHarness.Principal)).IsRemote);
    }

    private sealed class ThrowingStore : IClientPolicyStore
    {
        public string? Problem => "The test store always throws.";

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public ClientPolicy Get(Guid principalId) => throw new InvalidOperationException("broken");

        public Task SaveAsync(Guid principalId, ClientPolicy policy, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RemoveAsync(Guid principalId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
