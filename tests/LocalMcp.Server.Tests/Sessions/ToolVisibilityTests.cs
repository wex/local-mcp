using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.Server.Tests.Sessions;

public sealed class ToolVisibilityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Every_visibility_must_show_a_tool()
    {
        var hideExec = new HideTool("db_exec");
        var hideRunJs = new HideTool("run_js");
        await using var server = await TestServer.StartAsync(configure: services =>
        {
            services.AddSingleton<IToolVisibility>(hideExec);
            services.AddSingleton<IToolVisibility>(hideRunJs);
        });
        var client = await server.ConnectAsync("visibility-test", Ct);

        var names = (await client.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name).ToList();

        Assert.Contains("db_query", names);
        Assert.DoesNotContain("db_exec", names);
        Assert.DoesNotContain("run_js", names);
        var identity = Assert.Single(hideExec.Asked.Select(a => a.Identity).Distinct());
        Assert.Equal(new SessionIdentity("visibility-test", ClientOrigin.Pipe, null), identity);
    }

    [Fact]
    public async Task Pipe_sessions_are_recorded_with_their_origin()
    {
        await using var server = await TestServer.StartAsync();
        var client = await server.ConnectAsync("origin-test", Ct);

        await client.CallToolAsync("list_profiles", cancellationToken: Ct);

        var entry = Assert.Single(server.Activity.Entries);
        Assert.Equal(ClientOrigin.Pipe, entry.Origin);
    }

    private sealed class HideTool(string hidden) : IToolVisibility
    {
        public List<(SessionIdentity Identity, string Tool)> Asked { get; } = [];

        public bool IsVisible(SessionIdentity identity, string toolName)
        {
            lock (Asked)
            {
                Asked.Add((identity, toolName));
            }

            return toolName != hidden;
        }
    }
}
