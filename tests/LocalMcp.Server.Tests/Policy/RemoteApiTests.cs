using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Approval;
using LocalMcp.Server.Tests.Tools.Apis;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Policy;

/// <summary>Remote clients and API sources (PLAN 7g, SPEC 7.4): allowed APIs, writes, caps, and the wait-then-retry of API writes.</summary>
public sealed class RemoteApiTests
{
    private static readonly string[] ApiTools = ["api_describe", "api_get", "api_request", "graphql", "list_apis"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static Dictionary<string, object?> Post(string item = "pen") =>
        Args(("api", "shop"), ("method", "POST"), ("path", "v1/orders"), ("body", Json($$"""{"item": "{{item}}"}""")));

    [Fact]
    public async Task Api_tools_are_offered_only_once_the_policy_allows_an_api_and_api_request_only_with_writes()
    {
        await using var harness = await ApiHarness.StartAsync();

        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"], AllowWrites = true });
        var none = await harness.RemoteAsync(Ct);
        Assert.Empty((await none.ToolNamesAsync(Ct)).Intersect(ApiTools));
        Assert.DoesNotContain("list_apis", none.Client.ServerInstructions, StringComparison.Ordinal);

        await harness.SetPolicyAsync(new ClientPolicy { AllowedApis = ["shop"] });
        var reads = await harness.RemoteAsync(Ct);
        Assert.Equal(["api_describe", "api_get", "graphql", "list_apis"], (await reads.ToolNamesAsync(Ct)).Intersect(ApiTools));
        Assert.Contains("list_apis", reads.Client.ServerInstructions, StringComparison.Ordinal);

        await harness.SetPolicyAsync(new ClientPolicy { AllowedApis = ["shop"], AllowWrites = true });
        var writes = await harness.RemoteAsync(Ct);
        Assert.Equal(ApiTools, (await writes.ToolNamesAsync(Ct)).Intersect(ApiTools));

        // A policy that changes after the tool list was built applies at the next call.
        await harness.SetPolicyAsync(new ClientPolicy { AllowedApis = ["shop"] });
        var refused = Error(await writes.Client.CallToolAsync("api_request", Post(), cancellationToken: Ct), "NOT_ALLOWED_FOR_CLIENT");
        Assert.Contains("may not change data", refused, StringComparison.Ordinal);
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"], AllowWrites = true });
        var noApis = Error(await writes.Client.CallToolAsync("api_get", Args(("api", "shop"), ("path", "v1/orders")), cancellationToken: Ct), "NOT_ALLOWED_FOR_CLIENT");
        Assert.Contains("not allowed to use any of the user's APIs", noApis, StringComparison.Ordinal);
        Assert.Empty(harness.Http.Requests);
    }

    [Fact]
    public async Task A_remote_client_sees_and_uses_only_allowed_apis_and_a_hidden_one_reads_as_missing()
    {
        await using var harness = await ApiHarness.StartAsync(graphWrites: WriteMode.Allow);
        await harness.SetPolicyAsync(new ClientPolicy { AllowedApis = ["SHOP"] });
        var remote = await harness.RemoteAsync(Ct);

        var listed = Success(await remote.Client.CallToolAsync("list_apis", Args(), cancellationToken: Ct)).GetProperty("apis");
        Assert.Equal("shop", Assert.Single(listed.EnumerateArray()).GetProperty("name").GetString());

        Success(await remote.Client.CallToolAsync("api_get", Args(("api", "shop"), ("path", "v1/orders")), cancellationToken: Ct));
        var hidden = Error(await remote.Client.CallToolAsync("graphql", Args(("api", "graph"), ("query", "{ orders { id } }")), cancellationToken: Ct), "UNKNOWN_API");
        var missing = Error(await remote.Client.CallToolAsync("graphql", Args(("api", "nope"), ("query", "{ orders { id } }")), cancellationToken: Ct), "UNKNOWN_API");
        Assert.Equal(missing.Replace("'nope'", "'graph'", StringComparison.Ordinal), hidden);

        // A profile the client may not see is not hinted at either.
        Error(await remote.Client.CallToolAsync("api_get", Args(("api", "sales"), ("path", "v1/orders")), cancellationToken: Ct), "UNKNOWN_API");
        Assert.Single(harness.Http.Requests);
    }

    [Fact]
    public async Task The_clients_caps_lower_the_api_limits()
    {
        await using var harness = await ApiHarness.StartAsync();
        await harness.SetPolicyAsync(new ClientPolicy { AllowedApis = ["shop"], MaxBytes = 200, Timeout = TimeSpan.FromSeconds(10) });
        var remote = await harness.RemoteAsync(Ct);

        var limits = Success(await remote.Client.CallToolAsync("list_apis", Args(), cancellationToken: Ct)).GetProperty("apis")[0].GetProperty("limits");
        Assert.Equal(200, limits.GetProperty("max_bytes").GetInt64());
        Assert.Equal(10, limits.GetProperty("timeout_seconds").GetInt64());
        Assert.Equal("never", Success(await remote.Client.CallToolAsync("list_apis", Args(), cancellationToken: Ct)).GetProperty("apis")[0].GetProperty("write_mode").GetString());

        var result = Success(await remote.Client.CallToolAsync("api_get", Args(("api", "shop"), ("path", "v1/big")), cancellationToken: Ct));
        Assert.True(result.GetProperty("truncated").GetBoolean());
        Assert.Equal(200, result.GetProperty("text").GetString()!.Length);
    }

    [Fact]
    public async Task A_graphql_mutation_needs_writes_but_a_query_does_not()
    {
        await using var harness = await ApiHarness.StartAsync(graphWrites: WriteMode.Allow);
        await harness.SetPolicyAsync(new ClientPolicy { AllowedApis = ["graph"] });
        var remote = await harness.RemoteAsync(Ct);

        Success(await remote.Client.CallToolAsync("graphql", Args(("api", "graph"), ("query", "{ orders { id } }")), cancellationToken: Ct));
        Error(await remote.Client.CallToolAsync("graphql", Args(("api", "graph"), ("query", "mutation { addOrder(item: \"pen\") { id } }")), cancellationToken: Ct), "NOT_ALLOWED_FOR_CLIENT");
        Assert.Single(harness.Http.Requests);
        Assert.Empty(harness.Server.Approvals.Requests);
    }

    [Fact]
    public async Task Api_request_waits_then_is_pending_and_an_identical_retry_from_another_session_is_sent_once()
    {
        var approvals = new ManualApprovalService();
        await using var harness = await ApiHarness.StartAsync(shopWrites: WriteMode.Allow, configure: s => s.AddSingleton<IApprovalService>(approvals));
        await harness.SetPolicyAsync(new ClientPolicy { AllowedApis = ["shop"], AllowWrites = true });
        var pending = harness.Server.Services.GetRequiredService<PendingWriteApprovals>();
        var first = await harness.RemoteAsync(Ct);

        // 'allow' asks for a remote client.
        var call = first.Client.CallToolAsync("api_request", Post(), cancellationToken: Ct).AsTask();
        await WaitUntilAsync(() => pending.Waiting == 1 && approvals.Open.Count == 1, Ct);
        var prompt = Assert.Single(approvals.Open);
        Assert.Equal(ApprovalKind.Http, prompt.Request.Kind);
        Assert.Equal(ClientOrigin.Remote, prompt.Request.Origin);
        Assert.True(prompt.Request.RunsOnRetry);
        Assert.Equal($"POST {harness.Http.Base}/api/v1/orders?api_key=[redacted]", prompt.Request.Statement);
        Assert.Equal("""{"item":"pen"}""", prompt.Request.ParametersJson);

        harness.Server.Time.Advance(TimeSpan.FromSeconds(20));
        var message = Error(await call, "APPROVAL_PENDING");
        Assert.Contains("call api_request again with exactly the same api, method, path, query, headers and body", message, StringComparison.Ordinal);
        Assert.Empty(harness.Http.Requests);

        prompt.Allow();
        await WaitUntilAsync(() => pending.OpenPrompts == 0, Ct);

        // The approval belongs to the client, not the MCP session; key order and spacing of the body do not matter.
        var second = await harness.RemoteAsync(Ct);
        var result = Success(await second.Client.CallToolAsync("api_request", Post(), cancellationToken: Ct));
        Assert.Equal(201, result.GetProperty("status").GetInt32());
        Assert.Single(harness.Http.Requests);
        Assert.Single(approvals.Prompts);

        var entries = harness.Server.Activity.Entries.Where(e => e.Tool == "api_request").ToList();
        Assert.Equal((ErrorCode?)ErrorCode.ApprovalPending, entries[0].Error);
        Assert.Null(entries[0].HttpStatus);
        Assert.Null(entries[1].Error);
        Assert.Equal(RemoteApprovalNotes.ApprovedOnRetry, entries[1].Message);
        Assert.Equal(201, entries[1].HttpStatus);

        // The approval was used: the same call asks again.
        var again = second.Client.CallToolAsync("api_request", Post(), cancellationToken: Ct).AsTask();
        await WaitUntilAsync(() => approvals.Open.Count == 1, Ct);
        Assert.Equal(2, approvals.Prompts.Count);
        harness.Server.Time.Advance(TimeSpan.FromSeconds(20));
        Error(await again, "APPROVAL_PENDING");
        Assert.Single(harness.Http.Requests);
    }

    [Fact]
    public async Task A_retry_with_a_different_body_or_header_is_a_new_prompt_and_the_approved_one_stays()
    {
        var approvals = new ManualApprovalService();
        await using var harness = await ApiHarness.StartAsync(shopWrites: WriteMode.Ask, configure: s => s.AddSingleton<IApprovalService>(approvals));
        await harness.SetPolicyAsync(new ClientPolicy { AllowedApis = ["shop"], AllowWrites = true });
        var pending = harness.Server.Services.GetRequiredService<PendingWriteApprovals>();
        var remote = await harness.RemoteAsync(Ct);

        var call = remote.Client.CallToolAsync("api_request", Post("pen"), cancellationToken: Ct).AsTask();
        await WaitUntilAsync(() => pending.Waiting == 1 && approvals.Open.Count == 1, Ct);
        harness.Server.Time.Advance(TimeSpan.FromSeconds(20));
        Error(await call, "APPROVAL_PENDING");
        approvals.Prompts[0].Allow();
        await WaitUntilAsync(() => pending.OpenPrompts == 0, Ct);

        var other = remote.Client.CallToolAsync("api_request", Post("ink"), cancellationToken: Ct).AsTask();
        await WaitUntilAsync(() => approvals.Open.Count == 1, Ct);
        Assert.Contains("ink", approvals.Open.Single().Request.ParametersJson, StringComparison.Ordinal);
        harness.Server.Time.Advance(TimeSpan.FromSeconds(20));
        Error(await other, "APPROVAL_PENDING");

        var withHeader = Post("pen");
        withHeader["headers"] = Json("""{"X-Trace": "1"}""");
        var headerCall = remote.Client.CallToolAsync("api_request", withHeader, cancellationToken: Ct).AsTask();
        await WaitUntilAsync(() => approvals.Prompts.Count == 3 && pending.Waiting == 1, Ct);
        harness.Server.Time.Advance(TimeSpan.FromSeconds(20));
        Error(await headerCall, "APPROVAL_PENDING");
        Assert.Empty(harness.Http.Requests);

        // The identical call still runs on its approval.
        Success(await remote.Client.CallToolAsync("api_request", Post("pen"), cancellationToken: Ct));
        Assert.Equal("""{"item":"pen"}""", Assert.Single(harness.Http.Requests).Body);
    }

    [Fact]
    public async Task A_denied_graphql_mutation_fails_its_retry_with_approval_denied()
    {
        var approvals = new ManualApprovalService();
        await using var harness = await ApiHarness.StartAsync(graphWrites: WriteMode.Ask, configure: s => s.AddSingleton<IApprovalService>(approvals));
        await harness.SetPolicyAsync(new ClientPolicy { AllowedApis = ["graph"], AllowWrites = true });
        var pending = harness.Server.Services.GetRequiredService<PendingWriteApprovals>();
        var remote = await harness.RemoteAsync(Ct);
        var mutation = Args(("api", "graph"), ("query", "mutation Add($i: String!) { addOrder(item: $i) { id } }"), ("variables", Json("""{"i": "pen"}""")));

        var call = remote.Client.CallToolAsync("graphql", mutation, cancellationToken: Ct).AsTask();
        await WaitUntilAsync(() => pending.Waiting == 1 && approvals.Open.Count == 1, Ct);
        Assert.Equal(ApprovalKind.GraphQl, approvals.Open.Single().Request.Kind);
        harness.Server.Time.Advance(TimeSpan.FromSeconds(20));
        Assert.Contains("call graphql again", Error(await call, "APPROVAL_PENDING"), StringComparison.Ordinal);

        approvals.Prompts[0].Deny();
        await WaitUntilAsync(() => pending.OpenPrompts == 0, Ct);
        var denied = Error(await remote.Client.CallToolAsync("graphql", mutation, cancellationToken: Ct), "APPROVAL_DENIED");
        Assert.Contains("denied this mutation", denied, StringComparison.Ordinal);
        Assert.Empty(harness.Http.Requests);
    }
}
