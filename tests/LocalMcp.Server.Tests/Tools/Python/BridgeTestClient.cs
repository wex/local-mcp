using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Server.Tests.Tools.Python;

/// <summary>A C# client of the bridge's pipe, speaking the <c>localmcp</c> module's protocol.</summary>
internal sealed class BridgeTestClient : IAsyncDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private int _nextId;

    private BridgeTestClient(NamedPipeClientStream pipe) => _pipe = pipe;

    public NamedPipeClientStream Pipe => _pipe;

    /// <summary>Connects, or throws <see cref="TimeoutException"/> (or <see cref="IOException"/>) when the pipe is gone or busy.</summary>
    public static async Task<BridgeTestClient> ConnectAsync(string pipeName, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var pipe = BridgePipe.CreateClient(pipeName);
        try
        {
            await pipe.ConnectAsync(timeout, cancellationToken);
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }

        return new BridgeTestClient(pipe);
    }

    /// <summary>Connects and sends the token; returns the welcome, or null when the bridge hung up.</summary>
    public static async Task<(BridgeTestClient Client, JsonObject? Welcome)> HelloAsync(string pipeName, string token, CancellationToken cancellationToken)
    {
        var client = await ConnectAsync(pipeName, TimeSpan.FromSeconds(10), cancellationToken);
        await client.SendAsync(new JsonObject { ["token"] = token, ["protocol"] = 1 }, cancellationToken);
        return (client, await client.ReadAsync(cancellationToken));
    }

    public Task SendAsync(JsonObject message, CancellationToken cancellationToken) =>
        SendRawAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), cancellationToken);

    public async Task SendRawAsync(byte[] body, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await SendHeaderAsync(header, cancellationToken);
        await _pipe.WriteAsync(body, cancellationToken);
        await _pipe.FlushAsync(cancellationToken);
    }

    public async Task SendHeaderAsync(byte[] header, CancellationToken cancellationToken)
    {
        await _pipe.WriteAsync(header, cancellationToken);
        await _pipe.FlushAsync(cancellationToken);
    }

    /// <summary>The next frame, or null when the bridge closed the pipe.</summary>
    public async Task<JsonObject?> ReadAsync(CancellationToken cancellationToken)
    {
        var header = new byte[4];
        if (!await FillAsync(header, cancellationToken))
        {
            return null;
        }

        var body = new byte[BinaryPrimitives.ReadInt32LittleEndian(header)];
        return await FillAsync(body, cancellationToken) ? JsonNode.Parse(body)!.AsObject() : null;
    }

    /// <summary>Sends a request with the next id and returns the answer, checking that the id matches.</summary>
    public async Task<JsonObject> CallAsync(string method, JsonObject fields, CancellationToken cancellationToken)
    {
        var id = ++_nextId;
        var request = new JsonObject { ["id"] = id, ["method"] = method };
        foreach (var (name, value) in fields.ToList())
        {
            fields.Remove(name);
            request[name] = value;
        }

        await SendAsync(request, cancellationToken);
        var response = await ReadAsync(cancellationToken) ?? throw new IOException("The bridge closed the pipe.");
        Assert.Equal(id, (int)response["id"]!);
        return response;
    }

    /// <summary>The result of a call that must succeed.</summary>
    public async Task<JsonNode?> ResultAsync(string method, JsonObject fields, CancellationToken cancellationToken)
    {
        var response = await CallAsync(method, fields, cancellationToken);
        Assert.False(response.ContainsKey("error"), response.ToJsonString());
        return response["result"];
    }

    /// <summary>"CODE: message" of a call that must fail.</summary>
    public async Task<string> ErrorAsync(string method, JsonObject fields, CancellationToken cancellationToken)
    {
        var response = await CallAsync(method, fields, cancellationToken);
        var error = Assert.IsType<JsonObject>(response["error"]);
        return $"{(string)error["code"]!}: {(string)error["message"]!}";
    }

    public ValueTask DisposeAsync() => _pipe.DisposeAsync();

    private async Task<bool> FillAsync(byte[] buffer, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            int n;
            try
            {
                n = await _pipe.ReadAsync(buffer.AsMemory(read), cancellationToken);
            }
            catch (IOException)
            {
                return false;
            }

            if (n == 0)
            {
                return false;
            }

            read += n;
        }

        return true;
    }
}
