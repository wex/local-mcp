using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools;

/// <summary>
/// Safety net around every discovered tool. Tools return their own SPEC 6 results through
/// <see cref="ToolExecutor"/>, but when the SDK cannot bind the arguments (a required one is
/// missing, or one has the wrong JSON type) the tool method never runs and the SDK would
/// answer with a bare "An error occurred" text. This wrapper turns that into a <c>USAGE</c>
/// error (or <c>PAUSED</c> while paused) in the SPEC 6 shape, and records it in the activity
/// log like every other call.
/// </summary>
internal sealed partial class ToolErrorGuard : DelegatingMcpServerTool
{
    public ToolErrorGuard(McpServerTool innerTool)
        : base(innerTool)
    {
    }

    public override async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            var result = await base.InvokeAsync(request, cancellationToken).ConfigureAwait(false);
            if (result.IsError != true || result.StructuredContent is not null)
            {
                return result;
            }

            // An error the SDK produced itself; its text is generic and safe to pass on.
            var text = string.Join(" ", result.Content.OfType<TextContentBlock>().Select(b => b.Text));
            return await FailAsync(request, ErrorCode.Usage, text).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or FormatException or InvalidCastException)
        {
            // Argument binding failures: missing required argument, wrong JSON type.
            return await FailAsync(request, ErrorCode.Usage, ex.Message).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or McpProtocolException))
        {
            var services = request.Services ?? request.Server.Services;
            var logger = services?.GetService<ILogger<ToolErrorGuard>>();
            if (logger is not null)
            {
                LogUnexpected(logger, ex, ProtocolTool.Name);
            }

            return await FailAsync(request, ErrorCode.Internal, ToolExecutor.InternalMessage).ConfigureAwait(false);
        }
    }

    private async Task<CallToolResult> FailAsync(RequestContext<CallToolRequestParams> request, ErrorCode code, string detail)
    {
        var tool = ProtocolTool.Name;
        var services = request.Services ?? request.Server.Services;
        string message;
        if (services?.GetService<IPauseState>()?.IsPaused == true)
        {
            (code, message) = (ErrorCode.Paused, ToolExecutor.PausedMessage);
        }
        else if (code == ErrorCode.Usage)
        {
            message = DescribeArgumentProblem(ProtocolTool.InputSchema, request.Params?.Arguments)
                ?? $"Invalid arguments for {tool}: {detail} Check the argument names and types against the tool's input schema.";
        }
        else
        {
            message = detail;
        }

        var session = services?.GetService<ClientSession>();
        var executor = services?.GetService<ToolExecutor>();
        if (session is not null && executor is not null)
        {
            session.ObserveClientInfo(request.Server.ClientInfo);
            var arguments = request.Params?.Arguments;
            var call = new ToolCall(session, tool)
            {
                Profile = StringArgument(arguments, "profile"),
                Statement = StringArgument(arguments, "sql") ?? StringArgument(arguments, "script"),
                // run_js and run_saved_script log their 'args' as the parameters, like the tools do.
                ParametersJson = arguments is not null && (arguments.TryGetValue("params", out var p) || arguments.TryGetValue("args", out p)) ? p.GetRawText() : null,
                ArgumentsJson = ToolArguments.ArgumentsJson(arguments, "profile", "sql", "script", "params", "args"),
            };
            await executor.RecordFailureAsync(call, code, message).ConfigureAwait(false);
        }

        return ToolResults.Error(code, message);
    }

    /// <summary>
    /// Finds the first missing required argument or argument of the wrong JSON type by the
    /// tool's input schema, and describes it in words; null when nothing is found.
    /// </summary>
    internal static string? DescribeArgumentProblem(JsonElement inputSchema, IDictionary<string, JsonElement>? arguments)
    {
        if (inputSchema.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (inputSchema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
        {
            foreach (var name in required.EnumerateArray().Select(r => r.GetString()).OfType<string>())
            {
                if (arguments is null || !arguments.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null)
                {
                    return $"The argument '{name}' is required.";
                }
            }
        }

        if (arguments is null || !inputSchema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var (name, value) in arguments)
        {
            if (!properties.TryGetProperty(name, out var property) || !property.TryGetProperty("type", out var type))
            {
                continue;
            }

            var allowed = type.ValueKind == JsonValueKind.Array
                ? type.EnumerateArray().Select(t => t.GetString()).OfType<string>().ToList()
                : type.GetString() is { } single ? [single] : [];
            if (allowed.Count > 0 && !allowed.Any(t => Matches(t, value)))
            {
                var expected = string.Join(" or ", allowed.Where(t => t != "null"));
                return $"The argument '{name}' must be {Article(expected)}{expected}, not {JsonKindName(value)}.";
            }
        }

        return null;
    }

    private static bool Matches(string schemaType, JsonElement value) => schemaType switch
    {
        "string" => value.ValueKind == JsonValueKind.String,
        "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
        "number" => value.ValueKind == JsonValueKind.Number,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "array" => value.ValueKind == JsonValueKind.Array,
        "object" => value.ValueKind == JsonValueKind.Object,
        "null" => value.ValueKind == JsonValueKind.Null,
        _ => true,
    };

    private static string Article(string word) => word.Length > 0 && "aeiou".Contains(word[0], StringComparison.Ordinal) ? "an " : "a ";

    private static string JsonKindName(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => "a string",
        JsonValueKind.Number => "a number",
        JsonValueKind.True or JsonValueKind.False => "a boolean",
        JsonValueKind.Array => "an array",
        JsonValueKind.Object => "an object",
        _ => "null",
    };

    private static string? StringArgument(IDictionary<string, JsonElement>? arguments, string name) =>
        arguments is not null && arguments.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    [LoggerMessage(Level = LogLevel.Error, Message = "Tool {Tool} failed outside the tool executor.")]
    private static partial void LogUnexpected(ILogger logger, Exception exception, string tool);
}
