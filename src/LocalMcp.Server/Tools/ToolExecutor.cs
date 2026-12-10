using LocalMcp.Core.Contracts;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools;

/// <summary>
/// Runs the body of every tool call with the rules that apply to all tools: the pause switch
/// (SPEC 4.2), cancellation, mapping of exceptions to SPEC 6 error results, and one
/// activity entry per call (SPEC 7.3).
/// </summary>
internal sealed partial class ToolExecutor
{
    public const string PausedMessage =
        "local-mcp is paused by the user. Tell the user the call failed because the server is paused; it works again once they resume it in the app.";

    public const string InternalMessage =
        "local-mcp hit an internal error while running this tool. The details are in the app's log.";

    private readonly IPauseState _pause;
    private readonly IActivityLog _activity;
    private readonly TimeProvider _time;
    private readonly ILogger<ToolExecutor> _logger;

    public ToolExecutor(IPauseState pause, IActivityLog activity, TimeProvider time, ILogger<ToolExecutor> logger)
    {
        _pause = pause;
        _activity = activity;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Runs <paramref name="body"/> and returns its value as structured content, or an error
    /// result. <paramref name="body"/> receives a token that is cancelled when the client
    /// cancels the request or the user pauses the server.
    /// </summary>
    /// <param name="call">What the call is about; logged whatever the outcome.</param>
    /// <param name="server">The request's server, used to learn the client's reported name.</param>
    /// <param name="body">The tool's work. Throw <see cref="LocalMcpException"/> for expected failures.</param>
    /// <param name="requestToken">The MCP request's cancellation token.</param>
    public async Task<CallToolResult> RunAsync<T>(
        ToolCall call,
        McpServer? server,
        Func<CancellationToken, Task<T>> body,
        CancellationToken requestToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(body);

        call.Session.ObserveClientInfo(server?.ClientInfo);
        var startedAt = _time.GetUtcNow();
        var started = _time.GetTimestamp();

        CallToolResult result;
        ErrorCode? error = null;
        string? message = null;

        if (_pause.IsPaused)
        {
            (error, message) = (ErrorCode.Paused, PausedMessage);
            result = ToolResults.Error(ErrorCode.Paused, PausedMessage);
        }
        else
        {
            var pauseToken = _pause.RunningToken;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(requestToken, pauseToken);
            try
            {
                var value = await body(linked.Token).ConfigureAwait(false);
                result = ToolResults.Success(value);
            }
            catch (LocalMcpException ex)
            {
                // The details (e.g. a failed script's console) go to the agent only; the
                // activity entry keeps the message.
                (error, message) = (ex.Code, ex.Message);
                result = ToolResults.Error(ex.Code, ex.Message, ex.Details);
            }
            catch (OperationCanceledException) when (requestToken.IsCancellationRequested)
            {
                (error, message) = (ErrorCode.Cancelled, "The call was cancelled by the client.");
                result = ToolResults.Error(ErrorCode.Cancelled, message);
            }
            catch (OperationCanceledException) when (pauseToken.IsCancellationRequested)
            {
                (error, message) = (ErrorCode.Paused, PausedMessage);
                result = ToolResults.Error(ErrorCode.Paused, PausedMessage);
            }
            catch (Exception ex)
            {
                LogToolFailed(ex, call.Tool, call.Session.SessionId);
                (error, message) = (ErrorCode.Internal, InternalMessage);
                result = ToolResults.Error(ErrorCode.Internal, InternalMessage);
            }
        }

        await AppendActivityAsync(call, startedAt, _time.GetElapsedTime(started), error, message).ConfigureAwait(false);
        return result;
    }

    /// <summary>Records a call that failed before its tool ran (for example on invalid arguments).</summary>
    public Task RecordFailureAsync(ToolCall call, ErrorCode error, string message) =>
        AppendActivityAsync(call, _time.GetUtcNow(), TimeSpan.Zero, error, message);

    private async Task AppendActivityAsync(ToolCall call, DateTimeOffset startedAt, TimeSpan elapsed, ErrorCode? error, string? message)
    {
        var entry = new ActivityEntry
        {
            Timestamp = startedAt,
            Client = call.Session.DisplayName,
            SessionId = call.Session.SessionId,
            Origin = call.Session.Origin,
            Tool = call.Tool,
            Profile = call.Profile,
            Statement = call.Statement,
            ParametersJson = call.ParametersJson,
            ArgumentsJson = call.ArgumentsJson,
            RowCount = error is null ? call.RowCount : null,
            ElapsedMs = (long)elapsed.TotalMilliseconds,
            Error = error,
            Message = message,
        };

        try
        {
            await _activity.AppendAsync(entry, CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The activity log must never turn a tool call into a failure.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogActivityFailed(ex, call.Tool, call.Session.SessionId);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Tool {Tool} failed with an unexpected exception (session {SessionId}).")]
    private partial void LogToolFailed(Exception exception, string tool, string sessionId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not append the activity entry for tool {Tool} (session {SessionId}).")]
    private partial void LogActivityFailed(Exception exception, string tool, string sessionId);
}
