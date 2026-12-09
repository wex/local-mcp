using LocalMcp.Core.Contracts;

namespace LocalMcp.Scripting.Engine;

/// <summary>
/// Ends a run from inside a host function without giving the script a chance to catch it
/// (Jint lets CLR exceptions from host functions through; only <c>JavaScriptException</c> is
/// catchable). Used for the output limit, the run timeout while a host call waits, and host
/// failures that are bugs rather than guardrails.
/// </summary>
internal sealed class ScriptAbortException : Exception
{
    public ScriptAbortException()
        : this(ErrorCode.Internal, "The script was aborted.")
    {
    }

    public ScriptAbortException(string message)
        : this(ErrorCode.Internal, message)
    {
    }

    public ScriptAbortException(string message, Exception innerException)
        : this(ErrorCode.Internal, message, innerException)
    {
    }

    public ScriptAbortException(ErrorCode code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }

    public ErrorCode Code { get; }
}
