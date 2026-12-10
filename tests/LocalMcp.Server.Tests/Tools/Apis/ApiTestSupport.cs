using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Tests.Policy;
using LocalMcp.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Client;

namespace LocalMcp.Server.Tests.Tools.Apis;

/// <summary>The real Core API client and loader (WP 9A), which are internal to Core, made through their public constructors.</summary>
internal static class RealApis
{
    private static readonly Type ClientType = typeof(IApiClient).Assembly.GetType("LocalMcp.Core.Apis.ApiClient", throwOnError: true)!;
    private static readonly Type LoaderType = typeof(IApiClient).Assembly.GetType("LocalMcp.Core.Apis.ApiWorkspaceLoader", throwOnError: true)!;

    /// <summary>The real client, on the system clock (its timeouts and rate limit must run in real time).</summary>
    public static IApiClient Client(ISecretStore secrets) => (IApiClient)Activator.CreateInstance(ClientType, secrets, TimeProvider.System)!;

    public static IApiWorkspaceLoader Loader(IApiClient client) => (IApiWorkspaceLoader)Activator.CreateInstance(LoaderType, client, TimeProvider.System)!;
}

/// <summary>One request the test API saw.</summary>
internal sealed record SeenRequest(string Method, string PathAndQuery, IReadOnlyDictionary<string, string> Headers, string Body);

/// <summary>
/// A plain HTTP API on 127.0.0.1 (Kestrel): a REST API under <c>/api</c> and a GraphQL endpoint at
/// <c>/graphql</c>, with fixed answers, recording every request.
/// </summary>
internal sealed class TestApiServer : IAsyncDisposable
{
    public const string ApiKey = "k-7f3a9-secret-key";

    private readonly WebApplication _app;
    private readonly ConcurrentQueue<SeenRequest> _requests = new();

    private TestApiServer(WebApplication app)
    {
        _app = app;
    }

    public int Port { get; private set; }

    public IReadOnlyList<SeenRequest> Requests => _requests.ToArray();

    /// <summary>Replaces the built-in answers for one test; return false to fall back to them.</summary>
    public Func<HttpContext, string, Task<bool>>? Override { get; set; }

    public static async Task<TestApiServer> StartAsync()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseKestrelCore().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddRoutingCore();
        var app = builder.Build();
        var server = new TestApiServer(app);
        app.Run(server.HandleAsync);
        await app.StartAsync(TestContext.Current.CancellationToken);
        server.Port = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
        return server;
    }

    public string Base => $"http://127.0.0.1:{Port}";

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync(CancellationToken.None);
        await _app.DisposeAsync();
    }

    private async Task HandleAsync(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
        var body = await reader.ReadToEndAsync(context.RequestAborted);
        var headers = context.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        _requests.Enqueue(new SeenRequest(context.Request.Method, context.Request.Path + context.Request.QueryString, headers, body));

        if (Override is { } custom && await custom(context, body))
        {
            return;
        }

        var path = context.Request.Path.Value ?? string.Empty;
        var query = context.Request.Query;
        switch (context.Request.Method, path)
        {
            case ("GET" or "HEAD", "/api/v1/orders"):
                await JsonAsync(context, 200, new JsonArray(Order(1, "open"), Order(2, "paid")));
                break;

            case ("GET", "/api/v1/echo"):
                // An API that repeats its key: local-mcp must redact it.
                await JsonAsync(context, 200, new JsonObject { ["key"] = query["api_key"].ToString(), ["status"] = query["status"].ToString() });
                break;

            case ("GET", "/api/v1/big"):
                await JsonAsync(context, 200, new JsonObject { ["blob"] = new string('x', 4000) });
                break;

            case ("GET", "/api/v1/pages"):
                var page = int.Parse(query["page"].ToString() is { Length: > 0 } p ? p : "1", System.Globalization.CultureInfo.InvariantCulture);
                var items = new JsonArray();
                if (page <= 3)
                {
                    items.Add(Order(page * 10, "open"));
                    items.Add(Order((page * 10) + 1, "paid"));
                }

                await JsonAsync(context, 200, new JsonObject { ["data"] = new JsonObject { ["items"] = items } });
                break;

            case ("POST", "/api/v1/search"):
                await JsonAsync(context, 200, new JsonObject { ["hits"] = new JsonArray(Order(1, "open")) });
                break;

            case ("POST", "/api/v1/orders"):
                var json = context.Request.ContentType?.StartsWith("application/json", StringComparison.Ordinal) == true;
                await JsonAsync(context, 201, new JsonObject { ["id"] = 3, ["received"] = json ? JsonNode.Parse(body) : body });
                break;

            case ("DELETE", _) when path.StartsWith("/api/v1/orders/", StringComparison.Ordinal):
                context.Response.StatusCode = 204;
                break;

            case ("POST", "/graphql"):
                var document = JsonNode.Parse(body)!["query"]!.GetValue<string>();
                await JsonAsync(context, 200, document.TrimStart().StartsWith("mutation", StringComparison.Ordinal)
                    ? new JsonObject { ["data"] = new JsonObject { ["addOrder"] = new JsonObject { ["id"] = 7 } } }
                    : document.Contains("secret", StringComparison.Ordinal)
                        ? new JsonObject { ["data"] = new JsonObject { ["orders"] = new JsonArray(Order(1, "open")) }, ["errors"] = new JsonArray(new JsonObject { ["message"] = "field 'secret' is deprecated" }) }
                        : new JsonObject { ["data"] = new JsonObject { ["orders"] = new JsonArray(Order(1, "open")) } });
                break;

            default:
                await JsonAsync(context, 404, new JsonObject { ["error"] = $"no route for {context.Request.Method} {path}" });
                break;
        }
    }

    private static JsonObject Order(int id, string status) => new() { ["id"] = id, ["status"] = status };

    internal static async Task JsonAsync(HttpContext context, int status, JsonNode body)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(body.ToJsonString(), context.RequestAborted);
    }
}

/// <summary>
/// A test server with the real API client against a <see cref="TestApiServer"/>: a REST API
/// <c>shop</c> (key in the query, read POST path <c>/v1/search</c>, extra header <c>X-Trace</c>) and a
/// GraphQL API <c>graph</c>, a client policy store, and helpers for local and remote sessions.
/// </summary>
internal sealed class ApiHarness : IAsyncDisposable
{
    private readonly List<RemoteSession> _remotes = [];

    private ApiHarness(TestServer server, TestApiServer http, InMemoryClientPolicyStore policies, InMemoryApiSourceStore apis, InMemorySecretStore secrets)
    {
        Server = server;
        Http = http;
        Policies = policies;
        Apis = apis;
        Secrets = secrets;
    }

    public static Guid Principal { get; } = Guid.Parse("9c9c9c9c-0000-4000-8000-000000000001");

    public TestServer Server { get; }

    public TestApiServer Http { get; }

    public InMemoryClientPolicyStore Policies { get; }

    /// <summary>The API source store the server uses (registered before anything else, so it wins).</summary>
    public InMemoryApiSourceStore Apis { get; }

    public InMemorySecretStore Secrets { get; }

    public ApiSource Shop { get; private set; } = null!;

    public ApiSource Graph { get; private set; } = null!;

    public static async Task<ApiHarness> StartAsync(
        WriteMode shopWrites = WriteMode.Never,
        WriteMode graphWrites = WriteMode.Never,
        Action<IServiceCollection>? configure = null,
        Profile[]? profiles = null)
    {
        var http = await TestApiServer.StartAsync();
        var policies = new InMemoryClientPolicyStore();
        var apis = new InMemoryApiSourceStore();
        var secrets = new InMemorySecretStore();
        var server = await TestServer.StartAsync(
            profiles ?? [TestProfiles.Sqlite("sales")],
            services =>
            {
                services.AddSingleton<IClientPolicyStore>(policies);
                services.AddSingleton<IApiSourceStore>(apis);
                services.AddSingleton<ISecretStore>(secrets);
                services.AddSingleton<IApiClient>(sp => RealApis.Client(secrets));
                services.AddSingleton<IApiWorkspaceLoader>(sp => RealApis.Loader(sp.GetRequiredService<IApiClient>()));
                configure?.Invoke(services);
            });
        var harness = new ApiHarness(server, http, policies, apis, secrets)
        {
            Shop = new ApiSource
            {
                Name = "shop",
                Description = "The web shop's orders API.",
                Kind = ApiKind.Rest,
                BaseUrl = http.Base + "/api",
                Auth = new ApiAuth { Kind = ApiAuthKind.ApiKeyQuery, Name = "api_key" },
                AllowedPaths = ["/v1"],
                ReadPostPaths = ["/v1/search"],
                AllowedRequestHeaders = ["X-Trace"],
                WriteMode = shopWrites,
                RequestsPerMinute = 6000,
                ResponseCeiling = new ApiLimits(64 * 1024, TimeSpan.FromSeconds(20)),
            },
            Graph = new ApiSource
            {
                Name = "graph",
                Description = "Orders over GraphQL.",
                Kind = ApiKind.GraphQl,
                BaseUrl = http.Base + "/graphql",
                WriteMode = graphWrites,
                RequestsPerMinute = 6000,
            },
        };
        await apis.SaveAsync(harness.Shop, TestContext.Current.CancellationToken);
        await apis.SaveAsync(harness.Graph, TestContext.Current.CancellationToken);
        await secrets.SetAsync(harness.Shop.Id, SecretKind.Password, TestApiServer.ApiKey, TestContext.Current.CancellationToken);
        return harness;
    }

    public Task SetPolicyAsync(ClientPolicy policy) => Policies.SaveAsync(Principal, policy, TestContext.Current.CancellationToken);

    public Task<McpClient> LocalAsync(CancellationToken ct) => Server.ConnectAsync("local-agent", ct);

    public async Task<RemoteSession> RemoteAsync(CancellationToken ct)
    {
        var remote = await RemoteSession.ConnectAsync(Server, Principal, "cloud-agent", ct);
        _remotes.Add(remote);
        return remote;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var remote in _remotes)
        {
            await remote.DisposeAsync();
        }

        await Server.DisposeAsync();
        await Http.DisposeAsync();
    }
}
