using System.ComponentModel;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json;
using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tests.Spike;

/// <summary>
/// Wave 0 spike (PLAN 4): proves that the MCP C# SDK can serve tools over a named pipe,
/// one MCP session per pipe connection, with tools discovered by attribute and a
/// per-connection context (the bridge handshake's client label) injected into tools.
/// WP 1G replaces the spike's server code with the real listener; keep this test passing
/// or delete it once equivalent tests exist in Server.Tests.
/// </summary>
public sealed class NamedPipeSpikeTests
{
    [Fact]
    public async Task Tool_is_listed_and_called_over_a_named_pipe()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipeName = $"local-mcp-spike-{Guid.NewGuid():N}";
        await using var server = SpikePipeServer.Start(pipeName, ct);

        await using var client = await ConnectAsync(pipeName, "claude-code", ct);

        var tools = await client.ListToolsAsync(cancellationToken: ct);
        var echo = Assert.Single(tools);
        Assert.Equal("spike_echo", echo.Name);
        Assert.True(echo.ProtocolTool.Annotations?.ReadOnlyHint);

        var result = await client.CallToolAsync(
            "spike_echo",
            new Dictionary<string, object?> { ["text"] = "hello" },
            cancellationToken: ct);

        Assert.NotEqual(true, result.IsError);
        var structured = result.StructuredContent;
        Assert.NotNull(structured);
        var json = JsonSerializer.SerializeToElement(structured);
        Assert.Equal("hello", json.GetProperty("text").GetString());
        Assert.Equal("claude-code", json.GetProperty("client").GetString());
    }

    [Fact]
    public async Task Each_connection_is_its_own_session()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipeName = $"local-mcp-spike-{Guid.NewGuid():N}";
        await using var server = SpikePipeServer.Start(pipeName, ct);

        await using var a = await ConnectAsync(pipeName, "client-a", ct);
        await using var b = await ConnectAsync(pipeName, "client-b", ct);

        var ra = await a.CallToolAsync("spike_echo", new Dictionary<string, object?> { ["text"] = "x" }, cancellationToken: ct);
        var rb = await b.CallToolAsync("spike_echo", new Dictionary<string, object?> { ["text"] = "y" }, cancellationToken: ct);

        var ja = JsonSerializer.SerializeToElement(ra.StructuredContent);
        var jb = JsonSerializer.SerializeToElement(rb.StructuredContent);
        Assert.Equal("client-a", ja.GetProperty("client").GetString());
        Assert.Equal("client-b", jb.GetProperty("client").GetString());
        Assert.NotEqual(ja.GetProperty("session").GetString(), jb.GetProperty("session").GetString());
    }

    [Fact]
    public async Task Connection_without_handshake_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipeName = $"local-mcp-spike-{Guid.NewGuid():N}";
        await using var server = SpikePipeServer.Start(pipeName, ct);

        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(ct);
        await pipe.WriteAsync(Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\"}\n"), ct);

        var reply = await SpikePipeServer.ReadLineAsync(pipe, ct);
        Assert.StartsWith(BridgeHandshake.ErrorPrefix + " ", reply, StringComparison.Ordinal);
    }

    private static async Task<McpClient> ConnectAsync(string pipeName, string label, CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(ct);
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(BridgeHandshake.FormatHello(label)), ct);
        var reply = await SpikePipeServer.ReadLineAsync(pipe, ct);
        Assert.Equal(BridgeHandshake.Ok, reply);

        var transport = new StreamClientTransport(serverInput: pipe, serverOutput: pipe, NullLoggerFactory.Instance);
        return await McpClient.CreateAsync(transport, cancellationToken: ct);
    }
}

/// <summary>Per-connection context, as WP 1G will provide it to tools.</summary>
public sealed record SpikeSession(string SessionId, string Client);

[McpServerToolType]
public static class SpikeTools
{
    [McpServerTool(Name = "spike_echo", ReadOnly = true, Destructive = false, UseStructuredContent = true)]
    [Description("Echoes the text back with the caller's client label and session id.")]
    public static SpikeEcho Echo(SpikeSession session, [Description("Text to echo.")] string text) =>
        new(text, session.Client, session.SessionId);
}

public sealed record SpikeEcho(string Text, string Client, string Session);

/// <summary>Minimal pipe listener: handshake, then one McpServer per connection.</summary>
internal sealed class SpikePipeServer : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts;
    private readonly Task _loop;

    private SpikePipeServer(string pipeName, CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = Task.Run(() => AcceptLoopAsync(pipeName, _cts.Token), CancellationToken.None);
    }

    public static SpikePipeServer Start(string pipeName, CancellationToken ct) => new(pipeName, ct);

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        try
        {
            await _loop;
        }
        catch (OperationCanceledException)
        {
        }

        _cts.Dispose();
    }

    /// <summary>Reads one '\n'-terminated line byte by byte so nothing after it is consumed.</summary>
    public static async Task<string> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new List<byte>();
        var one = new byte[1];
        while (buffer.Count < BridgeHandshake.MaxLineBytes)
        {
            var n = await stream.ReadAsync(one, ct);
            if (n == 0 || one[0] == (byte)'\n')
            {
                break;
            }

            buffer.Add(one[0]);
        }

        return Encoding.UTF8.GetString(buffer.ToArray()).TrimEnd('\r');
    }

    private static List<McpServerTool> DiscoverTools(Assembly assembly, IServiceProvider services) =>
        assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Where(m => m.GetCustomAttribute<McpServerToolAttribute>() is not null)
            .Select(m => McpServerTool.Create(m, target: null, new McpServerToolCreateOptions { Services = services }))
            .ToList();

    private static async Task AcceptLoopAsync(string pipeName, CancellationToken ct)
    {
        var sessions = new List<Task>();
        while (!ct.IsCancellationRequested)
        {
            var pipe = new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.WaitForConnectionAsync(ct);
            }
            catch (OperationCanceledException)
            {
                await pipe.DisposeAsync();
                break;
            }

            sessions.Add(Task.Run(() => ServeAsync(pipe, ct), CancellationToken.None));
        }

        await Task.WhenAll(sessions.Select(s => s.ContinueWith(_ => { }, TaskScheduler.Default)));
    }

    private static async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using var _ = pipe;
        var hello = await ReadLineAsync(pipe, ct);
        if (!BridgeHandshake.TryParseHello(hello, out var label))
        {
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(BridgeHandshake.FormatError("USAGE", "Expected the local-mcp bridge handshake.")), ct);
            return;
        }

        await pipe.WriteAsync(Encoding.UTF8.GetBytes(BridgeHandshake.Ok + "\n"), ct);

        var session = new SpikeSession(Guid.NewGuid().ToString("N"), label);
        await using var services = new ServiceCollection().AddSingleton(session).BuildServiceProvider();

        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = WellKnownNames.ServerName, Version = "0.0.0-spike" },
            ServerInstructions = "Spike server.",
            ToolCollection = [.. DiscoverTools(typeof(SpikeTools).Assembly, services)],
        };

        await using var transport = new StreamServerTransport(pipe, pipe, WellKnownNames.ServerName, NullLoggerFactory.Instance);
        await using var server = McpServer.Create(transport, options, NullLoggerFactory.Instance, services);
        try
        {
            await server.RunAsync(ct);
        }
        catch (OperationCanceledException)
        {
        }
    }
}
