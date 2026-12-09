using System.Text.Json;
using System.Text.Json.Serialization;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Data;

/// <summary>
/// The JSON form of the result records (<see cref="QueryResult"/>, <see cref="SchemaResult"/>, ...):
/// snake_case property names (SPEC 6). The query pipeline measures <see cref="QueryLimits.MaxBytes"/>
/// with these options, so the MCP layer should serialise results with them too for the
/// sizes to match. The default encoder escapes non-ASCII text, which makes the measured
/// size an upper bound of a relaxed encoding.
/// </summary>
public static class ResultJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    /// <summary>Size in bytes of <paramref name="value"/> serialised as UTF-8 with <see cref="Options"/>.</summary>
    public static long SizeOf<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options).LongLength;

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.General)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
        };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
