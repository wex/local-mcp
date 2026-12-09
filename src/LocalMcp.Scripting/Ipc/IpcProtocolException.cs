namespace LocalMcp.Scripting.Ipc;

/// <summary>
/// A frame or message that breaks <see cref="IpcProtocol"/>. The message describes the
/// violation for the app's log; it never reaches an agent.
/// </summary>
internal sealed class IpcProtocolException : Exception
{
    public IpcProtocolException()
    {
    }

    public IpcProtocolException(string message)
        : base(message)
    {
    }

    public IpcProtocolException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
