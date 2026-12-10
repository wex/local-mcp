using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Scripting.Engine;

/// <summary>
/// The console of a failed run, carried in <see cref="LocalMcpException.Details"/> as
/// <c>{"console": "...", "console_truncated": false}</c>, so the agent sees what the script
/// printed before it failed. Nothing is added when nothing was captured.
/// </summary>
internal static class ScriptFailure
{
    public const string ConsoleField = "console";
    public const string ConsoleTruncatedField = "console_truncated";

    /// <summary>
    /// <paramref name="error"/> with the console added to its details (other details kept); the
    /// error itself when <paramref name="console"/> is empty and not truncated.
    /// </summary>
    public static LocalMcpException WithConsole(LocalMcpException error, string? console, bool truncated)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (string.IsNullOrEmpty(console) && !truncated)
        {
            return error;
        }

        var details = error.Details?.DeepClone() as JsonObject ?? [];
        details[ConsoleField] = console ?? string.Empty;
        details[ConsoleTruncatedField] = truncated;
        return new LocalMcpException(error.Code, error.Message, error.InnerException) { Details = details };
    }

    /// <summary>The console in <paramref name="error"/>'s details, or null when it carries none.</summary>
    public static (string Console, bool Truncated)? ReadConsole(LocalMcpException error)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (error.Details is not { } details
            || !details.TryGetPropertyValue(ConsoleField, out var node)
            || node is not JsonValue value
            || value.GetValueKind() != JsonValueKind.String)
        {
            return null;
        }

        var truncated = details.TryGetPropertyValue(ConsoleTruncatedField, out var flag)
            && flag is JsonValue f
            && f.GetValueKind() == JsonValueKind.True;
        return (value.GetValue<string>(), truncated);
    }
}
