using LocalMcp.Server.Sessions;

namespace LocalMcp.Server.Tools;

/// <summary>
/// What a tool call is about, for the activity log. Set the descriptive fields before the
/// call runs (so a failing call is still logged with them); the body may set
/// <see cref="RowCount"/>.
/// </summary>
internal sealed class ToolCall
{
    public ToolCall(ClientSession session, string tool)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrEmpty(tool);
        Session = session;
        Tool = tool;
    }

    public ClientSession Session { get; }

    /// <summary>MCP tool name.</summary>
    public string Tool { get; }

    public string? Profile { get; init; }

    /// <summary>SQL text or script source, and nothing else; null for tools that have neither.</summary>
    public string? Statement { get; init; }

    /// <summary>Parameters as a compact JSON array.</summary>
    public string? ParametersJson { get; init; }

    /// <summary>
    /// The call's other arguments (table, schema, path, script name, ...) as a compact JSON
    /// object, built with <c>ToolArguments.ArgumentsJson</c>. Null when there are none.
    /// </summary>
    public string? ArgumentsJson { get; init; }

    /// <summary>Rows returned or affected, when the tool has such a count.</summary>
    public long? RowCount { get; set; }

    /// <summary>
    /// What the activity entry of a successful call says (e.g. that the user approved a remote
    /// write); the body may set it. A failed call's entry has the error message instead.
    /// </summary>
    public string? Note { get; set; }
}
