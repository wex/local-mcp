using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.Server.Tools.Python;

/// <summary>
/// Whether Python can run for a session now (PLAN 7h): never for a remote client, whatever its
/// policy; for a local one (pipe, local HTTP) only while the user has Python turned on and the
/// app-managed runtime is ready. Decides whether <c>run_python</c> and saved Python scripts are
/// shown (<see cref="PythonToolVisibility"/>, <c>list_saved_scripts</c>) and is checked again
/// at every call, since the switch and the runtime can change while a session runs.
/// </summary>
/// <remarks>
/// <see cref="IPythonSettings"/> and <see cref="IPythonRuntime"/> come from Core and
/// LocalMcp.Scripting; they are looked up when asked, so a host without them (a test server, an
/// older composition) simply has no Python.
/// </remarks>
internal sealed class PythonAvailability
{
    public const string RemoteRefused =
        "Python runs only for clients on the user's own computer; it is not available to remote clients.";

    public const string NotAvailable = "Python is not available in this version of local-mcp.";

    public const string TurnedOff =
        "Python is turned off in local-mcp. The user can turn it on in the app (Scripts page, Python section).";

    public const string Installing = "Python is being installed in local-mcp. Try again when the app shows it ready.";

    public const string NotInstalled =
        "Python is not installed in local-mcp. The user can install it in the app (Scripts page, Python section).";

    public const string Failed =
        "Python could not be installed or checked in local-mcp. The user can repair it in the app (Scripts page, Python section).";

    public const string UpdateNeeded =
        "This version of local-mcp needs an update of its Python runtime (uv and CPython), which is not installed yet. The user can install it in the app (Scripts page, Python section).";

    private readonly IServiceProvider _services;

    public PythonAvailability(IServiceProvider services)
    {
        _services = services;
    }

    /// <summary>The runtime, or null in a host without Python.</summary>
    public IPythonRuntime? Runtime => _services.GetService<IPythonRuntime>();

    /// <summary>The settings, or null in a host without Python.</summary>
    public IPythonSettings? Settings => _services.GetService<IPythonSettings>();

    public bool IsAvailable(ClientOrigin origin) => Refusal(origin) is null;

    /// <summary>
    /// Why Python cannot run for a session of <paramref name="origin"/> now, or null when it can:
    /// <see cref="ErrorCode.NotAllowedForClient"/> for a remote client, <see cref="ErrorCode.Usage"/>
    /// (with what the user can do) otherwise.
    /// </summary>
    public LocalMcpException? Refusal(ClientOrigin origin)
    {
        if (origin == ClientOrigin.Remote)
        {
            return new LocalMcpException(ErrorCode.NotAllowedForClient, RemoteRefused);
        }

        var settings = Settings;
        var runtime = Runtime;
        if (settings is null || runtime is null)
        {
            return new LocalMcpException(ErrorCode.Usage, NotAvailable);
        }

        if (!settings.Current.Enabled)
        {
            return new LocalMcpException(ErrorCode.Usage, TurnedOff);
        }

        return runtime.Status.State switch
        {
            PythonRuntimeState.Ready => null,
            PythonRuntimeState.Installing => new LocalMcpException(ErrorCode.Usage, Installing),
            PythonRuntimeState.NotInstalled => new LocalMcpException(ErrorCode.Usage, NotInstalled),
            PythonRuntimeState.UpdateNeeded => new LocalMcpException(ErrorCode.Usage, UpdateNeeded),
            _ => new LocalMcpException(ErrorCode.Usage, Failed),
        };
    }
}
