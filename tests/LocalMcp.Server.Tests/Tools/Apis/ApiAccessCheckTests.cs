using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Approval;
using LocalMcp.Server.Tests.Policy;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Apis;

/// <summary>
/// PLAN 7i: every route to an API runs <see cref="IApiClient.Check(ApiSource, ApiRequest)"/> (or
/// its GraphQL form) before the user is asked, so a request the client would refuse fails with
/// USAGE and no prompt opens, locally or for a remote client (no pending approval either).
/// </summary>
public sealed class ApiAccessCheckTests
{
    private const string Refused = "The header 'Cookie' is not allowed for this API.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static Dictionary<string, object?> Post() =>
        Args(("api", "shop"), ("method", "POST"), ("path", "v1/orders"), ("body", Json("""{"item": "pen"}""")));

    private static Dictionary<string, object?> Mutation() =>
        Args(("api", "graph"), ("query", "mutation { cancel(id: 1) { id } }"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_http_write_never_prompts(bool remote)
    {
        await using var harness = await CheckHarness.StartAsync();
        harness.Client.OnCheck = (_, request) => throw new LocalMcpException(ErrorCode.Usage, Refused);
        var client = await harness.ConnectAsync(remote);

        var message = Error(await client.CallToolAsync("api_request", Post(), cancellationToken: Ct), "USAGE");

        Assert.Equal(Refused, message);
        harness.AssertNothingAskedOrSent();
        Assert.Equal("POST", Assert.Single(harness.Client.Checked).Method);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_graphql_mutation_never_prompts(bool remote)
    {
        await using var harness = await CheckHarness.StartAsync();
        harness.Client.OnCheckGraphQl = _ => throw new LocalMcpException(ErrorCode.Usage, "The variables are too large.");
        var client = await harness.ConnectAsync(remote);

        Error(await client.CallToolAsync("graphql", Mutation(), cancellationToken: Ct), "USAGE");

        harness.AssertNothingAskedOrSent();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_scripts_refused_api_writes_never_prompt(bool remote)
    {
        await using var harness = await CheckHarness.StartAsync();
        harness.Client.OnCheck = (_, _) => throw new LocalMcpException(ErrorCode.Usage, Refused);
        harness.Client.OnCheckGraphQl = _ => throw new LocalMcpException(ErrorCode.Usage, Refused);
        var codes = new List<ErrorCode>();
        harness.Server.Scripts.OnRun = async (_, host, ct) =>
        {
            foreach (var call in new Func<Task>[]
            {
                () => host.ApiRequestAsync("shop", new ApiRequest("POST", "v1/orders") { Headers = new Dictionary<string, string> { ["Cookie"] = "a=b" } }, ct),
                () => host.ApiGraphQlAsync("graph", new GraphQlRequest("mutation { cancel(id: 1) { id } }"), ct),
            })
            {
                try
                {
                    await call();
                }
                catch (LocalMcpException ex)
                {
                    codes.Add(ex.Code);
                }
            }

            return new ScriptResult(null, string.Empty, false, 1);
        };
        var client = await harness.ConnectAsync(remote);

        Success(await client.CallToolAsync("run_js", Args(("script", "api.request(...)")), cancellationToken: Ct));

        Assert.Equal([ErrorCode.Usage, ErrorCode.Usage], codes);
        harness.AssertNothingAskedOrSent();
    }

    [Fact]
    public async Task Reads_are_checked_too()
    {
        await using var harness = await CheckHarness.StartAsync();
        harness.Client.OnCheck = (_, _) => throw new LocalMcpException(ErrorCode.Usage, Refused);
        harness.Client.OnCheckGraphQl = _ => throw new LocalMcpException(ErrorCode.Usage, Refused);
        var client = await harness.ConnectAsync(remote: false);

        Error(await client.CallToolAsync("api_get", Args(("api", "shop"), ("path", "v1/orders")), cancellationToken: Ct), "USAGE");
        Error(await client.CallToolAsync("graphql", Args(("api", "graph"), ("query", "{ orders { id } }")), cancellationToken: Ct), "USAGE");

        Assert.Empty(harness.Client.Calls);
    }

    [Fact]
    public async Task An_accepted_write_is_checked_once_and_then_asked()
    {
        await using var harness = await CheckHarness.StartAsync();
        var client = await harness.ConnectAsync(remote: false);

        Success(await client.CallToolAsync("api_request", Post(), cancellationToken: Ct));
        Success(await client.CallToolAsync("graphql", Mutation(), cancellationToken: Ct));

        Assert.Equal("POST", Assert.Single(harness.Client.Checked).Method);
        Assert.Single(harness.Client.CheckedGraphQl);
        Assert.Equal(2, harness.Server.Approvals.Requests.Count);
        Assert.Equal(2, harness.Client.Calls.Count);
    }

    /// <summary>A test server with two API sources in write mode 'ask', a client policy that allows both and writes, and a checking client.</summary>
    private sealed class CheckHarness : IAsyncDisposable
    {
        private readonly PolicyHarness _policy;

        private CheckHarness(PolicyHarness policy, CheckingApiClient client)
        {
            _policy = policy;
            Client = client;
        }

        public TestServer Server => _policy.Server;

        public CheckingApiClient Client { get; }

        public static async Task<CheckHarness> StartAsync()
        {
            var client = new CheckingApiClient();
            var policy = await PolicyHarness.StartAsync(configure: services => services.AddSingleton<IApiClient>(client));
            await policy.Server.Apis.SaveAsync(new ApiSource { Name = "shop", Kind = ApiKind.Rest, BaseUrl = "https://shop.example.com/api", WriteMode = WriteMode.Ask }, Ct);
            await policy.Server.Apis.SaveAsync(new ApiSource { Name = "graph", Kind = ApiKind.GraphQl, BaseUrl = "https://graph.example.com/graphql", WriteMode = WriteMode.Ask }, Ct);
            await policy.SetPolicyAsync(new ClientPolicy { AllowedApis = ["shop", "graph"], AllowWrites = true });
            return new CheckHarness(policy, client);
        }

        public async Task<McpClient> ConnectAsync(bool remote) =>
            remote ? (await _policy.RemoteAsync(Ct)).Client : await _policy.LocalAsync(Ct);

        public void AssertNothingAskedOrSent()
        {
            Assert.Empty(Server.Approvals.Requests);
            Assert.Equal(0, Server.Services.GetRequiredService<PendingWriteApprovals>().Count);
            Assert.Empty(Client.Calls);
        }

        public ValueTask DisposeAsync() => _policy.DisposeAsync();
    }
}

/// <summary>
/// <see cref="FakeApiClient"/> with a hook for the GraphQL form of <see cref="IApiClient.Check(ApiSource, GraphQlRequest)"/>,
/// which the shared fake leaves at the interface's accepting default.
/// </summary>
internal sealed class CheckingApiClient : IApiClient
{
    private readonly FakeApiClient _inner = new();
    private readonly List<GraphQlRequest> _checkedGraphQl = [];

    public Action<ApiSource, ApiRequest> OnCheck
    {
        get => _inner.OnCheck;
        set => _inner.OnCheck = value;
    }

    public Action<GraphQlRequest> OnCheckGraphQl { get; set; } = _ => { };

    public IReadOnlyList<ApiRequest> Checked => _inner.Checked;

    public IReadOnlyList<GraphQlRequest> CheckedGraphQl
    {
        get
        {
            lock (_checkedGraphQl)
            {
                return [.. _checkedGraphQl];
            }
        }
    }

    public IReadOnlyList<(string Kind, ApiSource Source, object Request)> Calls => _inner.Calls;

    public ApiOperation Classify(ApiSource source, ApiRequest request) => _inner.Classify(source, request);

    public GraphQlOperationType ParseOperation(GraphQlRequest request) => _inner.ParseOperation(request);

    public string DisplayUrl(ApiSource source, ApiRequest request) => _inner.DisplayUrl(source, request);

    public void Check(ApiSource source, ApiRequest request) => _inner.Check(source, request);

    public void Check(ApiSource source, GraphQlRequest request)
    {
        lock (_checkedGraphQl)
        {
            _checkedGraphQl.Add(request);
        }

        OnCheckGraphQl(request);
    }

    public Task<ApiResponse> SendAsync(ApiSource source, ApiRequest request, ApiCallOptions options, CancellationToken cancellationToken) =>
        _inner.SendAsync(source, request, options, cancellationToken);

    public Task<ApiResponse> GraphQlAsync(ApiSource source, GraphQlRequest request, ApiCallOptions options, CancellationToken cancellationToken) =>
        _inner.GraphQlAsync(source, request, options, cancellationToken);

    public Task<JsonNode> DescribeAsync(ApiSource source, string? detail, ApiCallOptions options, CancellationToken cancellationToken) =>
        _inner.DescribeAsync(source, detail, options, cancellationToken);
}
