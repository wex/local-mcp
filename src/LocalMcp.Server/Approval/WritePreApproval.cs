using LocalMcp.Core.Contracts;

namespace LocalMcp.Server.Approval;

/// <summary>
/// The user's standing approval of one saved script's writes (SPEC 9.5): the user marked the
/// script "allow writes without asking" when saving that exact source in the app. Passed to
/// <see cref="WriteGate.AuthorizeAsync(ApprovalRequest, WritePreApproval?, CancellationToken)"/>
/// it skips the prompt on profiles in <see cref="WriteMode.Ask"/>; it changes nothing for
/// <see cref="WriteMode.Never"/> or <see cref="WriteMode.Allow"/>.
/// </summary>
/// <remarks>
/// The only way to get one is <see cref="For"/>, from a <see cref="SavedScript"/> that the
/// library returned with <see cref="SavedScript.AllowWritesWithoutAsking"/> set. Agents cannot
/// create or change saved scripts, and no tool argument maps to this type, so <c>run_js</c>
/// and agent arguments cannot produce it.
/// </remarks>
internal sealed class WritePreApproval
{
    private WritePreApproval(string scriptName)
    {
        ScriptName = scriptName;
    }

    /// <summary>The saved script the user approved.</summary>
    public string ScriptName { get; }

    /// <summary>What the activity log says about a write that ran without a prompt because of this approval.</summary>
    public string ActivityNote =>
        $"Pre-approved: saved script '{ScriptName}' may write without asking, so no approval prompt was shown.";

    /// <summary>The pre-approval of <paramref name="script"/>, or null when the user did not allow its writes without asking.</summary>
    public static WritePreApproval? For(SavedScript script)
    {
        ArgumentNullException.ThrowIfNull(script);
        return script.AllowWritesWithoutAsking ? new WritePreApproval(script.Name) : null;
    }
}

/// <summary>Why <see cref="WriteGate"/> let a write through.</summary>
internal enum WriteAuthorization
{
    /// <summary>The profile's write mode is <see cref="WriteMode.Allow"/>.</summary>
    Allowed,

    /// <summary>The user allowed it at the prompt.</summary>
    Approved,

    /// <summary>The profile asks, but a <see cref="WritePreApproval"/> skipped the prompt.</summary>
    PreApproved,
}
