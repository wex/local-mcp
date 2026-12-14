using LocalMcp.Core.Contracts;
using LocalMcp.Server.Policy;
using LocalMcp.Server.Tests.Policy;
using LocalMcp.Server.Tools.Apis;
using ModelContextProtocol.Client;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools;

/// <summary>
/// PLAN 7i: a database route given the name of an API source the session may see fails with
/// UNKNOWN_PROFILE whose message adds that it is an API; a name the session may not see (a
/// disabled API, one outside a remote client's policy) gets exactly the message of a missing
/// profile.
/// </summary>
public sealed class DbApiHintTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> DbTools => ["db_query", "db_tables", "db_describe", "db_schema", "db_exec"];

    private static Dictionary<string, object?> ArgsFor(string tool, string profile) => tool switch
    {
        "db_query" or "db_exec" => Args(("profile", profile), ("sql", "select 1")),
        "db_describe" => Args(("profile", profile), ("table", "t")),
        _ => Args(("profile", profile)),
    };

    [Theory]
    [MemberData(nameof(DbTools))]
    public async Task A_visible_api_name_gets_the_hint_locally(string tool)
    {
        await using var harness = await HintHarness.StartAsync();
        var client = await harness.ConnectAsync(remote: false);

        var message = Error(await client.CallToolAsync(tool, ArgsFor(tool, "crm"), cancellationToken: Ct), "UNKNOWN_PROFILE");
        var missing = Error(await client.CallToolAsync(tool, ArgsFor(tool, "nope"), cancellationToken: Ct), "UNKNOWN_PROFILE");

        Assert.Equal($"{missing.Replace("'nope'", "'crm'", StringComparison.Ordinal)} {ApiAccess.ApiHint("crm")}", message);
        Assert.Contains("list_apis", message, StringComparison.Ordinal);
        Assert.Contains("api_get", message, StringComparison.Ordinal);
        Assert.Contains("graphql", message, StringComparison.Ordinal);
        Assert.Empty(harness.Server.Approvals.Requests);
    }

    [Theory]
    [MemberData(nameof(DbTools))]
    public async Task A_disabled_api_gets_the_plain_message(string tool)
    {
        await using var harness = await HintHarness.StartAsync();
        var client = await harness.ConnectAsync(remote: false);

        await HintHarness.AssertPlainAsync(client, tool, "off");
    }

    [Theory]
    [MemberData(nameof(DbTools))]
    public async Task A_remote_client_gets_the_hint_only_for_an_allowed_api(string tool)
    {
        await using var harness = await HintHarness.StartAsync();
        await harness.Policy.SetPolicyAsync(new ClientPolicy { AllowedApis = ["crm"], AllowWrites = true });
        var client = await harness.ConnectAsync(remote: true);

        var message = Error(await client.CallToolAsync(tool, ArgsFor(tool, "crm"), cancellationToken: Ct), "UNKNOWN_PROFILE");
        Assert.EndsWith(ApiAccess.ApiHint("crm"), message, StringComparison.Ordinal);

        // 'billing' exists and is enabled, but this client may not see it.
        await HintHarness.AssertPlainAsync(client, tool, "billing");
    }

    [Fact]
    public async Task A_remote_client_without_the_api_on_its_policy_gets_the_plain_message()
    {
        await using var harness = await HintHarness.StartAsync();
        await harness.Policy.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"] });
        var client = await harness.ConnectAsync(remote: true);

        await HintHarness.AssertPlainAsync(client, "db_query", "crm");
    }

    [Fact]
    public async Task Workspace_load_gets_the_hint_with_the_same_code()
    {
        await using var harness = await HintHarness.StartAsync();
        harness.Server.Loader.OnLoad = (_, request, _) => throw new LocalMcpException(ErrorCode.UnknownProfile, SessionPolicy.UnknownProfileMessage(request.Profile));
        var client = await harness.ConnectAsync(remote: false);

        var message = Error(await client.CallToolAsync("workspace_load", Args(("profile", "crm"), ("sql", "select 1"), ("table", "t")), cancellationToken: Ct), "UNKNOWN_PROFILE");
        Assert.Equal($"{SessionPolicy.UnknownProfileMessage("crm")} {ApiAccess.ApiHint("crm")}", message);

        var hidden = Error(await client.CallToolAsync("workspace_load", Args(("profile", "off"), ("sql", "select 1"), ("table", "t")), cancellationToken: Ct), "UNKNOWN_PROFILE");
        Assert.Equal(SessionPolicy.UnknownProfileMessage("off"), hidden);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_scripts_open_and_database_calls_get_the_hint(bool remote)
    {
        await using var harness = await HintHarness.StartAsync();
        await harness.Policy.SetPolicyAsync(new ClientPolicy { AllowedApis = ["crm"] });
        var messages = new List<(ErrorCode Code, string Message)>();
        harness.Server.Scripts.OnRun = async (_, host, ct) =>
        {
            foreach (var call in new Func<Task>[]
            {
                () => host.OpenAsync("crm", ct),
                () => host.QueryAsync("crm", "select 1", [], ct),
                () => host.TablesAsync("crm", null, ct),
                () => host.OpenAsync("off", ct),
            })
            {
                try
                {
                    await call();
                }
                catch (LocalMcpException ex)
                {
                    messages.Add((ex.Code, ex.Message));
                }
            }

            return new ScriptResult(null, string.Empty, false, 1);
        };
        var client = await harness.ConnectAsync(remote);

        Success(await client.CallToolAsync("run_js", Args(("script", "open('crm')")), cancellationToken: Ct));

        Assert.Equal(4, messages.Count);
        Assert.All(messages, m => Assert.Equal(ErrorCode.UnknownProfile, m.Code));
        Assert.All(messages.Take(3), m => Assert.EndsWith(ApiAccess.ApiHint("crm"), m.Message, StringComparison.Ordinal));
        Assert.DoesNotContain("is an API", messages[3].Message, StringComparison.Ordinal);
    }

    /// <summary>A server with the profile 'sales' and the APIs 'crm' (enabled), 'billing' (enabled) and 'off' (disabled).</summary>
    private sealed class HintHarness : IAsyncDisposable
    {
        private HintHarness(PolicyHarness policy)
        {
            Policy = policy;
        }

        public PolicyHarness Policy { get; }

        public TestServer Server => Policy.Server;

        public static async Task<HintHarness> StartAsync()
        {
            var policy = await PolicyHarness.StartAsync([LocalMcp.Testing.TestProfiles.Sqlite("sales", writeMode: WriteMode.Ask)]);
            var runner = policy.Server.Runner;
            runner.OnQuery = (request, _) => throw Unknown(request.Profile);
            runner.OnListTables = (profile, _, _) => throw Unknown(profile);
            runner.OnDescribe = (profile, _, _) => throw Unknown(profile);
            runner.OnSchema = (profile, _, _, _) => throw Unknown(profile);
            foreach (var (name, enabled) in new[] { ("crm", true), ("billing", true), ("off", false) })
            {
                await policy.Server.Apis.SaveAsync(new ApiSource { Name = name, Kind = ApiKind.Rest, BaseUrl = $"https://{name}.example.com/api", EnabledForAgents = enabled }, Ct);
            }

            return new HintHarness(policy);
        }

        public async Task<McpClient> ConnectAsync(bool remote) =>
            remote ? (await Policy.RemoteAsync(Ct)).Client : await Policy.LocalAsync(Ct);

        /// <summary>Asserts <paramref name="name"/> fails exactly as a name nothing has.</summary>
        public static async Task AssertPlainAsync(McpClient client, string tool, string name)
        {
            var hidden = Error(await client.CallToolAsync(tool, ArgsFor(tool, name), cancellationToken: Ct), "UNKNOWN_PROFILE");
            var missing = Error(await client.CallToolAsync(tool, ArgsFor(tool, "nope"), cancellationToken: Ct), "UNKNOWN_PROFILE");
            Assert.Equal(missing.Replace("'nope'", $"'{name}'", StringComparison.Ordinal), hidden);
            Assert.DoesNotContain("API", hidden, StringComparison.Ordinal);
        }

        public ValueTask DisposeAsync() => Policy.DisposeAsync();

        private static LocalMcpException Unknown(string profile) => new(ErrorCode.UnknownProfile, SessionPolicy.UnknownProfileMessage(profile));
    }
}
