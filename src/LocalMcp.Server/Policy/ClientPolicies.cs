using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using Microsoft.Extensions.Logging;

namespace LocalMcp.Server.Policy;

/// <summary>
/// The per-client policy of remote sessions (decision 0001, 4.6), read from
/// <see cref="IClientPolicyStore"/> at every call so a change applies at the next call.
/// Local sessions (pipe, local HTTP) are never restricted.
/// </summary>
/// <remarks>
/// Fails closed: a remote session without a principal, without a registered store, or whose
/// store throws gets <see cref="ClientPolicy.RemoteDefault"/> (nothing allowed).
/// </remarks>
internal sealed partial class ClientPolicies
{
    private readonly IClientPolicyStore? _store;
    private readonly ILogger<ClientPolicies> _logger;

    public ClientPolicies(IEnumerable<IClientPolicyStore> stores, ILogger<ClientPolicies> logger)
    {
        ArgumentNullException.ThrowIfNull(stores);
        _store = stores.LastOrDefault();
        _logger = logger;
    }

    /// <summary>What <paramref name="session"/> may do now.</summary>
    public SessionPolicy For(ClientSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return For(session.Origin, session.PrincipalId);
    }

    /// <summary>What a session of <paramref name="identity"/> may do now.</summary>
    public SessionPolicy For(SessionIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return For(identity.Origin, identity.PrincipalId);
    }

    /// <summary>What a remote client with <paramref name="principalId"/> may do now, in any of its sessions.</summary>
    public SessionPolicy ForRemote(Guid principalId) => For(ClientOrigin.Remote, principalId);

    /// <summary>
    /// <paramref name="inner"/> for a local session; for a remote one, a view of it that refuses
    /// profiles outside the policy as unknown, applies the caps and refuses writes, reading the
    /// policy at each call.
    /// </summary>
    public IQueryRunner Queries(ClientSession session, IQueryRunner inner)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(inner);
        return session.Origin == ClientOrigin.Remote ? new PolicyQueryRunner(inner, () => For(session)) : inner;
    }

    private SessionPolicy For(ClientOrigin origin, Guid? principalId)
    {
        if (origin != ClientOrigin.Remote)
        {
            return SessionPolicy.Unrestricted;
        }

        if (principalId is not { } id || _store is null)
        {
            return SessionPolicy.ForRemote(ClientPolicy.RemoteDefault);
        }

        try
        {
            return SessionPolicy.ForRemote(_store.Get(id) ?? ClientPolicy.RemoteDefault);
        }
#pragma warning disable CA1031 // Any failure to read the policy must deny, never allow.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogStoreFailed(ex, id);
            return SessionPolicy.ForRemote(ClientPolicy.RemoteDefault);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not read the policy of remote client {PrincipalId}; it is allowed nothing.")]
    private partial void LogStoreFailed(Exception exception, Guid principalId);
}
