using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using LocalMcp.Scripting.Ipc;

namespace LocalMcp.Scripting.Tests.Ipc;

public sealed class IpcChannelTests
{
    private static IpcChannel Reader(byte[] bytes, int max = 1024) => new(new MemoryStream(bytes), Stream.Null, max);

    private static byte[] Frame(string json) => Frame(Encoding.UTF8.GetBytes(json));

    private static byte[] Frame(byte[] body)
    {
        var frame = new byte[body.Length + 4];
        BinaryPrimitives.WriteInt32LittleEndian(frame, body.Length);
        body.CopyTo(frame, 4);
        return frame;
    }

    [Fact]
    public async Task Frames_round_trip_sync_and_async()
    {
        var ct = TestContext.Current.CancellationToken;
        var buffer = new MemoryStream();
        var writer = new IpcChannel(Stream.Null, buffer, 1024);
        var message = IpcMessage.Create(IpcProtocol.Call);
        message["sql"] = "select 'ä' -- ?";

        writer.Write(message);
        await writer.WriteAsync(IpcMessage.Create(IpcProtocol.Hello), ct);

        var reader = Reader(buffer.ToArray());
        Assert.Equal("""{"v":1,"type":"call","sql":"select 'ä' -- ?"}""", reader.Read()!.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.Equal(IpcProtocol.Hello, IpcMessage.TypeOf((await reader.ReadAsync(ct))!));
        Assert.Null(await reader.ReadAsync(ct));
    }

    [Fact]
    public void The_length_prefix_is_little_endian_and_counts_the_utf8_body()
    {
        var frame = IpcChannel.Encode(new JsonObject { ["a"] = "€" });
        Assert.Equal("{\"a\":\"" + "\\" + "u20AC\"}", Encoding.UTF8.GetString(frame, 4, frame.Length - 4)); // non-ASCII is escaped
        Assert.Equal(frame.Length - 4, BinaryPrimitives.ReadInt32LittleEndian(frame));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1025)]
    [InlineData(int.MaxValue)]
    public void A_length_outside_the_limit_is_a_violation(int length)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, length);
        Assert.Throws<IpcProtocolException>(() => Reader(bytes).Read());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("\"text\"")]
    [InlineData("""{"v":1,"type":"hello","type":"call"}""")]
    [InlineData("""{"v":1,"type":"hello"} trailing""")]
    public void A_body_that_is_not_one_json_object_is_a_violation(string body)
    {
        Assert.Throws<IpcProtocolException>(() => Reader(Frame(body)).Read());
    }

    [Fact]
    public void Nesting_beyond_the_protocol_depth_is_a_violation()
    {
        var deep = string.Concat(Enumerable.Repeat("[", IpcProtocol.MaxDepth + 1)) + string.Concat(Enumerable.Repeat("]", IpcProtocol.MaxDepth + 1));
        Assert.Throws<IpcProtocolException>(() => Reader(Frame($$"""{"x":{{deep}}}"""), 1 << 20).Read());
    }

    [Fact]
    public async Task The_end_of_the_stream_is_null_even_inside_a_frame()
    {
        var ct = TestContext.Current.CancellationToken;
        var full = Frame("""{"v":1,"type":"hello"}""");

        Assert.Null(Reader([]).Read());
        Assert.Null(Reader(full[..2]).Read());
        Assert.Null(await Reader(full[..10]).ReadAsync(ct));
    }
}
