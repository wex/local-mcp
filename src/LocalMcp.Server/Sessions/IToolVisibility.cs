namespace LocalMcp.Server.Sessions;

/// <summary>
/// Decides which tools a session's <c>tools/list</c> shows (decision 0001, 4.6: the tool
/// list is filtered by the client's policy). Register with <c>TryAddEnumerable</c>; a tool is
/// shown only when every registered implementation shows it, and with none registered every
/// tool is shown. Asked once per session, when its server is configured, so a hidden tool must
/// still be refused when called (the policy checks calls too).
/// </summary>
public interface IToolVisibility
{
    bool IsVisible(SessionIdentity identity, string toolName);
}
