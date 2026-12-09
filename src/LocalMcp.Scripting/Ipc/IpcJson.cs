using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalMcp.Scripting.Ipc;

/// <summary>
/// JSON settings for host call results on the wire (<c>QueryResult</c>, <c>ExecResult</c>,
/// <c>TableInfo</c>, <c>TableDescription</c>): snake_case names, enums as strings.
/// </summary>
internal static class IpcJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.General)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) },
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        MaxDepth = IpcProtocol.MaxDepth,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };
}
