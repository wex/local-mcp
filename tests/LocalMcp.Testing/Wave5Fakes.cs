using System.Collections.Concurrent;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Testing;

/// <summary>Remote access settings in memory; <see cref="SaveAsync"/> validates like the real store.</summary>
public sealed class InMemoryRemoteAccessSettings : IRemoteAccessSettings
{
    public RemoteAccessOptions Current { get; private set; } = new();

    public string? Problem { get; set; }

    public event EventHandler? Changed;

    public Task SaveAsync(RemoteAccessOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Check() is { Count: > 0 } errors)
        {
            throw new LocalMcpException(ErrorCode.Usage, string.Join(" ", errors));
        }

        Current = options;
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }
}

/// <summary>Client policies in memory.</summary>
public sealed class InMemoryClientPolicyStore : IClientPolicyStore
{
    private readonly ConcurrentDictionary<Guid, ClientPolicy> _policies = new();

    public event EventHandler? Changed;

    public string? Problem { get; set; }

    public ClientPolicy Get(Guid principalId) =>
        _policies.TryGetValue(principalId, out var policy) ? policy : ClientPolicy.RemoteDefault;

    public Task SaveAsync(Guid principalId, ClientPolicy policy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        _policies[principalId] = policy;
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task RemoveAsync(Guid principalId, CancellationToken cancellationToken = default)
    {
        if (_policies.TryRemove(principalId, out _))
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return Task.CompletedTask;
    }
}

/// <summary>OAuth clients in memory, for the Clients page tests.</summary>
public sealed class InMemoryOAuthClientStore : IOAuthClientStore
{
    private readonly ConcurrentDictionary<Guid, OAuthClient> _clients = new();

    public event EventHandler? Changed;

    public void Add(OAuthClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _clients[client.Id] = client;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public Task<IReadOnlyList<OAuthClient>> ListAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<OAuthClient>>(_clients.Values.OrderBy(c => c.CreatedAt).ToList());

    public Task RevokeAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (_clients.TryRemove(id, out _))
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return Task.CompletedTask;
    }
}

/// <summary>Answers consent requests with <see cref="Decision"/>, or hangs until cancelled. Records requests.</summary>
public sealed class ScriptedConsentService : IConsentService
{
    private readonly ConcurrentQueue<ConsentRequest> _requests = new();

    public ConsentDecision Decision { get; set; } = new(true, "test-client", ClientPolicy.RemoteDefault);

    public bool Hang { get; set; }

    public IReadOnlyList<ConsentRequest> Requests => _requests.ToArray();

    public async Task<ConsentDecision> RequestAsync(ConsentRequest request, CancellationToken cancellationToken)
    {
        _requests.Enqueue(request);
        if (Hang)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }

        return Decision;
    }
}
