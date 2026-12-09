using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LocalMcp.Scripting.Ipc;

/// <summary>
/// Reads and writes <see cref="IpcProtocol"/> frames: a 4-byte little-endian length, then that
/// many bytes of UTF-8 JSON whose root is an object. The app uses the asynchronous members, the
/// worker the synchronous ones. Not thread-safe: one reader and one writer at a time.
/// </summary>
internal sealed class IpcChannel
{
    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = IpcProtocol.MaxDepth };

    private readonly Stream _input;
    private readonly Stream _output;
    private readonly int _maxIncomingBytes;
    private readonly byte[] _header = new byte[4];

    /// <param name="input">Stream frames are read from.</param>
    /// <param name="output">Stream frames are written to (may be the same duplex stream).</param>
    /// <param name="maxIncomingBytes">Largest frame accepted; a larger length is a violation.</param>
    public IpcChannel(Stream input, Stream output, int maxIncomingBytes)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxIncomingBytes);
        _input = input;
        _output = output;
        _maxIncomingBytes = maxIncomingBytes;
    }

    /// <summary>
    /// Reads one message. Returns null when the stream ends (also in the middle of a frame:
    /// the other side went away). Throws <see cref="IpcProtocolException"/> for a bad length,
    /// invalid JSON or a root that is not an object.
    /// </summary>
    public async ValueTask<JsonObject?> ReadAsync(CancellationToken cancellationToken)
    {
        if (!await FillAsync(_header, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var body = new byte[CheckLength(BinaryPrimitives.ReadInt32LittleEndian(_header))];
        if (!await FillAsync(body, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return Parse(body);
    }

    /// <summary>Synchronous <see cref="ReadAsync"/>.</summary>
    public JsonObject? Read()
    {
        if (!Fill(_header))
        {
            return null;
        }

        var body = new byte[CheckLength(BinaryPrimitives.ReadInt32LittleEndian(_header))];
        return Fill(body) ? Parse(body) : null;
    }

    public async ValueTask WriteAsync(JsonObject message, CancellationToken cancellationToken)
    {
        var frame = Encode(message);
        await _output.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Write(JsonObject message)
    {
        var frame = Encode(message);
        _output.Write(frame);
        _output.Flush();
    }

    /// <summary>The frame for <paramref name="message"/>: length prefix and UTF-8 JSON.</summary>
    internal static byte[] Encode(JsonObject message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var json = JsonSerializer.SerializeToUtf8Bytes(message, IpcJson.Options);
        var frame = new byte[json.Length + 4];
        BinaryPrimitives.WriteInt32LittleEndian(frame, json.Length);
        json.CopyTo(frame.AsSpan(4));
        return frame;
    }

    private int CheckLength(int length)
    {
        if (length <= 0 || length > _maxIncomingBytes)
        {
            throw new IpcProtocolException($"Frame length {length} is outside 1..{_maxIncomingBytes}.");
        }

        return length;
    }

    private static JsonObject Parse(byte[] body)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(body, nodeOptions: null, DocumentOptions);
        }
        catch (JsonException ex)
        {
            throw new IpcProtocolException("A frame is not valid JSON.", ex);
        }

        if (node is not JsonObject obj)
        {
            throw new IpcProtocolException("A frame's root is not a JSON object.");
        }

        try
        {
            // Materialises the properties; a duplicate name throws here rather than later.
            _ = obj.Count;
        }
        catch (ArgumentException ex)
        {
            throw new IpcProtocolException("A frame has a duplicate property.", ex);
        }

        return obj;
    }

    private async ValueTask<bool> FillAsync(byte[] buffer, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            int n;
            try
            {
                n = await _input.ReadAsync(buffer.AsMemory(read), cancellationToken).ConfigureAwait(false);
            }
            catch (IOException)
            {
                return false; // broken pipe: the other side is gone
            }

            if (n == 0)
            {
                return false;
            }

            read += n;
        }

        return true;
    }

    private bool Fill(byte[] buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            int n;
            try
            {
                n = _input.Read(buffer, read, buffer.Length - read);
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
