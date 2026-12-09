using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace LocalMcp.Core.Tests.Data.Postgres;

/// <summary>
/// Just enough of the PostgreSQL v3 wire protocol to drive Npgsql without a server: it
/// accepts a connection (optionally asking for a cleartext password), records the startup
/// parameters and every statement and parameter Npgsql sends, and answers each statement
/// with a canned binary result or error. Clients must connect with
/// <see cref="ConnectionString"/>, which turns off TLS, type loading and pooling.
/// </summary>
/// <remarks>
/// This checks what the driver asks Npgsql to put on the wire and how it reads binary
/// values Npgsql decodes; it says nothing about how a real server reacts. The Testcontainers
/// tests cover that.
/// </remarks>
internal sealed class FakePostgresServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _acceptLoop;
    private readonly ConcurrentDictionary<string, Func<Response>> _responses = new(StringComparer.Ordinal);

    public FakePostgresServer()
    {
        _listener.Start();
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Connection string (without password) that works with this server.</summary>
    public string ConnectionString =>
        $"Host=127.0.0.1;Port={Port};Username=tester;Database=fake;SSL Mode=Disable;GSS Encryption Mode=Disable;" +
        "Server Compatibility Mode=NoTypeLoading;Pooling=false;Timeout=10";

    /// <summary>When set, the server asks for a cleartext password and fails authentication unless it matches.</summary>
    public string? RequirePassword { get; set; }

    public ConcurrentQueue<IReadOnlyDictionary<string, string>> Startups { get; } = new();

    public ConcurrentQueue<string> Passwords { get; } = new();

    public ConcurrentQueue<string> Statements { get; } = new();

    public ConcurrentQueue<BoundParameter> Parameters { get; } = new();

    /// <summary>Answers <paramref name="sql"/> with one row of binary values.</summary>
    public void Respond(string sql, params Column[] columns) => _responses[sql] = () => new Response(columns, null);

    /// <summary>Answers <paramref name="sql"/> with an ErrorResponse.</summary>
    public void Fail(string sql, string sqlState, string message) => _responses[sql] = () => new Response([], (sqlState, message));

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }

        _stop.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                using (client)
                {
                    try
                    {
                        await ServeAsync(client.GetStream()).ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or EndOfStreamException)
                    {
                    }
                }
            });
        }
    }

    private async Task ServeAsync(NetworkStream stream)
    {
        var ct = _stop.Token;

        // Startup, after refusing any SSL or GSS encryption request.
        Dictionary<string, string> startup;
        while (true)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(await ReadExactAsync(stream, 4, ct).ConfigureAwait(false));
            var body = await ReadExactAsync(stream, length - 4, ct).ConfigureAwait(false);
            var code = BinaryPrimitives.ReadInt32BigEndian(body);
            if (code is 80877103 or 80877104)
            {
                await stream.WriteAsync("N"u8.ToArray(), ct).ConfigureAwait(false);
                continue;
            }

            startup = ParseStartup(body.AsSpan(4));
            Startups.Enqueue(startup);
            break;
        }

        var output = new MessageWriter();
        if (RequirePassword is not null)
        {
            output.Message('R', w => w.Int32(3));
            await output.FlushAsync(stream, ct).ConfigureAwait(false);
            var (type, body) = await ReadMessageAsync(stream, ct).ConfigureAwait(false);
            var password = type == 'p' ? Encoding.UTF8.GetString(body.AsSpan(0, body.Length - 1)) : string.Empty;
            Passwords.Enqueue(password);
            if (password != RequirePassword)
            {
                output.Error("28P01", $"password authentication failed for user \"{startup.GetValueOrDefault("user")}\"");
                await output.FlushAsync(stream, ct).ConfigureAwait(false);
                return;
            }
        }

        output.Message('R', w => w.Int32(0));
        foreach (var (key, value) in new Dictionary<string, string>
        {
            ["server_version"] = "17.0",
            ["server_encoding"] = "UTF8",
            ["client_encoding"] = "UTF8",
            ["DateStyle"] = "ISO, MDY",
            ["TimeZone"] = "UTC",
            ["integer_datetimes"] = "on",
            ["standard_conforming_strings"] = "on",
        })
        {
            output.Message('S', w => w.CString(key).CString(value));
        }

        output.Message('K', w => w.Int32(4242).Int32(1));
        var status = 'I';
        output.Message('Z', w => w.Byte((byte)status));
        await output.FlushAsync(stream, ct).ConfigureAwait(false);

        string? sql = null;
        uint[] pendingOids = [];
        short[] resultFormats = [];
        Response? response = null;
        var failed = false;
        while (true)
        {
            var (type, body) = await ReadMessageAsync(stream, ct).ConfigureAwait(false);
            var reader = new MessageReader(body);
            switch (type)
            {
                case 'X':
                    return;

                case 'Q':
                {
                    var text = reader.CString();
                    Statements.Enqueue(text);
                    status = NextStatus(status, text);
                    output.Message('C', w => w.CString("OK"));
                    output.Message('Z', w => w.Byte((byte)status));
                    await output.FlushAsync(stream, ct).ConfigureAwait(false);
                    break;
                }

                case 'P':
                {
                    if (failed)
                    {
                        break;
                    }

                    reader.CString();
                    sql = reader.CString();
                    Statements.Enqueue(sql);
                    var count = reader.Int16();
                    var oids = new uint[count];
                    for (var i = 0; i < count; i++)
                    {
                        oids[i] = (uint)reader.Int32();
                    }

                    pendingOids = oids;
                    output.Message('1', _ => { });
                    break;
                }

                case 'B':
                {
                    if (failed)
                    {
                        break;
                    }

                    reader.CString();
                    reader.CString();
                    var formatCount = reader.Int16();
                    var formats = new short[formatCount];
                    for (var i = 0; i < formatCount; i++)
                    {
                        formats[i] = reader.Int16();
                    }

                    var count = reader.Int16();
                    for (var i = 0; i < count; i++)
                    {
                        var length = reader.Int32();
                        var value = length < 0 ? null : reader.Bytes(length);
                        var format = formatCount == 0 ? (short)0 : formatCount == 1 ? formats[0] : formats[i];
                        var oid = i < pendingOids.Length ? pendingOids[i] : 0;
                        Parameters.Enqueue(new BoundParameter(oid, format, value));
                    }

                    var resultCount = reader.Int16();
                    resultFormats = new short[resultCount];
                    for (var i = 0; i < resultCount; i++)
                    {
                        resultFormats[i] = reader.Int16();
                    }

                    response = sql is not null && _responses.TryGetValue(sql, out var make) ? make() : null;
                    output.Message('2', _ => { });
                    break;
                }

                case 'D':
                {
                    if (failed)
                    {
                        break;
                    }

                    if (response?.Error is { } error)
                    {
                        output.Error(error.SqlState, error.Message);
                        failed = true;
                        break;
                    }

                    if (response is null || response.Columns.Length == 0)
                    {
                        output.Message('n', _ => { });
                        break;
                    }

                    var columns = response.Columns;
                    output.Message('T', w =>
                    {
                        w.Int16((short)columns.Length);
                        for (var i = 0; i < columns.Length; i++)
                        {
                            var format = resultFormats.Length == 0 ? (short)0 : resultFormats.Length == 1 ? resultFormats[0] : resultFormats[i];
                            w.CString(columns[i].Name).Int32(0).Int16(0).Int32((int)columns[i].Oid).Int16(-1).Int32(-1).Int16(format);
                        }
                    });
                    break;
                }

                case 'E':
                {
                    if (failed)
                    {
                        break;
                    }

                    if (response is { Columns.Length: > 0 } r)
                    {
                        output.Message('D', w =>
                        {
                            w.Int16((short)r.Columns.Length);
                            foreach (var column in r.Columns)
                            {
                                if (column.Value is null)
                                {
                                    w.Int32(-1);
                                }
                                else
                                {
                                    w.Int32(column.Value.Length).Raw(column.Value);
                                }
                            }
                        });
                        output.Message('C', w => w.CString("SELECT 1"));
                    }
                    else
                    {
                        status = NextStatus(status, sql ?? string.Empty);
                        output.Message('C', w => w.CString("OK"));
                    }

                    break;
                }

                case 'S':
                    if (failed && status == 'T')
                    {
                        status = 'E';
                    }

                    failed = false;
                    response = null;
                    output.Message('Z', w => w.Byte((byte)status));
                    await output.FlushAsync(stream, ct).ConfigureAwait(false);
                    break;

                case 'C':
                    output.Message('3', _ => { });
                    break;

                case 'H':
                    await output.FlushAsync(stream, ct).ConfigureAwait(false);
                    break;
            }
        }
    }

    private static char NextStatus(char status, string sql)
    {
        var text = sql.TrimStart();
        if (text.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase))
        {
            return 'T';
        }

        return text.StartsWith("COMMIT", StringComparison.OrdinalIgnoreCase) || text.StartsWith("ROLLBACK", StringComparison.OrdinalIgnoreCase)
            ? 'I'
            : status;
    }

    private static Dictionary<string, string> ParseStartup(ReadOnlySpan<byte> body)
    {
        var parts = Encoding.UTF8.GetString(body).Split('\0');
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < parts.Length && parts[i].Length > 0; i += 2)
        {
            result[parts[i]] = parts[i + 1];
        }

        return result;
    }

    private static async Task<(char Type, byte[] Body)> ReadMessageAsync(Stream stream, CancellationToken ct)
    {
        var header = await ReadExactAsync(stream, 5, ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
        return ((char)header[0], await ReadExactAsync(stream, length - 4, ct).ConfigureAwait(false));
    }

    private static async Task<byte[]> ReadExactAsync(Stream stream, int count, CancellationToken ct)
    {
        var buffer = new byte[count];
        await stream.ReadExactlyAsync(buffer, ct).ConfigureAwait(false);
        return buffer;
    }

    internal sealed record Column(string Name, uint Oid, byte[]? Value);

    internal sealed record BoundParameter(uint Oid, short Format, byte[]? Value);

    private sealed record Response(Column[] Columns, (string SqlState, string Message)? Error);

    private sealed class MessageReader(byte[] body)
    {
        private int _position;

        public string CString()
        {
            var end = Array.IndexOf(body, (byte)0, _position);
            var text = Encoding.UTF8.GetString(body, _position, end - _position);
            _position = end + 1;
            return text;
        }

        public short Int16()
        {
            var value = BinaryPrimitives.ReadInt16BigEndian(body.AsSpan(_position));
            _position += 2;
            return value;
        }

        public int Int32()
        {
            var value = BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(_position));
            _position += 4;
            return value;
        }

        public byte[] Bytes(int count)
        {
            var value = body.AsSpan(_position, count).ToArray();
            _position += count;
            return value;
        }
    }

    private sealed class MessageWriter
    {
        private readonly System.Buffers.ArrayBufferWriter<byte> _pending = new();

        public void Message(char type, Action<Payload> write)
        {
            var payload = new Payload();
            write(payload);
            var bytes = payload.ToArray();
            _pending.Write<byte>([(byte)type]);
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length + 4);
            _pending.Write(length);
            _pending.Write(bytes);
        }

        public void Error(string sqlState, string message) => Message('E', w => w
            .Byte((byte)'S').CString("ERROR")
            .Byte((byte)'V').CString("ERROR")
            .Byte((byte)'C').CString(sqlState)
            .Byte((byte)'M').CString(message)
            .Byte(0));

        public async Task FlushAsync(Stream stream, CancellationToken ct)
        {
            await stream.WriteAsync(_pending.WrittenMemory, ct).ConfigureAwait(false);
            _pending.ResetWrittenCount();
        }
    }

    internal sealed class Payload
    {
        private readonly System.Buffers.ArrayBufferWriter<byte> _buffer = new();

        public Payload Byte(byte value)
        {
            _buffer.Write<byte>([value]);
            return this;
        }

        public Payload Int16(short value)
        {
            Span<byte> b = stackalloc byte[2];
            BinaryPrimitives.WriteInt16BigEndian(b, value);
            _buffer.Write(b);
            return this;
        }

        public Payload Int32(int value)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(b, value);
            _buffer.Write(b);
            return this;
        }

        public Payload Int64(long value)
        {
            Span<byte> b = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(b, value);
            _buffer.Write(b);
            return this;
        }

        public Payload CString(string value)
        {
            _buffer.Write(Encoding.UTF8.GetBytes(value).AsSpan());
            _buffer.Write<byte>([(byte)0]);
            return this;
        }

        public Payload Raw(byte[] value)
        {
            _buffer.Write(value.AsSpan());
            return this;
        }

        public byte[] ToArray() => _buffer.WrittenSpan.ToArray();
    }

    /// <summary>Builds a binary value with the same writer the server uses.</summary>
    public static byte[] Binary(Action<Payload> write)
    {
        var payload = new Payload();
        write(payload);
        return payload.ToArray();
    }
}
