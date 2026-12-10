using LocalMcp.Core.Contracts;

namespace LocalMcp.Server.Policy;

/// <summary>
/// Which saved workspaces a session may list, open and replace (SPEC 7.4, WP 6B). Local
/// sessions: all. A remote session: only those whose every table has a recorded source, all of
/// them profiles or API sources on the client's allowlists. A saved workspace is refused when it
/// could not be read, when a table has rows of unknown origin (a file import, a DuckDB file, a
/// project package, a table an agent created with SQL, or no record), or when a source profile or
/// API source no longer exists or is disabled for agents. Sources are matched by id, so one
/// renamed since the save is checked by its current name, and a new one that took an old name
/// does not open data from the old one. A profile's id never names an API source and the other
/// way round: the recorded <see cref="SourceProfile.Kind"/> says which store to look in.
/// </summary>
internal sealed class SavedWorkspaceAccess
{
    private static readonly SavedWorkspaceAccess All = new(null, [], []);

    private readonly SessionPolicy? _remote;
    private readonly Dictionary<Guid, Profile> _profiles;
    private readonly Dictionary<Guid, ApiSource> _apis;

    private SavedWorkspaceAccess(SessionPolicy? remote, Dictionary<Guid, Profile> profiles, Dictionary<Guid, ApiSource> apis)
    {
        _remote = remote;
        _profiles = profiles;
        _apis = apis;
    }

    /// <summary>The access of <paramref name="policy"/>'s session, with the profiles and API sources as they are now.</summary>
    /// <param name="policy">The session's policy.</param>
    /// <param name="profiles">The profile store.</param>
    /// <param name="apis">
    /// The API sources as they are now, read only for a remote session; none known (null, or a store
    /// that cannot be read) refuses every saved workspace with API sources.
    /// </param>
    /// <param name="cancellationToken">The call's token.</param>
    public static async Task<SavedWorkspaceAccess> ForAsync(SessionPolicy policy, IProfileStore profiles, Func<CancellationToken, Task<IReadOnlyList<ApiSource>>>? apis, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(profiles);
        if (!policy.IsRemote)
        {
            return All;
        }

        var list = await profiles.ListAsync(cancellationToken).ConfigureAwait(false);
        var sources = apis is null ? [] : await apis(cancellationToken).ConfigureAwait(false);
        return new SavedWorkspaceAccess(
            policy,
            list.DistinctBy(p => p.Id).ToDictionary(p => p.Id),
            sources.DistinctBy(s => s.Id).ToDictionary(s => s.Id));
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

        return !workspace.HasUnknownOrigin && workspace.SourceProfiles.All(Allows);
    }

    private bool Allows(SourceProfile source) => source.Kind switch
    {
        SourceKind.Profile => _profiles.TryGetValue(source.Id, out var profile) && profile.EnabledForAgents && _remote!.AllowsProfile(profile.Name),
        SourceKind.Api => _apis.TryGetValue(source.Id, out var api) && api.EnabledForAgents && _remote!.AllowsApi(api.Name),
        _ => false,
    };

    /// <summary>
    /// The current names of the profiles a saved workspace's tables came from, for listing; a
    /// profile that no longer exists is shown by the name it had when the rows were loaded.
    /// </summary>
    public static IReadOnlyList<string> ProfileNames(SavedWorkspaceInfo workspace, IReadOnlyList<Profile> profiles)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(profiles);
        return Names(workspace, SourceKind.Profile, id => profiles.FirstOrDefault(p => p.Id == id)?.Name);
    }

    /// <summary>As <see cref="ProfileNames"/>, for the API sources a saved workspace's tables came from (PLAN 7g).</summary>
    public static IReadOnlyList<string> ApiNames(SavedWorkspaceInfo workspace, IReadOnlyList<ApiSource> apis)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(apis);
        return Names(workspace, SourceKind.Api, id => apis.FirstOrDefault(a => a.Id == id)?.Name);
    }

    private static List<string> Names(SavedWorkspaceInfo workspace, SourceKind kind, Func<Guid, string?> current) =>
        workspace.SourceProfiles
            .Where(s => s.Kind == kind)
            .Select(s => current(s.Id) ?? s.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
}
