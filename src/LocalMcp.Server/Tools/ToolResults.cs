using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LocalMcp.Core.Contracts;
using ModelContextProtocol.Protocol;

namespace LocalMcp.Server.Tools;

/// <summary>Builds tool results in the SPEC 6 shape: structured content plus the same JSON as text.</summary>
internal static class ToolResults
{
    /// <summary>snake_case property names, enums as snake_case strings, null properties left out.</summary>
    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.General)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DictionaryKeyPolicy = null,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    /// <summary>A successful result whose structured content is <paramref name="value"/> serialised with <see cref="JsonOptions"/>.</summary>
    public static CallToolResult Success<T>(T value)
    {
        var element = JsonSerializer.SerializeToElement(value, JsonOptions);
        return Create(element, isError: false);
    }

    /// <summary>
    /// An error result: <c>{"error": {"code": "...", "message": "...", "details": {...}}}</c> with
    /// <c>isError</c> set. <c>details</c> (<see cref="LocalMcpException.Details"/>, e.g. a failed
    /// script's console) is left out when there are none.
    /// </summary>
    public static CallToolResult Error(ErrorCode code, string message, JsonObject? details = null)
    {
        var error = new JsonObject
        {
            ["code"] = code.ToWire(),
            ["message"] = message,
        };
        if (details is { Count: > 0 })
        {
            error["details"] = details.DeepClone();
        }

        var node = new JsonObject { ["error"] = error };
        return Create(JsonSerializer.SerializeToElement(node, JsonOptions), isError: true);
    }

    private static CallToolResult Create(JsonElement structured, bool isError) => new()
    {
        IsError = isError,
        StructuredContent = structured,
        Content = [new TextContentBlock { Text = structured.GetRawText() }],
    };
}
