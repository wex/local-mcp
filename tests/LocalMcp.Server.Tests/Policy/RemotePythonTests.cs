using LocalMcp.Core.Contracts;
using LocalMcp.Server.Policy;
using LocalMcp.Server.Sessions;
using LocalMcp.Server.Tests.Tools.Python;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Policy;

/// <summary>
/// Python is for local clients only (PLAN 7h): a remote session never sees <c>run_python</c> nor a
/// saved Python script, whatever its policy allows, and a local HTTP session does.
/// </summary>
public sealed class RemotePythonTests
{
    private static readonly ClientPolicy Everything = new()
    {
        AllowedProfiles = ["sales", "payroll"],
        AllowedApis = ["shop"],
        AllowWrites = true,
        ReadSharedFolders = true,
        Timeout = null,
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(PolicyHarness Harness, FakePythonRuntime Runtime)> StartAsync()
    {
        var runtime = new FakePythonRuntime();
        var settings = new InMemoryPythonSettings(new PythonSettings { Enabled = true });
        var harness = await PolicyHarness.StartAsync(configure: services =>
        {
            services.AddSingleton<IPythonSettings>(settings);
            services.AddSingleton<IPythonRuntime>(runtime);
        });
        await harness.SetPolicyAsync(Everything);
        await harness.Server.Library.SaveAsync(new SavedScript { Name = "py-report", Language = ScriptLanguage.Python, Source = "print(1)", RunWithoutAsking = true }, Ct);
        await harness.Server.Library.SaveAsync(new SavedScript { Name = "js-report", Source = "output(1)" }, Ct);
        return (harness, runtime);
    }

    [Fact]
    public void No_remote_rule_allows_run_python()
    {
        Assert.Equal(RemoteToolRule.Never, RemoteToolRules.For("run_python"));
        Assert.Contains("run_python", RemoteToolRules.LocalOnlyTools);
        Assert.False(SessionPolicy.ForRemote(Everything).AllowsTool("run_python"));
        Assert.True(SessionPolicy.Unrestricted.AllowsTool("run_python"));
    }

    [Fact]
    public async Task A_remote_session_with_every_permission_never_sees_or_runs_Python()
    {
        var (harness, runtime) = await StartAsync();
        await using var _ = harness;
        var remote = await harness.RemoteAsync(Ct);

        var tools = await remote.Client.ListToolsAsync(cancellationToken: Ct);
        Assert.DoesNotContain(tools, t => t.Name == "run_python");
        Assert.Contains(tools, t => t.Name == "run_saved_script");
        Assert.DoesNotContain("run_python", remote.Client.ServerInstructions, StringComparison.Ordinal);

        // Not in its list, so the SDK does not know the tool for this session at all.
        await Assert.ThrowsAsync<McpProtocolException>(() => remote.Client.CallToolAsync("run_python", Args(("source", "print(1)")), cancellationToken: Ct).AsTask());

        var listed = Success(await remote.Client.CallToolAsync("list_saved_scripts", cancellationToken: Ct));
        Assert.Equal(["js-report"], listed.GetProperty("scripts").EnumerateArray().Select(s => s.GetProperty("name").GetString()));

        var message = Error(await remote.Client.CallToolAsync("run_saved_script", Args(("name", "py-report")), cancellationToken: Ct), "USAGE");
        Assert.Contains("no saved script named 'py-report'", message, StringComparison.Ordinal);

        Assert.Empty(runtime.Runs);
        Assert.Empty(harness.Server.Approvals.Requests);
    }

    [Fact]
    public async Task A_local_session_on_the_same_server_sees_both()
    {
        var (harness, runtime) = await StartAsync();
        await using var _ = harness;
        var local = await harness.LocalAsync(Ct);

        Assert.Contains(await local.ListToolsAsync(cancellationToken: Ct), t => t.Name == "run_python");
        var listed = Success(await local.CallToolAsync("list_saved_scripts", cancellationToken: Ct));
        Assert.Equal(["js-report", "py-report"], listed.GetProperty("scripts").EnumerateArray().Select(s => s.GetProperty("name").GetString()));
        Success(await local.CallToolAsync("run_saved_script", Args(("name", "py-report")), cancellationToken: Ct));
        Assert.Single(runtime.Runs);
    }

    [Fact]
    public async Task A_local_HTTP_session_gets_run_python()
    {
        var (harness, runtime) = await StartAsync();
        await using var _ = harness;
        await using var http = await RemoteSession.ConnectAsync(harness.Server, new SessionIdentity("local-http", ClientOrigin.Http, Guid.NewGuid()), Ct);

        Assert.Contains(await http.Client.ListToolsAsync(cancellationToken: Ct), t => t.Name == "run_python");
        Success(await http.Client.CallToolAsync("run_python", Args(("source", "print(1)")), cancellationToken: Ct));

        Assert.Equal(ClientOrigin.Http, Assert.Single(harness.Server.Approvals.Requests).Origin);
        Assert.Single(runtime.Runs);
    }

    [Fact]
    public async Task The_visibility_rule_hides_run_python_from_remote_identities_only()
    {
        var (harness, _) = await StartAsync();
        await using var _ = harness;
        var visibility = harness.Server.Services.GetServices<IToolVisibility>().ToList();

        bool Visible(ClientOrigin origin) => visibility.All(v => v.IsVisible(new SessionIdentity("c", origin, origin == ClientOrigin.Pipe ? null : PolicyHarness.Principal), "run_python"));

        Assert.True(Visible(ClientOrigin.Pipe));
        Assert.True(Visible(ClientOrigin.Http));
        Assert.False(Visible(ClientOrigin.Remote));
    }
}
