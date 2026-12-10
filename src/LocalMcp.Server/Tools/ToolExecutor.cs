using LocalMcp.Core.Contracts;
using LocalMcp.Server.Policy;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools;

/// <summary>
/// Runs the body of every tool call with the rules that apply to all tools: the pause switch
/// (SPEC 4.2), cancellation, mapping of exceptions to SPEC 6 error results, and one
/// activity entry per call (SPEC 7.3). For remote sessions also the tool rules and the
/// per-call time cap of the client's policy (decision 0001, 4.6); the rules about a call's
/// arguments (profiles, paths, caps) are applied inside the tools, at the point where the
/// call would otherwise resolve them.
/// </summary>
internal sealed partial class ToolExecutor
{
    public const string PausedMessage =
        "local-mcp is paused by the user. Tell the user the call failed because the server is paused; it works again once they resume it in the app.";

    public const string InternalMessage =
        "local-mcp hit an internal error while running this tool. The details are in the app's log.";

    /// <summary>The longest delay a <see cref="CancellationTokenSource"/> timer accepts.</summary>
    private static readonly TimeSpan MaxTimerDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private readonly IPauseState _pause;
    private readonly IActivityLog _activity;
    private readonly ClientPolicies _policies;
    private readonly TimeProvider _time;
    private readonly ILogger<ToolExecutor> _logger;

    public ToolExecutor(IPauseState pause, IActivityLog activity, ClientPolicies policies, TimeProvider time, ILogger<ToolExecutor> logger)
    {
        _pause = pause;
        _activity = activity;
        _policies = policies;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Runs <paramref name="body"/> and returns its value as structured content, or an error
    /// result. <paramref name="body"/> receives a token that is cancelled when the client
    /// cancels the request or the user pauses the server, and for a remote session when the
    /// client's per-call time cap passes (the call then fails with <see cref="ErrorCode.Timeout"/>).
    /// A remote session calling a tool its policy does not allow gets
    /// <see cref="ErrorCode.NotAllowedForClient"/> and the body does not run.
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

        var policy = _policies.For(call.Session);
        if (_pause.IsPaused)
        {
            (error, message) = (ErrorCode.Paused, PausedMessage);
            result = ToolResults.Error(ErrorCode.Paused, PausedMessage);
        }
        else if (policy.Refusal(call.Tool) is { } refusal)
        {
            // Hidden from this session's tools/list, or the policy changed since the list was built.
            (error, message) = (refusal.Code, refusal.Message);
            result = ToolResults.Error(refusal.Code, refusal.Message);
        }
        else
        {
            var pauseToken = _pause.RunningToken;
            using var deadline = policy.CallTimeout is { } cap && cap <= MaxTimerDelay ? new CancellationTokenSource(cap, _time) : null;
            var deadlineToken = deadline?.Token ?? CancellationToken.None;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(requestToken, pauseToken, deadlineToken);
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
            catch (OperationCanceledException) when (deadlineToken.IsCancellationRequested)
            {
                (error, message) = (ErrorCode.Timeout, CallTimeoutMessage(policy.CallTimeout!.Value));
                result = ToolResults.Error(ErrorCode.Timeout, message);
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

    internal static string CallTimeoutMessage(TimeSpan cap) => string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $"The call was stopped after {cap.TotalSeconds:0.#} seconds, the time limit for this remote client. Narrow or aggregate the query, or split the work into smaller calls.");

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
            HttpStatus = call.HttpStatus,
            ElapsedMs = (long)elapsed.TotalMilliseconds,
            Error = error,
            Message = error is null ? call.Note : message,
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
