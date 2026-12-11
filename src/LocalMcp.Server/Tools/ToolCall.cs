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

    /// <summary>The profile, or for the API tools the API source (PLAN 7g); the body may replace the agent's spelling with the canonical name.</summary>
    public string? Profile { get; set; }

    /// <summary>
    /// SQL text or script source, and nothing else; null for tools that have neither. The API tools
    /// (PLAN 7g) put the method and URL here, or the GraphQL document; the body may replace the
    /// agent's path with the checked URL once the API source is known.
    /// </summary>
    public string? Statement { get; set; }

    /// <summary>Parameters as a compact JSON array.</summary>
    public string? ParametersJson { get; init; }

    /// <summary>
    /// The call's other arguments (table, schema, path, script name, ...) as a compact JSON
    /// object, built with <c>ToolArguments.ArgumentsJson</c>. Null when there are none. The body
    /// may add what it learns (a Python run's packages, exit code and approval, PLAN 7h).
    /// </summary>
    public string? ArgumentsJson { get; set; }

    /// <summary>Rows returned or affected, when the tool has such a count.</summary>
    public long? RowCount { get; set; }

    /// <summary>The HTTP status an API answered with (PLAN 7g), for the API tools; the body sets it.</summary>
    public int? HttpStatus { get; set; }

    /// <summary>
    /// What the activity entry of a successful call says (e.g. that the user approved a remote
    /// write); the body may set it. A failed call's entry has the error message instead.
    /// </summary>
    public string? Note { get; set; }
}
