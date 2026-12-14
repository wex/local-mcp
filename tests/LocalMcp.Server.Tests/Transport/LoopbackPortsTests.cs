using System.Globalization;
using System.Net;
using System.Net.Sockets;
using LocalMcp.Server.Tests.Transport.Http;
using LocalMcp.Server.Tests.Transport.Remote;
using LocalMcp.Server.Transport.Http;
using LocalMcp.Server.Transport.Remote;

namespace LocalMcp.Server.Tests.Transport;

/// <summary>
/// The test listeners move to another port when the free one they picked was taken before they
/// bound it (WP 11F). The clash is forced here with a listener that holds the first port.
/// </summary>
public sealed class LoopbackPortsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_HTTP_listener_moves_to_another_port_when_its_port_was_taken()
    {
        await using var http = await HttpTestServer.StartAsync(enabled: false);
        using var blocker = Block(out var taken);
        var ports = new Queue<int>([taken]);

        var port = await http.ListenOnFreePortAsync(Ct, () => ports.Count > 0 ? ports.Dequeue() : HttpTestServer.FreePort());

        Assert.NotEqual(taken, port);
        Assert.Equal(port, http.Port);
        Assert.Equal(HttpTransportState.Listening, http.Status.State);
        Assert.Equal(port, http.Host.ListeningPort);
        var token = await http.CreateTokenAsync("agent");
        var client = await http.ConnectAsync(token, Ct);
        await client.CallToolAsync("list_profiles", cancellationToken: Ct);
    }

    [Fact]
    public async Task The_remote_listener_moves_to_another_port_and_its_rewrite_follows()
    {
        await using var remote = await RemoteTestServer.StartAsync(enabled: false);
        using var blocker = Block(out var taken);
        var ports = new Queue<int>([taken]);

        var port = await remote.ListenOnFreePortAsync(Ct, () => ports.Count > 0 ? ports.Dequeue() : HttpTestServer.FreePort());

        Assert.NotEqual(taken, port);
        Assert.Equal(RemoteAccessState.Listening, remote.Status.State);
        Assert.Equal(port, remote.Host.ListeningPort);
        Assert.Equal([$"localhost:{port.ToString(CultureInfo.InvariantCulture)}"], remote.Settings.Current.AllowedHostRewrites);
    }

    [Fact]
    public async Task A_listener_that_cannot_bind_any_port_fails_with_the_ports_and_its_reason()
    {
        await using var http = await HttpTestServer.StartAsync(enabled: false);
        using var blocker = Block(out var taken);

        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => http.ListenOnFreePortAsync(Ct, () => taken));

        Assert.Contains(taken.ToString(CultureInfo.InvariantCulture), e.Message, StringComparison.Ordinal);
        Assert.Contains("could not start", e.Message, StringComparison.Ordinal);
        Assert.Equal(HttpTransportState.Failed, http.Status.State);
    }

    /// <summary>Holds a loopback port, as another test's listener or connection would.</summary>
    private static TcpListener Block(out int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return listener;
    }
}
