using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using LocalMcp.Server.Tests.Policy;
using LocalMcp.Server.Tests.Tools.Python;
using LocalMcp.Server.Tests.Transport.Http;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Sessions;

/// <summary>
/// PLAN 7i: an open session's tool list follows every change of its visibility's inputs (Python
/// on or off and its runtime state, API sources, a remote client's policy), and the client gets
/// <c>notifications/tools/list_changed</c> from a real SDK client's point of view.
/// </summary>
public sealed class ToolListChangeTests
{
    private static readonly string[] ApiReadTools = ["api_describe", "api_get", "graphql", "list_apis"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<IReadOnlyList<string>> NamesAsync(McpClient client) =>
        (await client.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name).Order(StringComparer.Ordinal).ToList();

    /// <summary>Lets the debounce pass; the lists are recomputed on the fake clock's thread.</summary>
    private static void Settle(TestServer server) => server.Time.Advance(SessionToolLists.Debounce);

    [Fact]
    public async Task Python_turned_off_and_on_and_its_runtime_state_change_the_open_sessions_list()
    {
        var (server, runtime, settings) = await PythonToolServer.StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("python-agent", Ct);
        await using var changes = await ListChanges.WatchAsync(client);
        Assert.Contains("run_python", await NamesAsync(client));

        await settings.SaveAsync(settings.Current with { Enabled = false }, Ct);
        Settle(server);
        await changes.NextAsync();
        Assert.DoesNotContain("run_python", await NamesAsync(client));

        await settings.SaveAsync(settings.Current with { Enabled = true }, Ct);
        Settle(server);
        await changes.NextAsync();
        Assert.Contains("run_python", await NamesAsync(client));

        runtime.Status = runtime.Status with { State = PythonRuntimeState.Installing };
        Settle(server);
        await changes.NextAsync();
        Assert.DoesNotContain("run_python", await NamesAsync(client));

        runtime.Status = runtime.Status with { State = PythonRuntimeState.Ready };
        Settle(server);
        await changes.NextAsync();
        Assert.Contains("run_python", await NamesAsync(client));
        Assert.Equal(4, changes.Count);
    }

    [Fact]
    public async Task A_burst_of_changes_is_one_notification_and_no_change_is_none()
    {
        var (server, _, settings) = await PythonToolServer.StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("python-agent", Ct);
        await using var changes = await ListChanges.WatchAsync(client);

        await settings.SaveAsync(settings.Current with { Enabled = false }, Ct);
        server.Time.Advance(SessionToolLists.Debounce / 2);
        await settings.SaveAsync(settings.Current with { Enabled = true }, Ct);
        server.Time.Advance(SessionToolLists.Debounce / 2);
        await settings.SaveAsync(settings.Current with { Enabled = false }, Ct);

        // Each change pushed the update back: nothing yet.
        server.Time.Advance(SessionToolLists.Debounce / 2);
        await changes.AssertQuietAsync();

        server.Time.Advance(SessionToolLists.Debounce / 2);
        await changes.NextAsync();
        Assert.DoesNotContain("run_python", await NamesAsync(client));

        // A change that leaves the list as it is sends nothing.
        await settings.SaveAsync(settings.Current with { AllowedPackages = ["requests"] }, Ct);
        Settle(server);
        await changes.AssertQuietAsync();
        Assert.Equal(1, changes.Count);
    }

    [Fact]
    public async Task An_api_source_added_and_disabled_changes_a_remote_clients_list_and_not_a_local_ones()
    {
        await using var harness = await PolicyHarness.StartAsync();
        await harness.SetPolicyAsync(new ClientPolicy { AllowedApis = ["crm"] });
        var remote = await harness.RemoteAsync(Ct);
        var local = await harness.LocalAsync(Ct);
        await using var remoteChanges = await ListChanges.WatchAsync(remote.Client);
        await using var localChanges = await ListChanges.WatchAsync(local);

        // Allowed by name, but there is no such API yet: nothing to offer.
        Assert.Empty((await remote.ToolNamesAsync(Ct)).Intersect(ApiReadTools));

        var crm = new ApiSource { Name = "crm", Kind = ApiKind.Rest, BaseUrl = "https://crm.example.com/api" };
        await harness.Server.Apis.SaveAsync(crm, Ct);
        Settle(harness.Server);
        await remoteChanges.NextAsync();
        var names = await remote.ToolNamesAsync(Ct);
        Assert.Equal(ApiReadTools, names.Intersect(ApiReadTools));
        Assert.DoesNotContain("api_request", names);

        await harness.Server.Apis.SaveAsync(crm with { EnabledForAgents = false }, Ct);
        Settle(harness.Server);
        await remoteChanges.NextAsync();
        Assert.Empty((await remote.ToolNamesAsync(Ct)).Intersect(ApiReadTools));

        // Local sessions see the API tools whether or not an API exists (SPEC 5).
        await localChanges.AssertQuietAsync();
        Assert.Contains("list_apis", await NamesAsync(local));
    }

    [Fact]
    public async Task A_remote_clients_policy_gaining_and_losing_an_api_or_writes_changes_its_list()
    {
        await using var harness = await PolicyHarness.StartAsync();
        await harness.Server.Apis.SaveAsync(new ApiSource { Name = "shop", Kind = ApiKind.Rest, BaseUrl = "https://shop.example.com/api" }, Ct);
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"] });
        var remote = await harness.RemoteAsync(Ct);
        await using var changes = await ListChanges.WatchAsync(remote.Client);
        var before = await remote.ToolNamesAsync(Ct);
        Assert.DoesNotContain("db_exec", before);
        Assert.Empty(before.Intersect(ApiReadTools));

        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"], AllowedApis = ["shop"] });
        Settle(harness.Server);
        await changes.NextAsync();
        var apis = await remote.ToolNamesAsync(Ct);
        Assert.Equal(ApiReadTools, apis.Intersect(ApiReadTools));
        Assert.DoesNotContain("api_request", apis);

        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"], AllowedApis = ["shop"], AllowWrites = true });
        Settle(harness.Server);
        await changes.NextAsync();
        var writes = await remote.ToolNamesAsync(Ct);
        Assert.Contains("db_exec", writes);
        Assert.Contains("api_request", writes);

        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"] });
        Settle(harness.Server);
        await changes.NextAsync();
        Assert.Equal(before, await remote.ToolNamesAsync(Ct));
        Assert.Equal(3, changes.Count);
    }

    [Fact]
    public async Task An_initialize_era_client_gets_the_notification_on_its_session_channel()
    {
        var (server, _, settings) = await PythonToolServer.StartAsync();
        await using var _ = server;
        var pipe = await server.ConnectPipeAsync("older-agent", Ct);
        await using var client = await McpClient.CreateAsync(
            new StreamClientTransport(serverInput: pipe, serverOutput: pipe, NullLoggerFactory.Instance),
            new McpClientOptions { ProtocolVersion = "2025-11-25" },
            cancellationToken: Ct);
        await using var changes = await ListChanges.WatchAsync(client);
        Assert.True(client.ServerCapabilities.Tools?.ListChanged);

        await settings.SaveAsync(settings.Current with { Enabled = false }, Ct);
        Settle(server);
        await changes.NextAsync();
        Assert.DoesNotContain("run_python", await NamesAsync(client));
    }

    [Fact]
    public async Task A_call_of_a_tool_that_is_removed_meanwhile_runs_to_the_end()
    {
        var (server, runtime, settings) = await PythonToolServer.StartAsync();
        await using var _ = server;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.OnRun = async (_, _, ct) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return PythonToolServer.Result(JsonValue.Create(42));
        };
        var client = await server.ConnectAsync("python-agent", Ct);
        await using var changes = await ListChanges.WatchAsync(client);

        var call = client.CallToolAsync("run_python", Args(("source", "print(42)")), cancellationToken: Ct).AsTask();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await settings.SaveAsync(settings.Current with { Enabled = false }, Ct);
        Settle(server);
        await changes.NextAsync();
        Assert.DoesNotContain("run_python", await NamesAsync(client));
        Assert.False(call.IsCompleted);

        release.SetResult();
        var result = Success(await call);
        Assert.Equal(42, result.GetProperty("output").GetInt32());
    }

    [Fact]
    public async Task An_ended_session_is_no_longer_tracked()
    {
        var (server, _, _) = await PythonToolServer.StartAsync();
        await using var _ = server;
        var lists = server.Services.GetRequiredService<SessionToolLists>();
        var (client, pipe) = await PythonToolServer.ConnectEndableAsync(server, "short-lived", Ct);
        Assert.Equal(1, lists.Count);

        await client.DisposeAsync();
        await pipe.DisposeAsync();

        await WaitUntilAsync(() => lists.Count == 0, Ct);
    }

    [Fact]
    public async Task A_local_http_session_gets_the_notification_and_its_list_is_recomputed()
    {
        await using var http = await HttpTestServer.StartAsync();
        var token = await http.CreateTokenAsync("vscode");
        var client = await http.ConnectAsync(token, Ct);
        await using var changes = await ListChanges.WatchAsync(client);
        var session = Assert.Single(http.Server.Services.GetRequiredService<SessionRegistry>().Current);
        var tools = session.Server!.ServerOptions.ToolCollection!;

        // The SDK's own path over HTTP: a change of the session's collection reaches the client.
        Assert.True(tools.TryGetPrimitive("db_exec", out var exec));
        tools.Remove(exec!);
        await changes.NextAsync();
        Assert.DoesNotContain("db_exec", await NamesAsync(client));

        // And the session's collection is the one that is kept up to date: a recompute puts it back.
        http.Server.Services.GetRequiredService<SessionToolLists>().Refresh();
        await changes.NextAsync();
        Assert.Contains("db_exec", await NamesAsync(client));
    }

    /// <summary>
    /// Counts a client's <c>notifications/tools/list_changed</c>. A client on the 2026-07-28
    /// revision gets them only on a <c>subscriptions/listen</c> stream, so one is opened for it.
    /// </summary>
    private sealed class ListChanges : IAsyncDisposable
    {
        private readonly SemaphoreSlim _signal = new(0);
        private readonly CancellationTokenSource _stop = new();
        private IAsyncDisposable? _registration;
        private Task? _listen;
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public static async Task<ListChanges> WatchAsync(McpClient client)
        {
            var changes = new ListChanges();
            changes._registration = client.RegisterNotificationHandler(NotificationMethods.ToolListChangedNotification, (_, _) =>
            {
                Interlocked.Increment(ref changes._count);
                changes._signal.Release();
                return ValueTask.CompletedTask;
            });

            if (string.CompareOrdinal(client.NegotiatedProtocolVersion, "2026-07-28") >= 0)
            {
                var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await using (client.RegisterNotificationHandler(NotificationMethods.SubscriptionsAcknowledgedNotification, (_, _) =>
                {
                    acknowledged.TrySetResult();
                    return ValueTask.CompletedTask;
                }))
                {
                    changes._listen = client.SendRequestAsync(
                        new JsonRpcRequest
                        {
                            Method = RequestMethods.SubscriptionsListen,
                            Params = new JsonObject { ["notifications"] = new JsonObject { ["toolsListChanged"] = true } },
                        },
                        changes._stop.Token);
                    await acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
                }
            }

            return changes;
        }

        public async Task NextAsync()
        {
            Assert.True(await _signal.WaitAsync(TimeSpan.FromSeconds(10), Ct), "No tools/list_changed notification within 10 seconds.");
        }

        /// <summary>Asserts that no notification arrives for a while.</summary>
        public async Task AssertQuietAsync()
        {
            Assert.False(await _signal.WaitAsync(TimeSpan.FromMilliseconds(300), Ct), "An unexpected tools/list_changed notification arrived.");
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            if (_listen is not null)
            {
                try
                {
                    await _listen;
                }
                catch (OperationCanceledException)
                {
                }
                catch (IOException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
            }

            if (_registration is not null)
            {
                await _registration.DisposeAsync();
            }

            _stop.Dispose();
            _signal.Dispose();
        }
    }
}
