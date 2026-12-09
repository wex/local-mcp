using System.Collections.Concurrent;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Testing;

/// <summary>In-memory <see cref="IProfileStore"/> with the contract's name rules, minus persistence.</summary>
public sealed class InMemoryProfileStore : IProfileStore
{
    private readonly ConcurrentDictionary<Guid, Profile> _profiles = new();

    public InMemoryProfileStore(params Profile[] profiles)
    {
        foreach (var p in profiles)
        {
            _profiles[p.Id] = p;
        }
    }

    public event EventHandler? Changed;

    public Task<IReadOnlyList<Profile>> ListAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Profile>>(_profiles.Values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList());

    public Task<Profile?> FindAsync(string name, CancellationToken cancellationToken = default) =>
        Task.FromResult(_profiles.Values.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)));

    public Task SaveAsync(Profile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (_profiles.Values.Any(p => p.Id != profile.Id && string.Equals(p.Name, profile.Name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new LocalMcpException(ErrorCode.Usage, $"A profile named '{profile.Name}' already exists.");
        }

        _profiles[profile.Id] = profile;
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task RemoveAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (_profiles.TryRemove(id, out _))
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return Task.CompletedTask;
    }
}

/// <summary>In-memory <see cref="ISecretStore"/>.</summary>
public sealed class InMemorySecretStore : ISecretStore
{
    private readonly ConcurrentDictionary<Guid, string> _secrets = new();

    public Task SetAsync(Guid profileId, string secret, CancellationToken cancellationToken = default)
    {
        _secrets[profileId] = secret;
        return Task.CompletedTask;
    }

    public Task<string?> GetAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_secrets.TryGetValue(profileId, out var s) ? s : null);

    public Task RemoveAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        _secrets.TryRemove(profileId, out _);
        return Task.CompletedTask;
    }
}
