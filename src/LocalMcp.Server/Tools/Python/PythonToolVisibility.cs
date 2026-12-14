using LocalMcp.Server.Sessions;

namespace LocalMcp.Server.Tools.Python;

/// <summary>
/// Shows <c>run_python</c> only to a session that may run Python now
/// (<see cref="PythonAvailability"/>): never to a remote one, and to a local one only while
/// Python is on and ready. <see cref="Changed"/> follows the Python settings and the runtime's
/// state (PLAN 7i), so an open session gains or loses <c>run_python</c> when the user turns
/// Python on or off or the runtime becomes ready; <c>run_python</c> still checks again at every
/// call, for a client that calls it from an older list.
/// </summary>
internal sealed class PythonToolVisibility : IToolVisibility
{
    private readonly PythonAvailability _python;
    private readonly ChangeRelay _changed;

    public PythonToolVisibility(PythonAvailability python)
    {
        _python = python;
        _changed = new ChangeRelay(this, Sources);
    }

    public event EventHandler? Changed
    {
        add => _changed.Add(value);
        remove => _changed.Remove(value);
    }

    public bool IsVisible(SessionIdentity identity, string toolName)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return toolName != RunPythonTool.Name || _python.IsAvailable(identity.Origin);
    }

    // Looked up when a session first listens: a host without Python has neither, and has no source.
    private IEnumerable<ChangeSource> Sources()
    {
        if (_python.Settings is { } settings)
        {
            yield return new ChangeSource(h => settings.Changed += h, h => settings.Changed -= h);
        }

        if (_python.Runtime is { } runtime)
        {
            yield return new ChangeSource(h => runtime.StatusChanged += h, h => runtime.StatusChanged -= h);
        }
    }
}
