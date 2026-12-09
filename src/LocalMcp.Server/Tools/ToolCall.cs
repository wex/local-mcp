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

    /// <summary>SQL text; for the introspection tools the table or schema name the call is about.</summary>
    public string? Statement { get; init; }

    /// <summary>Parameters as a compact JSON array.</summary>
    public string? ParametersJson { get; init; }

    /// <summary>Rows returned or affected, when the tool has such a count.</summary>
    public long? RowCount { get; set; }
}
