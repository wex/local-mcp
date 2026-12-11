using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Tools.Workspace;

namespace LocalMcp.Server.Tools.Python.Bridge;

/// <summary>
/// Runs one request of the <c>localmcp</c> module against the run's <see cref="IScriptHost"/>,
/// the same calls run_js makes, so every guardrail of the host applies unchanged. Results are
/// in run_js's form: records in snake_case, query results <c>{columns, rows, row_count,
/// truncated, elapsed_ms}</c>, API responses <c>{status, headers, content_type, json, text,
/// truncated}</c>.
/// </summary>
/// <remarks>
/// Methods: <c>open</c> {profile}; <c>query</c> and <c>exec</c> {profile, sql, params};
/// <c>tables</c> {profile, schema}; <c>describe</c> {profile, table}; <c>workspace_query</c>
/// {sql, params}; <c>import_file</c> {table, name, replace, sheet}; <c>api_get</c> {api, path,
/// method, query, headers, body}; <c>api_request</c> {api, method, path, query, headers, body,
/// form}; <c>graphql</c> {api, query, variables, operation_name}; <c>output</c> {value}.
/// </remarks>
internal sealed class BridgeDispatcher
{
    // Measured as run_js measures JSON.stringify's text: non-ASCII characters as themselves.
    private static readonly JsonSerializerOptions OutputJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, MaxDepth = BridgeFrames.MaxDepth + 1 };

    private readonly IScriptHost _host;
    private readonly string _runFolder;
    private readonly ScriptLimits _limits;
    private JsonNode? _output;

    public BridgeDispatcher(IScriptHost host, string runFolder, ScriptLimits limits)
    {
        _host = host;
        _runFolder = runFolder;
        _limits = limits;
    }

    /// <summary>The value of the last <c>output</c> request; null if there was none.</summary>
    public JsonNode? Output => Volatile.Read(ref _output);

    /// <summary>The result of <paramref name="request"/>; failures throw <see cref="LocalMcpException"/>.</summary>
    public async Task<JsonNode?> DispatchAsync(JsonObject request, CancellationToken cancellationToken)
    {
        var method = request["method"] is JsonValue m && m.GetValueKind() == JsonValueKind.String ? m.GetValue<string>() : null;
        switch (method)
        {
            case "open":
            {
                const string call = "localmcp.open(profile)";
                BridgeValues.AllowOnly(request, call, "profile");
                var profile = BridgeValues.RequiredString(request, "profile", call);
                return JsonValue.Create(await _host.OpenAsync(profile, cancellationToken).ConfigureAwait(false));
            }

            case "query":
            {
                const string call = "conn.query(sql, params)";
                BridgeValues.AllowOnly(request, call, "profile", "sql", "params");
                var profile = BridgeValues.RequiredString(request, "profile", call);
                var sql = BridgeValues.RequiredString(request, "sql", call);
                var parameters = BridgeValues.Parameters(request);
                return BridgeValues.Record(await _host.QueryAsync(profile, sql, parameters, cancellationToken).ConfigureAwait(false));
            }

            case "exec":
            {
                const string call = "conn.exec(sql, params)";
                BridgeValues.AllowOnly(request, call, "profile", "sql", "params");
                var profile = BridgeValues.RequiredString(request, "profile", call);
                var sql = BridgeValues.RequiredString(request, "sql", call);
                var parameters = BridgeValues.Parameters(request);
                return BridgeValues.Record(await _host.ExecAsync(profile, sql, parameters, cancellationToken).ConfigureAwait(false));
            }

            case "tables":
            {
                const string call = "conn.tables(schema)";
                BridgeValues.AllowOnly(request, call, "profile", "schema");
                var profile = BridgeValues.RequiredString(request, "profile", call);
                var schema = BridgeValues.OptionalString(request, "schema", call);
                return BridgeValues.Record(await _host.TablesAsync(profile, schema, cancellationToken).ConfigureAwait(false));
            }

            case "describe":
            {
                const string call = "conn.describe(table)";
                BridgeValues.AllowOnly(request, call, "profile", "table");
                var profile = BridgeValues.RequiredString(request, "profile", call);
                var table = BridgeValues.RequiredString(request, "table", call);
                return BridgeValues.Record(await _host.DescribeAsync(profile, table, cancellationToken).ConfigureAwait(false));
            }

            case "workspace_query":
            {
                const string call = "localmcp.workspace.query(sql, params)";
                BridgeValues.AllowOnly(request, call, "sql", "params");
                var sql = BridgeValues.RequiredString(request, "sql", call);
                var parameters = BridgeValues.Parameters(request);
                return BridgeValues.Record(await _host.WorkspaceQueryAsync(sql, parameters, cancellationToken).ConfigureAwait(false));
            }

            case "import_file":
                return await ImportFileAsync(request, cancellationToken).ConfigureAwait(false);

            case "api_get":
            {
                const string call = "localmcp.api.get(api, path, query, headers, method, body)";
                BridgeValues.AllowOnly(request, call, "api", "path", "http_method", "query", "headers", "body");
                var api = BridgeValues.RequiredString(request, "api", call);
                var path = BridgeValues.RequiredString(request, "path", call);
                var httpMethod = BridgeValues.OptionalString(request, "http_method", call) ?? "GET";
                var apiRequest = BridgeValues.ApiRequest(request, httpMethod, path, call, allowForm: false);
                return BridgeValues.Response(await _host.ApiGetAsync(api, apiRequest, cancellationToken).ConfigureAwait(false));
            }

            case "api_request":
            {
                const string call = "localmcp.api.request(api, method, path, query, headers, body, form)";
                BridgeValues.AllowOnly(request, call, "api", "http_method", "path", "query", "headers", "body", "form");
                var api = BridgeValues.RequiredString(request, "api", call);
                var httpMethod = BridgeValues.RequiredString(request, "http_method", call);
                var path = BridgeValues.RequiredString(request, "path", call);
                var apiRequest = BridgeValues.ApiRequest(request, httpMethod, path, call, allowForm: true);
                return BridgeValues.Response(await _host.ApiRequestAsync(api, apiRequest, cancellationToken).ConfigureAwait(false));
            }

            case "graphql":
            {
                const string call = "localmcp.api.graphql(api, query, variables, operation_name)";
                BridgeValues.AllowOnly(request, call, "api", "query", "variables", "operation_name");
                var api = BridgeValues.RequiredString(request, "api", call);
                var graphQl = new GraphQlRequest(BridgeValues.RequiredString(request, "query", call))
                {
                    Variables = BridgeValues.Variables(request, call),
                    OperationName = BridgeValues.OptionalString(request, "operation_name", call),
                };
                return BridgeValues.Response(await _host.ApiGraphQlAsync(api, graphQl, cancellationToken).ConfigureAwait(false));
            }

            case "output":
                BridgeValues.AllowOnly(request, "localmcp.output(value)", "value");
                SetOutput(request["value"]);
                return null;

            default:
                throw BridgeValues.Usage($"Unknown request '{BridgeValues.Shorten(method ?? "(none)")}'; the localmcp module and the app do not match.");
        }
    }

    private async Task<JsonNode?> ImportFileAsync(JsonObject request, CancellationToken cancellationToken)
    {
        const string call = "localmcp.workspace.import_file(table, name, replace, sheet)";
        BridgeValues.AllowOnly(request, call, "table", "name", "replace", "sheet");
        var table = WorkspaceArguments.Table(BridgeValues.RequiredString(request, "table", call));
        var name = BridgeValues.RequiredString(request, "name", call);
        var replace = BridgeValues.OptionalBool(request, "replace", call);
        var sheet = BridgeValues.OptionalString(request, "sheet", call);
        var fullPath = RunFiles.Resolve(_runFolder, name);
        var format = WorkspaceArguments.ImportFormat(null, fullPath);
        var options = new ImportOptions { Sheet = WorkspaceArguments.Sheet(sheet, format) };
        var info = await _host.ImportRunFileAsync(table, fullPath, format, replace, options, cancellationToken).ConfigureAwait(false);
        return BridgeValues.Record(info);
    }

    /// <summary>
    /// <c>output(value)</c>: as run_js's, the last call wins, a value whose JSON is larger than
    /// <see cref="ScriptLimits.MaxOutputBytes"/> fails with <see cref="ErrorCode.LimitExceeded"/>
    /// (the earlier output stays), and one nested more than 64 levels with <see cref="ErrorCode.Usage"/>.
    /// </summary>
    private void SetOutput(JsonNode? value)
    {
        var json = value?.ToJsonString(OutputJson) ?? "null";
        var bytes = Encoding.UTF8.GetByteCount(json);
        if (bytes > _limits.MaxOutputBytes)
        {
            throw new LocalMcpException(
                ErrorCode.LimitExceeded,
                $"The script output is {bytes} bytes of JSON; the limit is {_limits.MaxOutputBytes} bytes. Return less data, or use the workspace for large results.");
        }

        JsonNode? parsed;
        try
        {
            // The default depth limit (64) is also what serialising the tool result allows.
            parsed = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            throw BridgeValues.Usage("localmcp.output(value): the value is nested more than 64 levels deep; flatten it.");
        }

        Volatile.Write(ref _output, parsed);
    }
}
