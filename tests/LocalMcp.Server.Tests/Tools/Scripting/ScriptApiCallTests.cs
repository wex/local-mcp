using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Approval;
using LocalMcp.Server.Tests.Tools.Apis;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Scripting;

/// <summary>
/// A script's <c>api.get</c>, <c>api.request</c> and <c>api.graphql</c> (PLAN 7g) through the session
/// script host: the same checks, approvals and activity entries as the API tools. The script runner
/// is the fake one, which calls the host the way the worker's host calls arrive.
/// </summary>
public sealed class ScriptApiCallTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Runs <paramref name="call"/> as the script and returns its outcome: the response status, or "CODE: message".</summary>
    private static void Script(TestServer server, Func<IScriptHost, CancellationToken, Task<ApiResponse>> call) =>
        server.Scripts.OnRun = async (_, host, ct) =>
        {
            string outcome;
            try
            {
                var response = await call(host, ct);
                outcome = response.Status.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (LocalMcpException ex)
            {
                outcome = $"{ex.Code.ToWire()}: {ex.Message}";
            }

            return new ScriptResult(JsonValue.Create(outcome), string.Empty, false, 1);
        };

    private static async Task<string> RunAsync(ModelContextProtocol.Client.McpClient client, string tool = "run_js") =>
        Success(await client.CallToolAsync(tool, Args(("script", "api.*(...)")), cancellationToken: Ct)).GetProperty("output").GetString()!;

    [Fact]
    public async Task A_scripts_read_is_logged_as_run_js_api_get_with_the_redacted_url_and_status()
    {
        await using var harness = await ApiHarness.StartAsync();
        Script(harness.Server, (host, ct) => host.ApiGetAsync("shop", new ApiRequest("GET", "v1/orders") { Query = [new("status", "open")] }, ct));
        var client = await harness.LocalAsync(Ct);

        Assert.Equal("200", await RunAsync(client));

        var entry = harness.Server.Activity.Entries.Single(e => e.Tool == "run_js/api_get");
        Assert.Equal("shop", entry.Profile);
        Assert.Equal($"GET {harness.Http.Base}/api/v1/orders?status=open&api_key=[redacted]", entry.Statement);
        Assert.Equal(200, entry.HttpStatus);
        Assert.Null(entry.Error);
    }

    [Fact]
    public async Task A_scripts_approved_write_is_sent_and_a_denied_one_is_not()
    {
        await using var harness = await ApiHarness.StartAsync(shopWrites: WriteMode.Ask);
        Script(harness.Server, (host, ct) => host.ApiRequestAsync("shop", new ApiRequest("POST", "v1/orders") { Body = new ApiBody { Json = new JsonObject { ["item"] = "pen" } } }, ct));
        var client = await harness.LocalAsync(Ct);

        Assert.Equal("201", await RunAsync(client));
        var prompt = Assert.Single(harness.Server.Approvals.Requests);
        Assert.Equal(ApprovalKind.Http, prompt.Kind);
        Assert.Equal("run_js", prompt.Tool);
        Assert.Equal($"POST {harness.Http.Base}/api/v1/orders?api_key=[redacted]", prompt.Statement);
        Assert.Equal("""{"item":"pen"}""", prompt.ParametersJson);
        var approved = harness.Server.Activity.Entries.Single(e => e.Tool == "run_js/api_request");
        Assert.Equal(201, approved.HttpStatus);
        Assert.Equal("""{"item":"pen"}""", approved.ParametersJson);

        harness.Server.Approvals.Decision = ApprovalDecision.Deny;
        Assert.Equal("APPROVAL_DENIED: The user denied this request; it was not sent.", await RunAsync(client));
        Assert.Single(harness.Http.Requests);
        var denied = harness.Server.Activity.Entries.Where(e => e.Tool == "run_js/api_request").Last();
        Assert.Equal((ErrorCode?)ErrorCode.ApprovalDenied, denied.Error);
        Assert.Null(denied.HttpStatus);
    }

    [Fact]
    public async Task A_saved_scripts_writes_are_named_in_the_prompt_and_a_get_cannot_write()
    {
        await using var harness = await ApiHarness.StartAsync(graphWrites: WriteMode.Ask);
        await harness.Server.Library.SaveAsync(new SavedScript { Name = "add-order", Source = "api.graphql(...)", EnabledForAgents = true }, Ct);
        Script(harness.Server, (host, ct) => host.ApiGraphQlAsync("graph", new GraphQlRequest("mutation { addOrder(item: \"pen\") { id } }"), ct));
        var client = await harness.LocalAsync(Ct);

        Assert.Equal("200", Success(await client.CallToolAsync("run_saved_script", Args(("name", "add-order")), cancellationToken: Ct)).GetProperty("output").GetString());
        var prompt = Assert.Single(harness.Server.Approvals.Requests);
        Assert.Equal(ApprovalKind.GraphQl, prompt.Kind);
        Assert.Equal("run_saved_script: add-order", prompt.Tool);
        Assert.Equal("run_saved_script/graphql", harness.Server.Activity.Entries.Single(e => e.Tool.StartsWith("run_saved_script/", StringComparison.Ordinal)).Tool);

        Script(harness.Server, (host, ct) => host.ApiGetAsync("shop", new ApiRequest("POST", "v1/orders"), ct));
        Assert.StartsWith("USAGE: ", await RunAsync(client), StringComparison.Ordinal);
        Assert.Single(harness.Http.Requests);
    }

    [Fact]
    public async Task A_remote_scripts_unanswered_api_write_is_denied_in_the_short_window()
    {
        var approvals = new ManualApprovalService();
        await using var harness = await ApiHarness.StartAsync(shopWrites: WriteMode.Allow, configure: s => s.AddSingleton<IApprovalService>(approvals));
        await harness.SetPolicyAsync(new ClientPolicy { AllowedApis = ["shop"], AllowWrites = true });
        Script(harness.Server, (host, ct) => host.ApiRequestAsync("shop", new ApiRequest("DELETE", "v1/orders/1"), ct));
        var remote = await harness.RemoteAsync(Ct);

        var call = remote.Client.CallToolAsync("run_js", Args(("script", "api.request(...)")), cancellationToken: Ct).AsTask();
        await WaitUntilAsync(() => approvals.Open.Count == 1, Ct);
        var prompt = approvals.Open.Single();
        Assert.False(prompt.Request.RunsOnRetry);
        Assert.Equal(harness.Server.Time.GetUtcNow() + TimeSpan.FromSeconds(20), prompt.Request.Deadline);

        harness.Server.Time.Advance(TimeSpan.FromSeconds(20));
        var output = Success(await call).GetProperty("output").GetString();
        Assert.StartsWith("APPROVAL_TIMEOUT: The user did not answer the approval prompt within 20 seconds", output, StringComparison.Ordinal);
        Assert.Contains("use api_request", output, StringComparison.Ordinal);
        Assert.True(prompt.WasCancelled);
        Assert.Empty(harness.Http.Requests);
    }

    [Fact]
    public async Task A_remote_scripts_api_calls_follow_the_policy()
    {
        await using var harness = await ApiHarness.StartAsync(shopWrites: WriteMode.Allow);
        await harness.SetPolicyAsync(new ClientPolicy { AllowedApis = ["shop"] });
        var remote = await harness.RemoteAsync(Ct);

        Script(harness.Server, (host, ct) => host.ApiGetAsync("graph", new ApiRequest("GET", "x"), ct));
        Assert.StartsWith("UNKNOWN_API: ", Success(await remote.Client.CallToolAsync("run_js", Args(("script", "x")), cancellationToken: Ct)).GetProperty("output").GetString(), StringComparison.Ordinal);

        Script(harness.Server, (host, ct) => host.ApiRequestAsync("shop", new ApiRequest("POST", "v1/orders"), ct));
        Assert.StartsWith("NOT_ALLOWED_FOR_CLIENT: ", Success(await remote.Client.CallToolAsync("run_js", Args(("script", "x")), cancellationToken: Ct)).GetProperty("output").GetString(), StringComparison.Ordinal);
        Assert.Empty(harness.Http.Requests);
    }

    [Fact]
    public async Task A_truncated_response_adds_a_warning_to_the_run()
    {
        await using var harness = await ApiHarness.StartAsync();
        await harness.Apis.SaveAsync(harness.Shop with { ResponseCeiling = new ApiLimits(100, TimeSpan.FromSeconds(10)) }, Ct);
        Script(harness.Server, (host, ct) => host.ApiGetAsync("shop", new ApiRequest("GET", "v1/big"), ct));
        var client = await harness.LocalAsync(Ct);

        var result = Success(await client.CallToolAsync("run_js", Args(("script", "x")), cancellationToken: Ct));
        Assert.Contains("API response", result.GetProperty("warning").GetString(), StringComparison.Ordinal);
    }
}
