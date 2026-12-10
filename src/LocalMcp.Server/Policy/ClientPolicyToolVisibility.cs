using LocalMcp.Server.Sessions;

namespace LocalMcp.Server.Policy;

/// <summary>
/// Filters a remote session's <c>tools/list</c> by its client's policy
/// (<see cref="RemoteToolRules"/>). Local sessions see every tool. Asked once per session, so
/// calls are refused by the same rules in <see cref="Tools.ToolExecutor"/> too.
/// </summary>
internal sealed class ClientPolicyToolVisibility : IToolVisibility
{
    private readonly ClientPolicies _policies;

    public ClientPolicyToolVisibility(ClientPolicies policies)
    {
        _policies = policies;
    }

    public bool IsVisible(SessionIdentity identity, string toolName) => _policies.For(identity).AllowsTool(toolName);
}
