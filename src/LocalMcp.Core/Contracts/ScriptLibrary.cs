namespace LocalMcp.Core.Contracts;

/// <summary>The language of a saved script (PLAN 7h).</summary>
public enum ScriptLanguage
{
    JavaScript,
    Python,
}

/// <summary>A documented argument of a saved script; <c>args[i]</c> in the script is parameter i.</summary>
/// <param name="Name">Short name, shown to agents ([A-Za-z0-9_], 1-64 characters).</param>
/// <param name="Description">What to pass, shown to agents.</param>
/// <param name="Required">Whether the agent must pass it; missing required arguments fail with <see cref="ErrorCode.Usage"/>.</param>
public sealed record ScriptParameter(string Name, string Description, bool Required = true);

/// <summary>
/// A script the user saved and approved (SPEC 11 phase 3, SPEC 9.5). Created and edited only
/// in the app; agents can list and run saved scripts but never change them.
/// </summary>
public sealed record SavedScript
{
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>Unique, case-insensitive. [A-Za-z0-9._-], 1-64 characters, at least one letter or digit.</summary>
    public required string Name { get; init; }

    /// <summary>What the script does and returns, written for an agent.</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>The script's language (PLAN 7h). Files written before Wave 10 hold JavaScript.</summary>
    public ScriptLanguage Language { get; init; } = ScriptLanguage.JavaScript;

    /// <summary>
    /// The source: JavaScript run exactly like <c>run_js</c> (SPEC 9.1), or Python run like
    /// <c>run_python</c> (SPEC 9.3), with its PEP 723 block.
    /// </summary>
    public required string Source { get; init; }

    /// <summary>The <c>args</c> the script expects, in order.</summary>
    public IReadOnlyList<ScriptParameter> Parameters { get; init; } = [];

    /// <summary>
    /// When true, the script's <c>conn.exec</c> calls run without an approval prompt on
    /// profiles whose write mode is <see cref="WriteMode.Ask"/>: the user approved this exact
    /// source when saving it. Profiles with <see cref="WriteMode.Never"/> still refuse writes.
    /// </summary>
    public bool AllowWritesWithoutAsking { get; init; }

    /// <summary>When false, the script is hidden from agents.</summary>
    public bool EnabledForAgents { get; init; } = true;

    /// <summary>
    /// Python only: the user reviewed this exact source (and its packages) and lets it run
    /// without the per-run approval prompt (PLAN 7h). Changing the source clears it unless
    /// the user confirms again; never set on import. Writes through <c>localmcp</c> still
    /// follow write modes (and <see cref="AllowWritesWithoutAsking"/>).
    /// </summary>
    public bool RunWithoutAsking { get; init; }

    /// <summary>
    /// True for a script that arrived from elsewhere (a project package) and that the user has
    /// not reviewed yet (PLAN 7e). Such a script is never shown to agents, whatever
    /// <see cref="EnabledForAgents"/> says, and the app enables it only through its review.
    /// </summary>
    public bool NeedsReview { get; init; }

    public DateTimeOffset Updated { get; init; }
}

/// <summary>
/// Persistent store of saved scripts under <c>AppPaths.SettingsDirectory</c>. The app's UI
/// writes; tools only read. Same file rules as <see cref="IProfileStore"/>: atomic writes, a
/// file that cannot be used is never overwritten.
/// </summary>
public interface IScriptLibrary
{
    Task<IReadOnlyList<SavedScript>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>Finds a script by name, case-insensitively. Disabled scripts are returned too.</summary>
    Task<SavedScript?> FindAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts or updates by <see cref="SavedScript.Id"/> and sets <see cref="SavedScript.Updated"/>.
    /// Fails with <see cref="ErrorCode.Usage"/> on an invalid or duplicate name, an empty
    /// source, or invalid or duplicate parameter names.
    /// </summary>
    Task SaveAsync(SavedScript script, CancellationToken cancellationToken = default);

    Task RemoveAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Raised after any successful save or remove.</summary>
    event EventHandler? Changed;
}
