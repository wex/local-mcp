using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Policy;

/// <summary>
/// Profiles outside a remote client's policy are hidden from list_profiles and refused by every
/// tool exactly like a profile that does not exist. The real query pipeline and workspace loader
/// (from Core) answer the missing profile, so the comparison is against what they really say.
/// </summary>
public sealed class RemoteProfileTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<PolicyHarness> StartWithRealPipelineAsync() => PolicyHarness.StartAsync(
        [TestProfiles.Sqlite("sales", writeMode: WriteMode.Allow), TestProfiles.Sqlite("payroll", writeMode: WriteMode.Allow)],
        services =>
        {
            var core = typeof(LocalMcp.Core.Runtime.AppPaths).Assembly;
            services.AddSingleton<ISecretStore>(new InMemorySecretStore());
            services.AddSingleton(sp => (IQueryRunner)ActivatorUtilities.CreateInstance(sp, core.GetType("LocalMcp.Core.Data.QueryRunner", throwOnError: true)!));
            services.AddSingleton(sp => (IWorkspaceLoader)ActivatorUtilities.CreateInstance(sp, core.GetType("LocalMcp.Core.Workspace.Loading.WorkspaceLoader", throwOnError: true)!));
        });

    public static TheoryData<string> ProfileTools => ["db_query", "db_tables", "db_describe", "db_schema", "workspace_load"];

    private static Dictionary<string, object?> ArgsFor(string tool, string profile) => tool switch
    {
        "db_query" => Args(("profile", profile), ("sql", "select 1")),
        "db_tables" => Args(("profile", profile)),
        "db_describe" => Args(("profile", profile), ("table", "orders")),
        "db_schema" => Args(("profile", profile)),
        "workspace_load" => Args(("profile", profile), ("sql", "select 1"), ("table", "t")),
        _ => throw new ArgumentOutOfRangeException(nameof(tool)),
    };

    [Fact]
    public async Task List_profiles_shows_a_remote_client_only_its_allowed_profiles()
    {
        await using var harness = await PolicyHarness.StartAsync();
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["SALES"] });
        var local = await harness.LocalAsync(Ct);
        var remote = await harness.RemoteAsync(Ct);

        Assert.Equal(["payroll", "sales"], ProfileNames(Success(await local.CallToolAsync("list_profiles", cancellationToken: Ct))));
        Assert.Equal(["sales"], ProfileNames(Success(await remote.Client.CallToolAsync("list_profiles", cancellationToken: Ct))));
    }

    [Fact]
    public async Task The_default_policy_shows_no_profiles()
    {
        await using var harness = await PolicyHarness.StartAsync();
        var remote = await harness.RemoteAsync(Ct);

        Assert.Empty(ProfileNames(Success(await remote.Client.CallToolAsync("list_profiles", cancellationToken: Ct))));
    }

    [Theory]
    [MemberData(nameof(ProfileTools))]
    public async Task A_profile_outside_the_policy_is_refused_exactly_like_a_missing_one(string tool)
    {
        await using var harness = await StartWithRealPipelineAsync();
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"] });
        var remote = await harness.RemoteAsync(Ct);

        var hidden = Error(await remote.Client.CallToolAsync(tool, ArgsFor(tool, "payroll"), cancellationToken: Ct), "UNKNOWN_PROFILE");
        var missing = Error(await remote.Client.CallToolAsync(tool, ArgsFor(tool, "nosuch"), cancellationToken: Ct), "UNKNOWN_PROFILE");

        Assert.Equal(missing.Replace("nosuch", "X", StringComparison.Ordinal), hidden.Replace("payroll", "X", StringComparison.Ordinal));
        var entries = harness.Server.Activity.Entries.Where(e => e.Tool == tool).ToList();
        Assert.Equal(["payroll", "nosuch"], entries.Select(e => e.Profile));
        Assert.All(entries, e => Assert.Equal(ErrorCode.UnknownProfile, e.Error));
    }

    [Theory]
    [MemberData(nameof(ProfileTools))]
    public async Task An_allowed_profile_and_a_local_session_reach_the_pipeline(string tool)
    {
        await using var harness = await StartWithRealPipelineAsync();
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"] });
        var remote = await harness.RemoteAsync(Ct);
        var local = await harness.LocalAsync(Ct);

        // The real pipeline has no drivers here: getting past the profile means CONNECTION_FAILED.
        Error(await remote.Client.CallToolAsync(tool, ArgsFor(tool, "sales"), cancellationToken: Ct), "CONNECTION_FAILED");
        Error(await local.CallToolAsync(tool, ArgsFor(tool, "payroll"), cancellationToken: Ct), "CONNECTION_FAILED");
    }

    [Fact]
    public async Task Db_exec_with_writes_allowed_refuses_a_hidden_profile_like_a_missing_one_without_asking()
    {
        await using var harness = await StartWithRealPipelineAsync();
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"], AllowWrites = true });
        var remote = await harness.RemoteAsync(Ct);

        var hidden = Error(await remote.Client.CallToolAsync("db_exec", Args(("profile", "payroll"), ("sql", "delete from t")), cancellationToken: Ct), "UNKNOWN_PROFILE");
        var missing = Error(await remote.Client.CallToolAsync("db_exec", Args(("profile", "nosuch"), ("sql", "delete from t")), cancellationToken: Ct), "UNKNOWN_PROFILE");

        Assert.Equal(missing.Replace("nosuch", "X", StringComparison.Ordinal), hidden.Replace("payroll", "X", StringComparison.Ordinal));
        Assert.Empty(harness.Server.Approvals.Requests);
    }

    [Fact]
    public async Task A_script_cannot_open_or_query_a_hidden_profile_and_cannot_tell_it_from_a_missing_one()
    {
        await using var harness = await StartWithRealPipelineAsync();
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"] });
        harness.Server.Scripts.OnRun = async (request, host, ct) =>
        {
            var name = request.Args[0]!.GetValue<string>();
            var method = request.Args[1]!.GetValue<string>();
            string Outcome(LocalMcpException ex) => $"{ex.Code.ToWire()}: {ex.Message}";
            string result;
            try
            {
                result = method == "open"
                    ? await host.OpenAsync(name, ct)
                    : (await host.QueryAsync(name, "select 1", [], ct)).RowCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (LocalMcpException ex)
            {
                result = Outcome(ex);
            }

            return new ScriptResult(JsonValue.Create(result), string.Empty, false, 1);
        };
        var remote = await harness.RemoteAsync(Ct);

        async Task<string> RunAsync(string profile, string method)
        {
            var json = Success(await remote.Client.CallToolAsync(
                "run_js",
                Args(("script", "x"), ("args", JsonSerializer.SerializeToElement(new[] { profile, method }))),
                cancellationToken: Ct));
            return json.GetProperty("output").GetString()!;
        }

        foreach (var method in new[] { "open", "query" })
        {
            var hidden = await RunAsync("payroll", method);
            var missing = await RunAsync("nosuch", method);
            Assert.StartsWith("UNKNOWN_PROFILE: ", hidden, StringComparison.Ordinal);
            Assert.Equal(missing.Replace("nosuch", "X", StringComparison.Ordinal), hidden.Replace("payroll", "X", StringComparison.Ordinal));
        }

        Assert.Equal("sales", await RunAsync("SALES", "open"));
    }

    [Fact]
    public async Task List_profiles_shows_the_write_mode_and_limits_a_remote_client_actually_gets()
    {
        var profile = TestProfiles.Sqlite("sales", writeMode: WriteMode.Allow) with
        {
            QueryCeiling = new QueryLimits(500, 32 * 1024, TimeSpan.FromSeconds(30)),
        };
        await using var harness = await PolicyHarness.StartAsync([profile]);
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"], MaxRows = 100, MaxBytes = 64 * 1024, Timeout = TimeSpan.FromSeconds(20) });
        var remote = await harness.RemoteAsync(Ct);
        var local = await harness.LocalAsync(Ct);

        var seen = Single(Success(await remote.Client.CallToolAsync("list_profiles", cancellationToken: Ct)));
        Assert.Equal("never", seen.GetProperty("write_mode").GetString());
        var limits = seen.GetProperty("limits");
        Assert.Equal(100, limits.GetProperty("max_rows").GetInt32());
        Assert.Equal(32 * 1024, limits.GetProperty("max_bytes").GetInt64());
        Assert.Equal(20, limits.GetProperty("timeout_seconds").GetInt64());

        // With writes allowed, 'allow' is 'ask' for a remote client.
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"], AllowWrites = true });
        seen = Single(Success(await remote.Client.CallToolAsync("list_profiles", cancellationToken: Ct)));
        Assert.Equal("ask", seen.GetProperty("write_mode").GetString());

        var mine = Single(Success(await local.CallToolAsync("list_profiles", cancellationToken: Ct)));
        Assert.Equal("allow", mine.GetProperty("write_mode").GetString());
        Assert.Equal(500, mine.GetProperty("limits").GetProperty("max_rows").GetInt32());
        Assert.Equal(30, mine.GetProperty("limits").GetProperty("timeout_seconds").GetInt64());
    }

    private static JsonElement Single(JsonElement list) => Assert.Single(list.GetProperty("profiles").EnumerateArray());

    private static List<string> ProfileNames(JsonElement list) =>
        list.GetProperty("profiles").EnumerateArray().Select(p => p.GetProperty("name").GetString()!).ToList();
}
