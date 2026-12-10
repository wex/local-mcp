using LocalMcp.Core.Contracts;
using LocalMcp.Server.Transport.Remote;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LocalMcp.Server.Tests.Transport.Remote;

/// <summary>The server side of the tunnel (WP 6A): the listener state the tunnel follows, and the hosted service that runs it.</summary>
public sealed class TunnelHostingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_listener_state_follows_the_real_remote_listener_and_its_kill_switch()
    {
        await using var remote = await RemoteTestServer.StartAsync(enabled: false);
        var state = remote.Server.Services.GetRequiredService<IRemoteListenerState>();
        var changes = 0;
        state.Changed += (_, _) => Interlocked.Increment(ref changes);
        Assert.False(state.IsListening);

        await remote.Settings.SaveAsync(remote.Settings.Current with { Enabled = true }, Ct);
        await WaitAsync(() => state.IsListening);

        // Listening means bound: the tunnel agent may start now and finds the port open.
        using (var client = new System.Net.Sockets.TcpClient())
        {
            await client.ConnectAsync(System.Net.IPAddress.Loopback, remote.Port, Ct);
        }

        await remote.Settings.SaveAsync(remote.Settings.Current with { Enabled = false }, Ct);
        await WaitAsync(() => !state.IsListening);
        Assert.False(state.HasFailed);
        Assert.True(changes >= 2);
    }

    [Fact]
    public async Task A_listener_that_cannot_bind_reports_failure()
    {
        await using var remote = await RemoteTestServer.StartAsync(enabled: false);
        var state = remote.Server.Services.GetRequiredService<IRemoteListenerState>();
        using var blocker = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        blocker.Start();
        var taken = ((System.Net.IPEndPoint)blocker.LocalEndpoint).Port;

        await remote.Settings.SaveAsync(remote.Settings.Current with { Enabled = true, Port = taken }, Ct);
        await WaitAsync(() => state.HasFailed);
        Assert.False(state.IsListening);
    }

    [Fact]
    public async Task The_hosted_service_attaches_at_start_and_detaches_at_stop_after_the_remote_listener()
    {
        var tunnel = new RecordingTunnel();
        await using var server = await TestServer.StartAsync(configure: s => s.AddSingleton<ITunnelService>(tunnel));
        var hosted = server.Services.GetServices<IHostedService>().ToList();
        var tunnelIndex = hosted.FindIndex(h => h is TunnelHostedService);
        Assert.True(tunnelIndex > hosted.FindIndex(h => h is RemoteAccessHost), "the remote listener starts first");

        await hosted[tunnelIndex].StartAsync(Ct);
        await hosted[tunnelIndex].StopAsync(Ct);
        Assert.Equal(["attach", "detach"], tunnel.Calls);
    }

    [Fact]
    public async Task Without_a_tunnel_service_the_hosted_service_does_nothing()
    {
        var hosted = new TunnelHostedService([]);
        await hosted.StartAsync(Ct);
        await hosted.StopAsync(Ct);
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 10_000;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 < deadline, "The condition did not become true in time.");
            await Task.Delay(10, Ct);
        }
    }

    private sealed class RecordingTunnel : ITunnelService
    {
        public List<string> Calls { get; } = [];

        public TunnelStatus Status => TunnelStatus.Initial;

        public event EventHandler? StatusChanged
        {
            add { }
            remove { }
        }

        public Task AttachAsync(CancellationToken cancellationToken = default) => Record("attach");

        public Task DetachAsync(CancellationToken cancellationToken = default) => Record("detach");

        public Task StartAsync(CancellationToken cancellationToken = default) => Record("start");

        public Task StopAsync(CancellationToken cancellationToken = default) => Record("stop");

        public Task AcceptReportedUrlAsync(CancellationToken cancellationToken = default) => Record("accept");

        public Task KeepStoredUrlAsync(CancellationToken cancellationToken = default) => Record("keep");

        public Task RefreshAsync(CancellationToken cancellationToken = default) => Record("refresh");

        private Task Record(string call)
        {
            Calls.Add(call);
            return Task.CompletedTask;
        }
    }
}
