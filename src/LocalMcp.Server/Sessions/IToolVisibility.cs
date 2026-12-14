namespace LocalMcp.Server.Sessions;

/// <summary>
/// Decides which tools a session's <c>tools/list</c> shows (decision 0001, 4.6: the tool
/// list is filtered by the client's policy). Register with <c>TryAddEnumerable</c>; a tool is
/// shown only when every registered implementation shows it, and with none registered every
/// tool is shown.
/// </summary>
/// <remarks>
/// Asked when a session's server is configured, and again for every open session whenever an
/// implementation raises <see cref="Changed"/> (<see cref="SessionToolLists"/>, PLAN 7i): the
/// session's tool collection then gains or loses tools and the MCP SDK sends
/// <c>notifications/tools/list_changed</c>. Answer from what is known now and quickly (it runs
/// once per tool and session). A hidden tool must still be refused when called (the policy
/// checks calls too): a client may call a tool it listed before the change.
/// </remarks>
public interface IToolVisibility
{
    bool IsVisible(SessionIdentity identity, string toolName);

    /// <summary>
    /// Raised when an input of <see cref="IsVisible"/> changed (a setting, a store), so open
    /// sessions' tool lists are recomputed. May be raised on any thread, and more often than
    /// the answers change. The default never raises it.
    /// </summary>
    event EventHandler? Changed
    {
        add { }
        remove { }
    }
}
