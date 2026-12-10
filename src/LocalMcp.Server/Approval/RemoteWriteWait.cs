namespace LocalMcp.Server.Approval;

/// <summary>
/// How a remote client's write waits for the user (PLAN 7e). A cloud client's call is cut by
/// its time cap (<c>ClientPolicy.Timeout</c>, 25 s by default) and by the vendor's and the
/// tunnel's limits (30-125 s, decision 0001), so a write cannot wait two minutes as a local
/// one does. The call waits at most <see cref="MaxWait"/>, and ends <see cref="Margin"/> before
/// its cap. Then:
/// <list type="bullet">
/// <item><c>db_exec</c> (<see cref="WaitsForRetry"/>): the prompt stays open for
/// <see cref="PendingLifetime"/> and the call fails with <c>APPROVAL_PENDING</c>; an identical
/// retry uses the answer (<see cref="PendingWriteApprovals"/>).</item>
/// <item>A script's write (the short window): the prompt closes and the write fails with
/// <c>APPROVAL_TIMEOUT</c>; a script cannot be resumed.</item>
/// </list>
/// </summary>
internal sealed record RemoteWriteWait
{
    private RemoteWriteWait(Guid principalId, DateTimeOffset? callEndsAt, bool waitsForRetry)
    {
        PrincipalId = principalId;
        CallEndsAt = callEndsAt;
        WaitsForRetry = waitsForRetry;
    }

    /// <summary>The longest a call waits for the user's answer.</summary>
    public static TimeSpan MaxWait { get; } = TimeSpan.FromSeconds(20);

    /// <summary>How long before the call's time cap the wait ends, so the answer still reaches the agent.</summary>
    public static TimeSpan Margin { get; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a pending <c>db_exec</c> prompt stays open for the agent's retry.</summary>
    public static TimeSpan PendingLifetime { get; } = TimeSpan.FromMinutes(10);

    /// <summary>The remote client (token or OAuth grant) the write is for; stable across its MCP sessions.</summary>
    public Guid PrincipalId { get; }

    /// <summary>When the call's time cap stops it, or null when the client has no cap.</summary>
    public DateTimeOffset? CallEndsAt { get; }

    /// <summary>True for <c>db_exec</c>: unanswered, the write is pending and an identical retry uses the answer.</summary>
    public bool WaitsForRetry { get; }

    /// <summary>A <c>db_exec</c> call: wait, then retry.</summary>
    public static RemoteWriteWait ForRetry(Guid principalId, DateTimeOffset? callEndsAt) => new(principalId, callEndsAt, waitsForRetry: true);

    /// <summary>A script's write: the short window only.</summary>
    public static RemoteWriteWait ShortWindow(Guid principalId, DateTimeOffset? callEndsAt) => new(principalId, callEndsAt, waitsForRetry: false);

    /// <summary>When a call that started at <paramref name="startedAt"/> is stopped by a cap of <paramref name="cap"/>; null without a cap.</summary>
    public static DateTimeOffset? EndOf(DateTimeOffset startedAt, TimeSpan? cap) => cap is { } c && c > TimeSpan.Zero ? startedAt + c : null;

    /// <summary>
    /// How long the call may still wait for the user at <paramref name="now"/>:
    /// <c>min(MaxWait, CallEndsAt - now - Margin)</c>, and zero when that is not positive.
    /// </summary>
    public TimeSpan WaitAt(DateTimeOffset now)
    {
        var wait = MaxWait;
        if (CallEndsAt is { } end && end - now - Margin < wait)
        {
            wait = end - now - Margin;
        }

        return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
    }
}
