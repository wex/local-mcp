using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Scripting.Ipc;

/// <summary>
/// Builds <see cref="IpcProtocol"/> messages and reads their fields strictly: a missing field,
/// a field of the wrong JSON type or an unexpected field is an <see cref="IpcProtocolException"/>.
/// </summary>
internal static class IpcMessage
{
    private static readonly Dictionary<string, ErrorCode> CodesByWire =
        Enum.GetValues<ErrorCode>().ToDictionary(c => c.ToWire(), StringComparer.Ordinal);

    /// <summary>A new message of <paramref name="type"/> with the protocol version set.</summary>
    public static JsonObject Create(string type) => new()
    {
        [IpcProtocol.VersionField] = IpcProtocol.Version,
        [IpcProtocol.TypeField] = type,
    };

    /// <summary>
    /// Checks the version and that every property is one of <paramref name="allowed"/> (plus
    /// <c>v</c> and <c>type</c>), and returns the message type.
    /// </summary>
    public static string TypeOf(JsonObject message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!message.TryGetPropertyValue(IpcProtocol.VersionField, out var v)
            || v is not JsonValue version
            || version.GetValueKind() != JsonValueKind.Number
            || !version.TryGetValue<int>(out var number)
            || number != IpcProtocol.Version)
        {
            throw new IpcProtocolException($"The message is not protocol version {IpcProtocol.Version}.");
        }

        return RequiredString(message, IpcProtocol.TypeField);
    }

    /// <summary>Throws when <paramref name="message"/> has a property outside <paramref name="allowed"/>, <c>v</c> and <c>type</c>.</summary>
    public static void AllowOnly(JsonObject message, params string[] allowed)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(allowed);
        foreach (var (name, _) in message)
        {
            if (name is not (IpcProtocol.VersionField or IpcProtocol.TypeField) && Array.IndexOf(allowed, name) < 0)
            {
                throw new IpcProtocolException($"Unexpected property '{Shorten(name)}'.");
            }
        }
    }

    public static string RequiredString(JsonObject message, string name) =>
        OptionalString(message, name) ?? throw new IpcProtocolException($"Property '{name}' is missing or null.");

    /// <summary>A string property; null when absent or JSON null.</summary>
    public static string? OptionalString(JsonObject message, string name)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!message.TryGetPropertyValue(name, out var node) || node is null)
        {
            return null;
        }

        if (node is JsonValue value && value.GetValueKind() == JsonValueKind.String)
        {
            return value.GetValue<string>();
        }

        throw new IpcProtocolException($"Property '{name}' is not a string.");
    }

    public static long RequiredInteger(JsonObject message, string name)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.TryGetPropertyValue(name, out var node)
            && node is JsonValue value
            && value.GetValueKind() == JsonValueKind.Number
            && value.TryGetValue<long>(out var number))
        {
            return number;
        }

        throw new IpcProtocolException($"Property '{name}' is not an integer.");
    }

    public static bool RequiredBoolean(JsonObject message, string name)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.TryGetPropertyValue(name, out var node) && node is JsonValue value)
        {
            switch (value.GetValueKind())
            {
                case JsonValueKind.True:
                    return true;
                case JsonValueKind.False:
                    return false;
            }
        }

        throw new IpcProtocolException($"Property '{name}' is not a boolean.");
    }

    /// <summary>An array property; an empty array when absent.</summary>
    public static JsonArray OptionalArray(JsonObject message, string name)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!message.TryGetPropertyValue(name, out var node))
        {
            return [];
        }

        return node as JsonArray ?? throw new IpcProtocolException($"Property '{name}' is not an array.");
    }

    public static JsonObject RequiredObject(JsonObject message, string name)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.TryGetPropertyValue(name, out var node) && node is JsonObject obj)
        {
            return obj;
        }

        throw new IpcProtocolException($"Property '{name}' is not an object.");
    }

    /// <summary>The value of property <paramref name="name"/>, detached from the message (null when absent).</summary>
    public static JsonNode? Detach(JsonObject message, string name)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!message.TryGetPropertyValue(name, out var node))
        {
            return null;
        }

        message.Remove(name);
        return node;
    }

    /// <summary><c>{"code": "...", "message": "..."}</c>.</summary>
    public static JsonObject Error(ErrorCode code, string message) => new()
    {
        ["code"] = code.ToWire(),
        ["message"] = message,
    };

    /// <summary>Reads an error object written by <see cref="Error"/>.</summary>
    public static (ErrorCode Code, string Message) ReadError(JsonObject error)
    {
        ArgumentNullException.ThrowIfNull(error);
        foreach (var (name, _) in error)
        {
            if (name is not ("code" or "message"))
            {
                throw new IpcProtocolException($"Unexpected property '{Shorten(name)}' in an error.");
            }
        }

        return (ParseCode(RequiredString(error, "code")), RequiredString(error, "message"));
    }

    public static ErrorCode ParseCode(string wire) =>
        CodesByWire.TryGetValue(wire, out var code) ? code : throw new IpcProtocolException($"Unknown error code '{Shorten(wire)}'.");

    /// <summary>Shortens text from the other side before it goes into an exception message.</summary>
    internal static string Shorten(string text) => text.Length <= 64 ? text : string.Concat(text.AsSpan(0, 64), "...");
}
