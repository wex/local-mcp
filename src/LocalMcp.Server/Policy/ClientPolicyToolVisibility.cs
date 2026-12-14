using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using LocalMcp.Server.Tools.Apis;

namespace LocalMcp.Server.Policy;

/// <summary>
/// Filters a remote session's <c>tools/list</c> by its client's policy
/// (<see cref="RemoteToolRules"/>). Local sessions see every tool. The API tools are shown to a
/// remote session only when its policy allows an API source that exists and is enabled for
/// agents (an allowlist of names alone offers nothing to call). Calls are refused by the same
/// rules in <see cref="Tools.ToolExecutor"/> too, since a client may call a tool it listed
/// before a change.
/// </summary>
/// <remarks>
/// <see cref="Changed"/> follows the client policy store, the remote access settings and the
/// API sources (PLAN 7i), so open sessions' tool lists change with them.
/// </remarks>
internal sealed class ClientPolicyToolVisibility : IToolVisibility
{
    private readonly ClientPolicies _policies;
    private readonly ApiSourceSnapshot _apis;
    private readonly ChangeRelay _changed;

    public ClientPolicyToolVisibility(
        ClientPolicies policies,
        ApiSourceSnapshot apis,
        IEnumerable<IClientPolicyStore> policyStores,
        IEnumerable<IRemoteAccessSettings> remoteAccess)
    {
        ArgumentNullException.ThrowIfNull(policyStores);
        ArgumentNullException.ThrowIfNull(remoteAccess);
        _policies = policies;
        _apis = apis;
        var store = policyStores.LastOrDefault();
        var access = remoteAccess.LastOrDefault();
        _changed = new ChangeRelay(this, () => Sources(store, access, apis));
    }

    public event EventHandler? Changed
    {
        add => _changed.Add(value);
        remove => _changed.Remove(value);
    }

    public bool IsVisible(SessionIdentity identity, string toolName)
    {
        var policy = _policies.For(identity);
        if (!policy.AllowsTool(toolName))
        {
            return false;
        }

        return policy.Remote is not { } remote
            || RemoteToolRules.For(toolName) is not (RemoteToolRule.Apis or RemoteToolRule.ApiWrites)
            || _apis.Current.Any(s => s.EnabledForAgents && remote.AllowsApi(s.Name));
    }

    private static IEnumerable<ChangeSource> Sources(IClientPolicyStore? store, IRemoteAccessSettings? access, ApiSourceSnapshot apis)
    {
        if (store is not null)
        {
            yield return new ChangeSource(h => store.Changed += h, h => store.Changed -= h);
        }

        if (access is not null)
        {
            yield return new ChangeSource(h => access.Changed += h, h => access.Changed -= h);
        }

        yield return new ChangeSource(h => apis.Changed += h, h => apis.Changed -= h);
    }
}
