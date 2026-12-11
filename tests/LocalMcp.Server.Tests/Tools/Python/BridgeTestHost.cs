using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Tools.Python.Bridge;
using Microsoft.Extensions.Logging.Abstractions;

namespace LocalMcp.Server.Tests.Tools.Python;

/// <summary>A host call as <see cref="BridgeTestHost"/> received it.</summary>
internal sealed record HostCall(string Method, IReadOnlyList<object?> Values);

/// <summary>
/// An <see cref="IScriptHost"/> whose answers show what arrived, so a test (or a Python script)
/// can check the conversions:
/// <list type="bullet">
/// <item><c>open</c>: the name in lower case; "missing" is UNKNOWN_PROFILE, "boom" an unexpected
/// exception, "slow" waits until cancelled.</item>
/// <item><c>query</c> and <c>workspace_query</c>: one row per parameter, <c>{index, type, value}</c>
/// (the CLR type name and invariant text); SQL containing "fail" is a QUERY_ERROR, "truncate"
/// marks the result truncated, "unicode" returns one row of non-ASCII text.</item>
/// <item><c>exec</c>: rows_affected is the number of parameters; SQL containing "deny" is APPROVAL_DENIED.</item>
/// <item>API calls echo the request as the response's JSON; api "missing" is UNKNOWN_API.</item>
/// <item><c>import_file</c>: a table whose one column is named after the format, with the file's size as row count.</item>
/// </list>
/// </summary>
internal sealed class BridgeTestHost : IScriptHost
{
    private readonly ConcurrentQueue<HostCall> _calls = new();

    public IReadOnlyList<HostCall> Calls => [.. _calls];

    public HostCall Last(string method) => Calls.Last(c => c.Method == method);

    public async Task<string> OpenAsync(string profile, CancellationToken cancellationToken)
    {
        Record("open", profile);
        switch (profile)
        {
            case "missing":
                throw new LocalMcpException(ErrorCode.UnknownProfile, "No profile named 'missing'.");
            case "boom":
                throw new InvalidOperationException("secret detail");
            case "slow":
                await Task.Delay(Timeout.Infinite, cancellationToken);
                break;
        }

        return profile.ToLowerInvariant();
    }

    public Task<QueryResult> QueryAsync(string profile, string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken)
    {
        Record("query", profile, sql, parameters);
        return Task.FromResult(Echo(sql, parameters));
    }

    public Task<ExecResult> ExecAsync(string profile, string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken)
    {
        Record("exec", profile, sql, parameters);
        return sql.Contains("deny", StringComparison.Ordinal)
            ? throw new LocalMcpException(ErrorCode.ApprovalDenied, "The user denied the statement.")
            : Task.FromResult(new ExecResult(parameters.Count, 3));
    }

    public Task<IReadOnlyList<TableInfo>> TablesAsync(string profile, string? schema, CancellationToken cancellationToken)
    {
        Record("tables", profile, schema);
        IReadOnlyList<TableInfo> tables = [new(schema ?? "public", "orders", TableKind.Table), new(schema ?? "public", "recent", TableKind.View)];
        return Task.FromResult(tables);
    }

    public Task<TableDescription> DescribeAsync(string profile, string table, CancellationToken cancellationToken)
    {
        Record("describe", profile, table);
        return Task.FromResult(new TableDescription(
            "public",
            table,
            TableKind.Table,
            [new("id", "integer", false, null), new("note", "text", true, "'x'")],
            ["id"],
            [],
            [new("orders_pkey", ["id"], true)]));
    }

    public Task<QueryResult> WorkspaceQueryAsync(string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken)
    {
        Record("workspace_query", sql, parameters);
        return Task.FromResult(Echo(sql, parameters));
    }

    public Task<ApiResponse> ApiGetAsync(string api, ApiRequest request, CancellationToken cancellationToken)
    {
        Record("api_get", api, request);
        return Task.FromResult(EchoApi(api, request));
    }

    public Task<ApiResponse> ApiRequestAsync(string api, ApiRequest request, CancellationToken cancellationToken)
    {
        Record("api_request", api, request);
        return Task.FromResult(EchoApi(api, request));
    }

    public Task<ApiResponse> ApiGraphQlAsync(string api, GraphQlRequest request, CancellationToken cancellationToken)
    {
        Record("graphql", api, request);
        if (api == "missing")
        {
            throw new LocalMcpException(ErrorCode.UnknownApi, "No API named 'missing'.");
        }

        var json = new JsonObject
        {
            ["query"] = request.Query,
            ["variables"] = request.Variables?.DeepClone(),
            ["operation_name"] = request.OperationName,
        };
        return Task.FromResult(new ApiResponse(200, [new("Content-Type", "application/json")], "application/json", json, null, false, 10, 1));
    }

    public Task<WorkspaceTableInfo> ImportRunFileAsync(string table, string fullPath, FileFormat format, bool replace, ImportOptions options, CancellationToken cancellationToken)
    {
        Record("import_file", table, fullPath, format, replace, options.Sheet);
        return Task.FromResult(new WorkspaceTableInfo(table, [new(format.ToString().ToUpperInvariant(), "VARCHAR")], new FileInfo(fullPath).Length));
    }

    private void Record(string method, params object?[] values) => _calls.Enqueue(new HostCall(method, values));

    private static QueryResult Echo(string sql, IReadOnlyList<object?> parameters)
    {
        if (sql.Contains("fail", StringComparison.Ordinal))
        {
            throw new LocalMcpException(ErrorCode.QueryError, "syntax error at or near \"fail\"");
        }

        if (sql.Contains("unicode", StringComparison.Ordinal))
        {
            return new QueryResult([new("text", "TEXT")], [new JsonObject { ["text"] = "Hyvää päivää €" }], 1, false, 1);
        }

        var rows = parameters.Select((p, i) => new JsonObject
        {
            ["index"] = i,
            ["type"] = p?.GetType().Name,
            ["value"] = p is null ? null : Convert.ToString(p, CultureInfo.InvariantCulture),
        }).ToList();
        return new QueryResult(
            [new("index", "INT8"), new("type", "TEXT"), new("value", "TEXT")],
            rows,
            rows.Count,
            sql.Contains("truncate", StringComparison.Ordinal),
            2);
    }

    private static ApiResponse EchoApi(string api, ApiRequest request)
    {
        if (api == "missing")
        {
            throw new LocalMcpException(ErrorCode.UnknownApi, "No API named 'missing'.");
        }

        var headers = new JsonObject();
        foreach (var (name, value) in request.Headers)
        {
            headers[name] = value;
        }

        var json = new JsonObject
        {
            ["method"] = request.Method,
            ["path"] = request.Path,
            ["query"] = new JsonArray([.. request.Query.Select(p => (JsonNode?)new JsonArray(p.Key, p.Value))]),
            ["headers"] = headers,
            ["body"] = request.Body?.Json?.DeepClone(),
            ["form"] = request.Body?.Form is { } form ? new JsonArray([.. form.Select(p => (JsonNode?)new JsonArray(p.Key, p.Value))]) : null,
        };
        return new ApiResponse(
            201,
            [new("Content-Type", "application/json"), new("X-Rate", "1"), new("X-Rate", "2")],
            "application/json",
            json,
            null,
            false,
            100,
            4);
    }
}

/// <summary>Starting bridges over a temporary run folder, and the C# end of the pipe.</summary>
internal static class BridgeFixture
{
    public static PythonHostBridgeFactory Factory(ScriptLimits? limits = null, TimeSpan? handshakeTimeout = null) =>
        new(limits ?? ScriptLimits.Default, TimeProvider.System, NullLogger<PythonHostBridge>.Instance)
        {
            HandshakeTimeout = handshakeTimeout ?? TimeSpan.FromSeconds(10),
        };

    public static string NewRunFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "local-mcp-bridge-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    public static void DeleteRunFolder(string folder)
    {
        try
        {
            // Junctions are removed as links, never followed.
            foreach (var entry in Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)
                         .Where(e => (File.GetAttributes(e) & FileAttributes.ReparsePoint) != 0)
                         .ToList())
            {
                if (Directory.Exists(entry))
                {
                    Directory.Delete(entry);
                }
                else
                {
                    File.Delete(entry);
                }
            }

            Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A leftover temp folder is not a test failure.
        }
    }
}
