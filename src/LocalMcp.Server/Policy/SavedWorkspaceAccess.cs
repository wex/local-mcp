using LocalMcp.Core.Contracts;

namespace LocalMcp.Server.Policy;

/// <summary>
/// Which saved workspaces a session may list, open and replace (SPEC 7.4, WP 6B). Local
/// sessions: all. A remote session: only those whose every table has a recorded source, all of
/// them profiles on the client's allowlist. A saved workspace is refused when it could not be
/// read, when a table has rows of unknown origin (a file import, a DuckDB file, a project
/// package, a table an agent created with SQL, or no record), or when a source profile no longer
/// exists or is disabled for agents. Profiles are matched by id, so a profile renamed since the
/// save is checked by its current name, and a new profile that took an old name does not open
/// data from the old one.
/// </summary>
internal sealed class SavedWorkspaceAccess
{
    private static readonly SavedWorkspaceAccess All = new(null, []);

    private readonly SessionPolicy? _remote;
    private readonly Dictionary<Guid, Profile> _profiles;

    private SavedWorkspaceAccess(SessionPolicy? remote, Dictionary<Guid, Profile> profiles)
    {
        _remote = remote;
        _profiles = profiles;
    }

    /// <summary>The access of <paramref name="policy"/>'s session, with the profiles as they are now.</summary>
    public static async Task<SavedWorkspaceAccess> ForAsync(SessionPolicy policy, IProfileStore profiles, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(profiles);
        if (!policy.IsRemote)
        {
            return All;
        }

        var list = await profiles.ListAsync(cancellationToken).ConfigureAwait(false);
        return new SavedWorkspaceAccess(policy, list.DistinctBy(p => p.Id).ToDictionary(p => p.Id));
    }

    /// <summary>The check to hand to <see cref="IWorkspaceManager"/>, or null when everything is allowed.</summary>
    public Func<SavedWorkspaceInfo, bool>? Filter => _remote is null ? null : Allows;

    public bool Allows(SavedWorkspaceInfo workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (_remote is null)
        {
            return true;
        }

        return !workspace.HasUnknownOrigin
            && workspace.SourceProfiles.All(source =>
                _profiles.TryGetValue(source.Id, out var profile) && profile.EnabledForAgents && _remote.AllowsProfile(profile.Name));
    }

    /// <summary>
    /// The current names of the profiles a saved workspace's tables came from, for listing; a
    /// profile that no longer exists is shown by the name it had when the rows were loaded.
    /// </summary>
    public static IReadOnlyList<string> ProfileNames(SavedWorkspaceInfo workspace, IReadOnlyList<Profile> profiles)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(profiles);
        return workspace.SourceProfiles
            .Select(s => profiles.FirstOrDefault(p => p.Id == s.Id)?.Name ?? s.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
