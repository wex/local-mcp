// This file is also compiled into LocalMcp.Bridge (linked, as an internal type there), so it must stay free of
// dependencies beyond the base class library.

namespace LocalMcp.Core.Contracts;

/// <summary>Names shared by the app and the bridge. "local-mcp" is a working name (SPEC 13).</summary>
#if LOCALMCP_BRIDGE
internal static class WellKnownNames
#else
public static class WellKnownNames
#endif
{
    /// <summary>Folder name under %AppData% (settings) and %LocalAppData% (workspaces, logs).</summary>
    public const string AppFolder = "local-mcp";

    /// <summary>Server name reported in the MCP initialize response.</summary>
    public const string ServerName = "local-mcp";

    /// <summary>
    /// Named pipe the app listens on. The user's id is part of the name so that two users on
    /// one machine never collide; the pipe's ACL and the peer checks on both ends are the
    /// actual guard (SPEC 4.1).
    /// </summary>
    public static string PipeName(string userId) => $"local-mcp.{userId}.v1";

    /// <summary>Pipe name for the user running the current process.</summary>
    public static string PipeNameForCurrentUser() => PipeName(CurrentUserId());

    /// <summary>
    /// The current user's SID on Windows: unique (unlike the user name, which two accounts
    /// can share) and the same whether the process is elevated or not. The user name
    /// elsewhere, where only tests run.
    /// </summary>
    public static string CurrentUserId() =>
        OperatingSystem.IsWindows()
            ? System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName
            : Environment.UserName;

    /// <summary>Command-line switch the bridge passes the client label with, e.g. <c>--client claude-code</c>.</summary>
    public const string ClientArgument = "--client";

    /// <summary>Executable name of the desktop app, used by the bridge to start it.</summary>
    public const string AppExecutable = "LocalMcp.exe";

    /// <summary>Executable name of the bridge that MCP clients launch.</summary>
    public const string BridgeExecutable = "local-mcp-bridge.exe";

    /// <summary>
    /// App argument that starts it in the tray without showing the window. The bridge passes
    /// it when it starts the app, so no window pops up when an agent connects.
    /// </summary>
    public const string StartMinimizedArgument = "--minimized";
}
