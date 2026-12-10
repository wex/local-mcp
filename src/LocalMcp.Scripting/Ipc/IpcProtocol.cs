namespace LocalMcp.Scripting.Ipc;

/// <summary>
/// The protocol between the app and a script worker (SPEC 9.1), version 2 (version 1 without the
/// API calls of PLAN 7g). The app and its worker come from the same build; a worker of another
/// version is refused at its first message.
/// </summary>
/// <remarks>
/// <para>Transport: one duplex pipe per run (the worker's standard input and output). Each
/// message is a frame: a 4-byte little-endian length followed by that many bytes of UTF-8
/// JSON, whose root is an object with <c>"v"</c> (<see cref="Version"/>) and a <c>"type"</c>.</para>
/// <para>Conversation (worker → app is untrusted and validated field by field; unknown fields
/// are a violation):</para>
/// <list type="number">
/// <item>worker → app <c>hello</c>: the worker is up.</item>
/// <item>app → worker <c>run</c>: <c>engine</c>, <c>source</c>, <c>args</c> (JSON array) and
/// <c>limits</c>.</item>
/// <item>worker → app <c>call</c> (any number, one at a time): <c>id</c> (increasing from 1),
/// <c>method</c> (<see cref="Open"/>, <see cref="Query"/>, <see cref="Exec"/>, <see cref="Tables"/>,
/// <see cref="Describe"/>, <see cref="WorkspaceQuery"/>, <see cref="ApiGet"/>,
/// <see cref="ApiRequest"/>, <see cref="ApiGraphQl"/>) and its arguments; app → worker
/// <c>reply</c> with the same <c>id</c> and either <c>result</c> or
/// <c>error</c> (<c>{"code": "QUERY_ERROR", "message": "..."}</c>).</item>
/// <item>worker → app, last: <c>done</c> (<c>output</c>, <c>console</c>,
/// <c>console_truncated</c>) or <c>failed</c> (<c>code</c>, <c>message</c>, and optionally
/// <c>console</c> with <c>console_truncated</c>: what the script printed before it failed).</item>
/// </list>
/// <para>The app never asks the worker to stop: it kills the worker's job object.</para>
/// </remarks>
internal static class IpcProtocol
{
    public const int Version = 2;

    /// <summary>Largest frame the app accepts from a worker.</summary>
    public const int MaxWorkerFrameBytes = 16 * 1024 * 1024;

    /// <summary>Largest frame a worker accepts from the app (the script source, query results).</summary>
    public const int MaxAppFrameBytes = 256 * 1024 * 1024;

    /// <summary>Nesting depth allowed when parsing a frame.</summary>
    public const int MaxDepth = 256;

    public const string VersionField = "v";
    public const string TypeField = "type";

    // Message types.
    public const string Hello = "hello";
    public const string Run = "run";
    public const string Call = "call";
    public const string Reply = "reply";
    public const string Done = "done";
    public const string Failed = "failed";

    // Host call methods (SPEC 9.1 host API).
    public const string Open = "open";
    public const string Query = "query";
    public const string Exec = "exec";
    public const string Tables = "tables";
    public const string Describe = "describe";
    public const string WorkspaceQuery = "workspace.query";

    // API calls (PLAN 7g). A REST call carries api, http_method, path, query ([[name, value], ...]),
    // headers ({name: value}) and either body (any JSON) or form ([[name, value], ...]); a GraphQL
    // call api, query, variables (an object) and operation_name. The result is the API response.
    public const string ApiGet = "api.get";
    public const string ApiRequest = "api.request";
    public const string ApiGraphQl = "api.graphql";
}
