using LocalMcp.Server.Sessions;

namespace LocalMcp.Server.Tools.Python;

/// <summary>
/// Shows <c>run_python</c> only to a session that may run Python when its tool list is built
/// (<see cref="PythonAvailability"/>): never to a remote one, and to a local one only while
/// Python is on and ready. The list is built once per session, so <c>run_python</c> checks again
/// at every call, and a session that started while Python was off gets it with its next connection.
/// </summary>
internal sealed class PythonToolVisibility : IToolVisibility
{
    private readonly PythonAvailability _python;

    public PythonToolVisibility(PythonAvailability python)
    {
        _python = python;
    }

    public bool IsVisible(SessionIdentity identity, string toolName)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return toolName != RunPythonTool.Name || _python.IsAvailable(identity.Origin);
    }
}
