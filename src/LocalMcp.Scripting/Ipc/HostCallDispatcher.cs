using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Scripting.Ipc;

/// <summary>
/// App side of a host call: validates a <c>call</c> message from the worker, runs it through
/// the run's <see cref="IScriptHost"/> (which applies every guardrail) and builds the
/// <c>reply</c>.
/// </summary>
internal static class HostCallDispatcher
{
    /// <summary>A validated host call.</summary>
    /// <param name="Id">The call id, which the reply repeats.</param>
    /// <param name="Invoke">Runs the call through the host and returns the result as JSON.</param>
    internal sealed record HostCall(long Id, string Method, Func<IScriptHost, CancellationToken, Task<JsonNode?>> Invoke);

    /// <summary>Validates a <c>call</c> message; <paramref name="previousId"/> is the last id seen (ids must increase).</summary>
    public static HostCall Parse(JsonObject message, long previousId)
    {
        ArgumentNullException.ThrowIfNull(message);
        var id = IpcMessage.RequiredInteger(message, "id");
        if (id <= previousId)
        {
            throw new IpcProtocolException($"Call id {id} does not follow {previousId}.");
        }

        var method = IpcMessage.RequiredString(message, "method");
        switch (method)
        {
            case IpcProtocol.Open:
            {
                IpcMessage.AllowOnly(message, "id", "method", "profile");
                var profile = IpcMessage.RequiredString(message, "profile");
                return new HostCall(id, method, async (h, ct) => Serialize(await h.OpenAsync(profile, ct).ConfigureAwait(false)));
            }

            case IpcProtocol.Query:
            {
                IpcMessage.AllowOnly(message, "id", "method", "profile", "sql", "params");
                var (profile, sql, parameters) = Statement(message);
                return new HostCall(id, method, async (h, ct) => Serialize(await h.QueryAsync(profile, sql, parameters, ct).ConfigureAwait(false)));
            }

            case IpcProtocol.Exec:
            {
                IpcMessage.AllowOnly(message, "id", "method", "profile", "sql", "params");
                var (profile, sql, parameters) = Statement(message);
                return new HostCall(id, method, async (h, ct) => Serialize(await h.ExecAsync(profile, sql, parameters, ct).ConfigureAwait(false)));
            }

            case IpcProtocol.Tables:
            {
                IpcMessage.AllowOnly(message, "id", "method", "profile", "schema");
                var profile = IpcMessage.RequiredString(message, "profile");
                var schema = IpcMessage.OptionalString(message, "schema");
                return new HostCall(id, method, async (h, ct) => Serialize(await h.TablesAsync(profile, schema, ct).ConfigureAwait(false)));
            }

            case IpcProtocol.Describe:
            {
                IpcMessage.AllowOnly(message, "id", "method", "profile", "table");
                var profile = IpcMessage.RequiredString(message, "profile");
                var table = IpcMessage.RequiredString(message, "table");
                return new HostCall(id, method, async (h, ct) => Serialize(await h.DescribeAsync(profile, table, ct).ConfigureAwait(false)));
            }

            case IpcProtocol.WorkspaceQuery:
            {
                IpcMessage.AllowOnly(message, "id", "method", "sql", "params");
                var sql = IpcMessage.RequiredString(message, "sql");
                var parameters = IpcValues.DecodeParameters(IpcMessage.OptionalArray(message, "params"));
                return new HostCall(id, method, async (h, ct) => Serialize(await h.WorkspaceQueryAsync(sql, parameters, ct).ConfigureAwait(false)));
            }

            case IpcProtocol.ApiGet:
            {
                var (api, request) = IpcValues.DecodeApiRequest(message);
                return new HostCall(id, method, async (h, ct) => Serialize(await h.ApiGetAsync(api, request, ct).ConfigureAwait(false)));
            }

            case IpcProtocol.ApiRequest:
            {
                var (api, request) = IpcValues.DecodeApiRequest(message);
                return new HostCall(id, method, async (h, ct) => Serialize(await h.ApiRequestAsync(api, request, ct).ConfigureAwait(false)));
            }

            case IpcProtocol.ApiGraphQl:
            {
                var (api, request) = IpcValues.DecodeGraphQl(message);
                return new HostCall(id, method, async (h, ct) => Serialize(await h.ApiGraphQlAsync(api, request, ct).ConfigureAwait(false)));
            }

            default:
                throw new IpcProtocolException($"Unknown host method '{IpcMessage.Shorten(method)}'.");
        }
    }

    /// <summary>A reply carrying <paramref name="result"/>.</summary>
    public static JsonObject Result(long id, JsonNode? result)
    {
        var reply = IpcMessage.Create(IpcProtocol.Reply);
        reply["id"] = id;
        reply["result"] = result;
        return reply;
    }

    /// <summary>A reply carrying an error the script sees with its code.</summary>
    public static JsonObject Error(long id, ErrorCode code, string message)
    {
        var reply = IpcMessage.Create(IpcProtocol.Reply);
        reply["id"] = id;
        reply["error"] = IpcMessage.Error(code, message);
        return reply;
    }

    private static (string Profile, string Sql, IReadOnlyList<object?> Parameters) Statement(JsonObject message) => (
        IpcMessage.RequiredString(message, "profile"),
        IpcMessage.RequiredString(message, "sql"),
        IpcValues.DecodeParameters(IpcMessage.OptionalArray(message, "params")));

    private static JsonNode? Serialize<T>(T value) => JsonSerializer.SerializeToNode(value, IpcJson.Options);
}
