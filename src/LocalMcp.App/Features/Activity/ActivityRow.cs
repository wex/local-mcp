using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Features.Activity;

/// <summary>One activity entry, formatted for the list and the details pane.</summary>
internal sealed class ActivityRow
{
    // Shown as text, never embedded in HTML: non-ASCII letters and quotes stay readable.
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public ActivityRow(ActivityEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Entry = entry;
    }

    public ActivityEntry Entry { get; }

    /// <summary>Short form for the list; <see cref="FullTime"/> in the details.</summary>
    public string Time => Entry.Timestamp.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.CurrentCulture);

    public string FullTime => Entry.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.CurrentCulture);

    public string Client => Entry.Client;

    public string SessionId => Entry.SessionId;

    /// <summary>How the session reached the app: Pipe, HTTP or Remote; empty for entries written before Wave 5.</summary>
    public string Origin => OriginText(Entry.Origin);

    public bool IsRemote => Entry.Origin == ClientOrigin.Remote;

    internal static string OriginText(ClientOrigin? origin) => origin switch
    {
        ClientOrigin.Pipe => "Pipe",
        ClientOrigin.Http => "HTTP",
        ClientOrigin.Remote => "Remote",
        _ => string.Empty,
    };

    public string Tool => Entry.Tool;

    public string Profile => Entry.Profile ?? string.Empty;

    public bool IsFailure => Entry.Error is not null;

    public string Outcome => Entry.Error?.ToWire() ?? "OK";

    public string Rows => Entry.RowCount?.ToString(CultureInfo.CurrentCulture) ?? string.Empty;

    public string Duration => string.Create(CultureInfo.CurrentCulture, $"{Entry.ElapsedMs} ms");

    /// <summary>
    /// The statement on one line, shortened for the list. A call without a statement (a table
    /// name, a path, a saved script's name) shows its arguments briefly instead:
    /// <c>table: orders, replace: true</c>.
    /// </summary>
    public string StatementPreview => Shorten(OneLine(string.IsNullOrEmpty(Entry.Statement) ? ArgumentsPreview : Entry.Statement));

    public string Statement => Entry.Statement ?? string.Empty;

    /// <summary>The parameters as indented JSON, or the raw text if it does not parse.</summary>
    public string Parameters => Pretty(Entry.ParametersJson);

    /// <summary>The call's other arguments (table, schema, path, script name) as indented JSON, or the raw text if it does not parse.</summary>
    public string Arguments => Pretty(Entry.ArgumentsJson);

    public bool HasArguments => !string.IsNullOrWhiteSpace(Entry.ArgumentsJson);

    /// <summary>The arguments as <c>name: value</c> pairs on one line (strings without quotes); the raw text if it is not a JSON object.</summary>
    public string ArgumentsPreview
    {
        get
        {
            var json = Entry.ArgumentsJson;
            if (string.IsNullOrWhiteSpace(json))
            {
                return string.Empty;
            }

            try
            {
                if (JsonNode.Parse(json) is JsonObject arguments)
                {
                    return string.Join(", ", arguments.Select(a => $"{a.Key}: {ValueText(a.Value)}"));
                }
            }
            catch (JsonException)
            {
                // Shown as stored.
            }

            return json;
        }
    }

    public string Message => Entry.Message ?? string.Empty;

    /// <summary>
    /// A <c>run_js</c> call with its source, which can be saved as a script (SPEC 9.5). Host
    /// calls made by a script (<c>run_js/query</c>, ...) hold SQL, not the script, and do not count.
    /// </summary>
    public bool CanSaveAsScript =>
        string.Equals(Entry.Tool, RunJsTool, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(Entry.Statement);

    /// <summary>The MCP tool name of <c>run_js</c> (the tool class is internal to the server).</summary>
    internal const string RunJsTool = "run_js";

    private const int MaxPreviewChars = 160;

    private static string OneLine(string text) =>
        string.Join(' ', text.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));

    private static string Shorten(string text) =>
        text.Length <= MaxPreviewChars ? text : string.Concat(text.AsSpan(0, MaxPreviewChars - 3), "...");

    private static string ValueText(JsonNode? value) =>
        value is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : value?.ToJsonString(Compact) ?? "null";

    private static string Pretty(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return string.Empty;
        }

        try
        {
            return JsonNode.Parse(json)?.ToJsonString(Indented) ?? json;
        }
        catch (JsonException)
        {
            return json;
        }
    }
}
