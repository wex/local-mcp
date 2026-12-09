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
    /// Named pipe the app listens on. The user name is part of the name so that two users
    /// on one machine never collide; the pipe ACL (current user only) is the actual guard.
    /// </summary>
    public static string PipeName(string userName) => $"local-mcp.{userName}.v1";

    /// <summary>Pipe name for the user running the current process.</summary>
    public static string PipeNameForCurrentUser() => PipeName(Environment.UserName);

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
