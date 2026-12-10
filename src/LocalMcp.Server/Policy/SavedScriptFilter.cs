using LocalMcp.Core.Contracts;

namespace LocalMcp.Server.Policy;

/// <summary>
/// Which saved scripts a remote session may see and run. A saved script is the user's own text
/// and may name any profile, so a script whose name, description, parameters or source mention
/// a profile outside the client's policy is left out of <c>list_saved_scripts</c> and is
/// unknown to <c>run_saved_script</c>; otherwise listing it would reveal that the profile
/// exists. The match is a plain case-insensitive substring, so it errs on hiding. A script
/// that builds a profile name at run time reveals nothing by its text, and its
/// <c>open()</c> is refused like any other.
/// </summary>
internal sealed class SavedScriptFilter
{
    private static readonly SavedScriptFilter All = new([]);

    private readonly IReadOnlyList<string> _hiddenProfiles;

    private SavedScriptFilter(IReadOnlyList<string> hiddenProfiles)
    {
        _hiddenProfiles = hiddenProfiles;
    }

    /// <summary>The filter for <paramref name="policy"/>: every script for a local session.</summary>
    public static async Task<SavedScriptFilter> ForAsync(SessionPolicy policy, IProfileStore profiles, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(profiles);
        if (!policy.IsRemote)
        {
            return All;
        }

        var all = await profiles.ListAsync(cancellationToken).ConfigureAwait(false);
        return new SavedScriptFilter(all.Select(p => p.Name).Where(n => !policy.AllowsProfile(n)).ToList());
    }

    public bool Allows(SavedScript script)
    {
        ArgumentNullException.ThrowIfNull(script);
        if (_hiddenProfiles.Count == 0)
        {
            return true;
        }

        IEnumerable<string?> texts =
        [
            script.Name,
            script.Description,
            script.Source,
            .. script.Parameters.SelectMany(p => new[] { p.Name, p.Description }),
        ];
        return !texts.Any(text => text is not null && _hiddenProfiles.Any(name => text.Contains(name, StringComparison.OrdinalIgnoreCase)));
    }
}
