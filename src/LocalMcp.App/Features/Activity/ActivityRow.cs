using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Features.Activity;

/// <summary>One activity entry, formatted for the list and the details pane.</summary>
internal sealed class ActivityRow
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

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

    public string Tool => Entry.Tool;

    public string Profile => Entry.Profile ?? string.Empty;

    public bool IsFailure => Entry.Error is not null;

    public string Outcome => Entry.Error?.ToWire() ?? "OK";

    public string Rows => Entry.RowCount?.ToString(CultureInfo.CurrentCulture) ?? string.Empty;

    public string Duration => string.Create(CultureInfo.CurrentCulture, $"{Entry.ElapsedMs} ms");

    /// <summary>First line of the statement, shortened for the list.</summary>
    public string StatementPreview
    {
        get
        {
            var text = Entry.Statement;
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            var oneLine = string.Join(' ', text.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));
            return oneLine.Length <= 160 ? oneLine : string.Concat(oneLine.AsSpan(0, 157), "...");
        }
    }

    public string Statement => Entry.Statement ?? string.Empty;

    /// <summary>The parameters as indented JSON, or the raw text if it does not parse.</summary>
    public string Parameters
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Entry.ParametersJson))
            {
                return string.Empty;
            }

            try
            {
                return JsonNode.Parse(Entry.ParametersJson)?.ToJsonString(Indented) ?? Entry.ParametersJson;
            }
            catch (JsonException)
            {
                return Entry.ParametersJson;
            }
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
}
