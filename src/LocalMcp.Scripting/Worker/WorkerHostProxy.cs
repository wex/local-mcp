using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Scripting.Ipc;

namespace LocalMcp.Scripting.Worker;

/// <summary>
/// Worker side of the host API: each call becomes a <c>call</c> message to the app, which runs
/// it with the guardrails, and blocks until the matching <c>reply</c>. The worker itself holds
/// no connection or secret. The returned tasks are already complete.
/// </summary>
internal sealed class WorkerHostProxy : IScriptHost
{
    private readonly IpcChannel _channel;
    private readonly Lock _gate = new();
    private long _nextId;

    public WorkerHostProxy(IpcChannel channel)
    {
        _channel = channel;
    }

    public Task<string> OpenAsync(string profile, CancellationToken cancellationToken) =>
        Task.FromResult(Call<string>(IpcProtocol.Open, m => m["profile"] = profile));

    public Task<QueryResult> QueryAsync(string profile, string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken) =>
        Task.FromResult(Call<QueryResult>(IpcProtocol.Query, m =>
        {
            m["profile"] = profile;
            m["sql"] = sql;
            m["params"] = IpcValues.EncodeParameters(parameters ?? []);
        }));

    public Task<ExecResult> ExecAsync(string profile, string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken) =>
        Task.FromResult(Call<ExecResult>(IpcProtocol.Exec, m =>
        {
            m["profile"] = profile;
            m["sql"] = sql;
            m["params"] = IpcValues.EncodeParameters(parameters ?? []);
        }));

    public Task<IReadOnlyList<TableInfo>> TablesAsync(string profile, string? schema, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<TableInfo>>(Call<List<TableInfo>>(IpcProtocol.Tables, m =>
        {
            m["profile"] = profile;
            m["schema"] = schema;
        }));

    public Task<TableDescription> DescribeAsync(string profile, string table, CancellationToken cancellationToken) =>
        Task.FromResult(Call<TableDescription>(IpcProtocol.Describe, m =>
        {
            m["profile"] = profile;
            m["table"] = table;
        }));

    public Task<QueryResult> WorkspaceQueryAsync(string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken) =>
        Task.FromResult(Call<QueryResult>(IpcProtocol.WorkspaceQuery, m =>
        {
            m["sql"] = sql;
            m["params"] = IpcValues.EncodeParameters(parameters ?? []);
        }));

    public Task<ApiResponse> ApiGetAsync(string api, ApiRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(Call<ApiResponse>(IpcProtocol.ApiGet, m => IpcValues.EncodeApiRequest(m, api, request)));

    public Task<ApiResponse> ApiRequestAsync(string api, ApiRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(Call<ApiResponse>(IpcProtocol.ApiRequest, m => IpcValues.EncodeApiRequest(m, api, request)));

    public Task<ApiResponse> ApiGraphQlAsync(string api, GraphQlRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(Call<ApiResponse>(IpcProtocol.ApiGraphQl, m => IpcValues.EncodeGraphQl(m, api, request)));

    private T Call<T>(string method, Action<JsonObject> fill)
    {
        var message = IpcMessage.Create(IpcProtocol.Call);
        message["method"] = method;
        fill(message); // may throw USAGE for an unsupported parameter, before anything is sent

        lock (_gate)
        {
            var id = ++_nextId;
            message["id"] = id;
            _channel.Write(message);

            var reply = _channel.Read() ?? throw new WorkerChannelClosedException();
            if (IpcMessage.TypeOf(reply) != IpcProtocol.Reply)
            {
                throw new IpcProtocolException("Expected a reply.");
            }

            IpcMessage.AllowOnly(reply, "id", "result", "error");
            if (IpcMessage.RequiredInteger(reply, "id") != id)
            {
                throw new IpcProtocolException("The reply is for another call.");
            }

            if (reply.ContainsKey("error"))
            {
                var (code, text) = IpcMessage.ReadError(IpcMessage.RequiredObject(reply, "error"));
                throw new LocalMcpException(code, text);
            }

            var result = IpcMessage.Detach(reply, "result") ?? throw new IpcProtocolException("The reply has no result.");
            return result.Deserialize<T>(IpcJson.Options) ?? throw new IpcProtocolException("The reply's result is null.");
        }
    }
}

/// <summary>The app closed the pipe: the run is over and the worker should exit quietly.</summary>
internal sealed class WorkerChannelClosedException : Exception
{
    public WorkerChannelClosedException()
        : base("The app closed the pipe.")
    {
    }

    public WorkerChannelClosedException(string message)
        : base(message)
    {
    }

    public WorkerChannelClosedException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
