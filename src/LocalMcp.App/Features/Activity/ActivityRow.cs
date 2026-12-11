using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Features.Activity;

/// <summary>One activity entry, formatted for the list and the details pane.</summary>
internal sealed class ActivityRow
{
    // Shown as text, never embedded in HTML: non-ASCII letters and quotes stay readable.
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // The arguments parsed once, for the Python run's details.
    private JsonObject? _arguments;
    private bool _argumentsRead;

    public ActivityRow(ActivityEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Entry = entry;
    }

    public ActivityEntry Entry { get; }

    /// <summary>Date and time in the user's regional format, for the list; <see cref="FullTime"/> in the details.</summary>
    public string Time => Entry.Timestamp.ToLocalTime().ToString("G", CultureInfo.CurrentCulture);

    /// <summary>The time with milliseconds, in the user's regional format.</summary>
    public string FullTime => Entry.Timestamp.ToLocalTime().ToString(WithMilliseconds(CultureInfo.CurrentCulture), CultureInfo.CurrentCulture);

    public string Client => Entry.Client;

    public string SessionId => Entry.SessionId;

    /// <summary>How the session reached the app: Pipe, HTTP or Remote; empty for entries written before Wave 5.</summary>
    public string Origin => OriginText(Entry.Origin);

    public bool IsRemote => Entry.Origin == ClientOrigin.Remote;

    internal static string OriginText(ClientOrigin? origin) => origin switch
    {
        ClientOrigin.Pipe => T.Get("Activity.OriginPipe"),
        ClientOrigin.Http => T.Get("Activity.OriginHttp"),
        ClientOrigin.Remote => T.Get("Activity.OriginRemote"),
        _ => string.Empty,
    };

    public string Tool => Entry.Tool;

    /// <summary>The profile, or the API source of an API call (PLAN 7g).</summary>
    public string Profile => Entry.Profile ?? string.Empty;

    /// <summary>The HTTP status the API answered with; empty for other tools and entries written before Wave 9.</summary>
    public string HttpStatus => Entry.HttpStatus?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    public bool HasHttpStatus => Entry.HttpStatus is not null;

    /// <summary>"HTTP 404" for the details line; empty without a status.</summary>
    public string HttpStatusText => Entry.HttpStatus is { } status ? T.Format("Activity.HttpStatusText", status.ToString(CultureInfo.InvariantCulture)) : string.Empty;

    /// <summary>
    /// A call to an API source (PLAN 7g): one with an HTTP status, an API tool (<c>api_get</c>,
    /// <c>api_request</c>, <c>graphql</c>, <c>api_describe</c>, <c>list_apis</c>), a script's API
    /// call (<c>run_js/api_get</c>, ...) or a workspace load from an API. Its statement is the
    /// request (method and URL, or a GraphQL document) and its parameters the body or variables.
    /// </summary>
    public bool IsApi => Entry.HttpStatus is not null || IsApiTool(Entry.Tool) || IsApiLoad;

    /// <summary>A GraphQL call: its statement is a document and its parameters the variables.</summary>
    public bool IsGraphQl => Method(Entry.Tool).Contains("graphql", StringComparison.OrdinalIgnoreCase);

    /// <summary>The heading of <see cref="Statement"/> in the details: statement, request, GraphQL document or Python source.</summary>
    public string StatementLabel =>
        IsPythonRun ? T.Get("Activity.PythonSource")
        : IsGraphQl ? T.Get("Activity.GraphQlDocument")
        : IsApi ? T.Get("Activity.Request")
        : T.Get("Activity.Statement");

    /// <summary>The heading of <see cref="Parameters"/> in the details: parameters, body, variables or a Python run's arguments.</summary>
    public string ParametersLabel =>
        IsPythonRun ? T.Get("Activity.ScriptArgs")
        : IsGraphQl ? T.Get("Activity.Variables")
        : IsApi ? T.Get("Activity.Body")
        : T.Get("Activity.Parameters");

    /// <summary>
    /// A Python run (PLAN 7h): a <c>run_python</c> call, or a <c>run_saved_script</c> call of a
    /// Python script (its arguments carry the Python version, the packages or the exit code).
    /// Its host calls (<c>run_python/query</c>, ...) are SQL or API entries, not runs.
    /// </summary>
    public bool IsPythonRun =>
        string.Equals(Entry.Tool, RunPythonTool, StringComparison.Ordinal)
        || (string.Equals(Entry.Tool, RunSavedScriptTool, StringComparison.Ordinal)
            && ArgumentsObject is { } arguments
            && (arguments.ContainsKey("python") || arguments.ContainsKey("packages") || arguments.ContainsKey("exit_code")));

    /// <summary>The packages a Python run declared; null when the entry does not say.</summary>
    public IReadOnlyList<string>? PythonPackages => ArgumentsObject?["packages"] is JsonArray packages
        ? packages.Select(ValueText).ToList()
        : null;

    /// <summary>The Python version of a run; null when the entry does not say.</summary>
    public string? PythonVersion => ArgumentsObject?["python"] is JsonValue version ? ValueText(version) : null;

    /// <summary>The Python process's exit code; null when the entry does not say (e.g. it never started).</summary>
    public int? ExitCode => ArgumentsObject?["exit_code"] is JsonValue code && code.TryGetValue<int>(out var exit) ? exit : null;

    /// <summary>How the run was approved: <c>once</c>, <c>session</c> or <c>saved</c>; null when the entry does not say.</summary>
    public string? Approval => ArgumentsObject?["approval"] is JsonValue approval ? ValueText(approval) : null;

    /// <summary>
    /// A Python run on one line for the details: packages, Python version, exit code and how it
    /// was approved, each only when the entry records it; empty for other entries.
    /// </summary>
    public string PythonSummary
    {
        get
        {
            if (!IsPythonRun)
            {
                return string.Empty;
            }

            var parts = new List<string>();
            if (PythonPackages is { } packages)
            {
                parts.Add(T.Format("Activity.PythonPackages", packages.Count > 0 ? string.Join(", ", packages) : T.Get("Activity.PythonNoPackages")));
            }

            if (PythonVersion is { } version)
            {
                parts.Add(T.Format("Activity.PythonVersion", version));
            }

            if (ExitCode is { } exit)
            {
                parts.Add(T.Format("Activity.ExitCode", exit.ToString(CultureInfo.CurrentCulture)));
            }

            if (Approval is { } approval)
            {
                parts.Add(approval switch
                {
                    "once" => T.Get("Activity.ApprovedOnce"),
                    "session" => T.Get("Activity.ApprovedForSession"),
                    "saved" => T.Get("Activity.ApprovedSaved"),
                    _ => T.Format("Activity.ApprovedOther", approval),
                });
            }

            return string.Join("  ·  ", parts);
        }
    }

    public bool HasPythonSummary => PythonSummary.Length > 0;

    public bool IsFailure => Entry.Error is not null;

    /// <summary>The error code as agents see it (never translated), or OK.</summary>
    public string Outcome => Entry.Error?.ToWire() ?? T.Get("Activity.OutcomeOk");

    public string Rows => Entry.RowCount?.ToString(CultureInfo.CurrentCulture) ?? string.Empty;

    public string Duration => T.Format("Activity.Milliseconds", Entry.ElapsedMs);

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
    /// A <c>run_js</c> or <c>run_python</c> call with its source, which can be saved as a script
    /// (SPEC 9.5, PLAN 7h). Host calls made by a script (<c>run_js/query</c>, ...) hold SQL, not
    /// the script, and do not count.
    /// </summary>
    public bool CanSaveAsScript =>
        (string.Equals(Entry.Tool, RunJsTool, StringComparison.Ordinal) || string.Equals(Entry.Tool, RunPythonTool, StringComparison.Ordinal))
        && !string.IsNullOrWhiteSpace(Entry.Statement);

    /// <summary>The language of the source "Save as script" hands over.</summary>
    public ScriptLanguage ScriptLanguage =>
        string.Equals(Entry.Tool, RunPythonTool, StringComparison.Ordinal) ? ScriptLanguage.Python : ScriptLanguage.JavaScript;

    /// <summary>The MCP tool name of <c>run_js</c> (the tool class is internal to the server).</summary>
    internal const string RunJsTool = "run_js";

    /// <summary>The MCP tool name of <c>run_python</c> (PLAN 7h).</summary>
    internal const string RunPythonTool = "run_python";

    /// <summary>The MCP tool name of <c>run_saved_script</c>.</summary>
    internal const string RunSavedScriptTool = "run_saved_script";

    private const int MaxPreviewChars = 160;

    /// <summary>The API tools of PLAN 7g, by their MCP names.</summary>
    private static readonly HashSet<string> ApiTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "api_get", "api_request", "graphql", "api_describe", "list_apis",
    };

    /// <summary>The tool, or for a script's host call (<c>run_js/api_get</c>) the call after the slash.</summary>
    private static string Method(string tool) => tool.LastIndexOf('/') is >= 0 and var slash ? tool[(slash + 1)..] : tool;

    // A script's API call is "<tool>/<call>" with the call named after the tool (api_get) or the host function (api.get, api.graphql).
    private static bool IsApiTool(string tool)
    {
        var method = Method(tool);
        return ApiTools.Contains(method)
            || (method.Length < tool.Length
                && (method.StartsWith("api", StringComparison.OrdinalIgnoreCase) || method.Contains("graphql", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>The arguments as a JSON object, or null when there are none or they are not one.</summary>
    private JsonObject? ArgumentsObject
    {
        get
        {
            if (_argumentsRead)
            {
                return _arguments;
            }

            _argumentsRead = true;
            if (!string.IsNullOrWhiteSpace(Entry.ArgumentsJson))
            {
                try
                {
                    _arguments = JsonNode.Parse(Entry.ArgumentsJson) as JsonObject;
                }
                catch (JsonException)
                {
                    _arguments = null;
                }
            }

            return _arguments;
        }
    }

    /// <summary>A <c>workspace_load</c> whose arguments name an API source (<c>api</c>) rather than a profile.</summary>
    private bool IsApiLoad
    {
        get
        {
            if (!string.Equals(Method(Entry.Tool), "workspace_load", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(Entry.ArgumentsJson))
            {
                return false;
            }

            try
            {
                return JsonNode.Parse(Entry.ArgumentsJson) is JsonObject arguments && arguments.ContainsKey("api");
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// The culture's short date and long time with milliseconds after the seconds
    /// (<c>12/10/2026 2:05:33.123 PM</c>, <c>10.12.2026 14.05.33,123</c>).
    /// </summary>
    internal static string WithMilliseconds(CultureInfo culture)
    {
        var format = culture.DateTimeFormat;
        var time = format.LongTimePattern;
        var seconds = time.LastIndexOf("ss", StringComparison.Ordinal);
        if (seconds >= 0)
        {
            time = time.Insert(seconds + 2, "'" + culture.NumberFormat.NumberDecimalSeparator + "'fff");
        }

        return format.ShortDatePattern + " " + time;
    }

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
