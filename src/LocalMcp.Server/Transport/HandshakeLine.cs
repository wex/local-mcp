using System.Text;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Server.Transport;

/// <summary>Reads and writes the single handshake line that precedes MCP traffic on a connection.</summary>
internal static class HandshakeLine
{
    /// <summary>
    /// Reads one <c>\n</c>-terminated line byte by byte, so nothing after it is consumed.
    /// Returns null at end of stream before a newline, or when the line exceeds
    /// <see cref="BridgeHandshake.MaxLineBytes"/>.
    /// </summary>
    public static async Task<string?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[BridgeHandshake.MaxLineBytes];
        var length = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length, 1), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            if (buffer[length] == (byte)'\n')
            {
                return Encoding.UTF8.GetString(buffer, 0, length).TrimEnd('\r');
            }

            length++;
            if (length == buffer.Length)
            {
                return null;
            }
        }
    }

    public static async Task WriteOkAsync(Stream stream, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(Encoding.UTF8.GetBytes(BridgeHandshake.Ok + "\n"), cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task WriteErrorAsync(Stream stream, ErrorCode code, string message, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(Encoding.UTF8.GetBytes(BridgeHandshake.FormatError(code.ToWire(), message)), cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
