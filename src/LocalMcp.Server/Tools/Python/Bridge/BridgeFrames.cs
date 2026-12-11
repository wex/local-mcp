using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LocalMcp.Server.Tools.Python.Bridge;

/// <summary>What <see cref="BridgeFrames.ReadAsync"/> found.</summary>
internal enum FrameStatus
{
    Frame,

    /// <summary>The stream ended or broke, also in the middle of a frame: the other side went away.</summary>
    Ended,

    /// <summary>The length prefix is zero, negative or above the cap: a protocol violation.</summary>
    BadLength,
}

/// <summary>
/// The bridge's framing, both ways: a 4-byte little-endian length, then that many bytes of
/// UTF-8 JSON whose root is an object (the same framing as the script worker's pipe).
/// </summary>
internal static class BridgeFrames
{
    /// <summary>The largest frame either side sends: requests (an API body, an output) and results.</summary>
    public const int MaxFrameBytes = 64 * 1024 * 1024;

    /// <summary>
    /// How deep a frame may nest. Values inside a request (an output, an API body) are one or
    /// two levels below the root, and <c>output</c> applies run_js's own limit of 64 to its value.
    /// </summary>
    public const int MaxDepth = 128;

    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = MaxDepth };

    public static async Task<(FrameStatus Status, byte[]? Body)> ReadAsync(Stream stream, int maxBytes, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        if (!await FillAsync(stream, header, cancellationToken).ConfigureAwait(false))
        {
            return (FrameStatus.Ended, null);
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > maxBytes)
        {
            return (FrameStatus.BadLength, null);
        }

        var body = new byte[length];
        return await FillAsync(stream, body, cancellationToken).ConfigureAwait(false)
            ? (FrameStatus.Frame, body)
            : (FrameStatus.Ended, null);
    }

    /// <summary>The body as a JSON object, or null when it is not valid JSON, nests too deep, repeats a property or is not an object.</summary>
    public static JsonObject? Parse(byte[] body)
    {
        try
        {
            if (JsonNode.Parse(body, nodeOptions: null, DocumentOptions) is not JsonObject obj)
            {
                return null;
            }

            // Materialises the properties; a duplicate name throws here rather than later.
            _ = obj.Count;
            return obj;
        }
        catch (Exception e) when (e is JsonException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The frame for <paramref name="message"/>: length prefix and UTF-8 JSON.</summary>
    public static byte[] Encode(JsonObject message)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(message);
        var frame = new byte[json.Length + 4];
        BinaryPrimitives.WriteInt32LittleEndian(frame, json.Length);
        json.CopyTo(frame.AsSpan(4));
        return frame;
    }

    public static async Task WriteAsync(Stream stream, byte[] frame, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> FillAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            int n;
            try
            {
                n = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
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
