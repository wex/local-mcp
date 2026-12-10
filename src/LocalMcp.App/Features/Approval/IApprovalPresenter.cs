namespace LocalMcp.App.Features.Approval;

/// <summary>
/// Shows and closes approval prompts. Both methods may be called from any thread; the WPF
/// implementation (<see cref="WindowApprovalPresenter"/>) marshals to the UI thread. Tests
/// substitute a fake that answers through the prompt's commands.
/// </summary>
internal interface IApprovalPresenter
{
    Task ShowAsync(ApprovalPromptViewModel prompt);

    /// <summary>
    /// Calls <see cref="ApprovalPromptViewModel.Expire"/> on the UI thread (the prompt's
    /// commands notify the window's buttons) and closes the prompt's window if it is still
    /// open. Safe to call more than once.
    /// </summary>
    Task CloseAsync(ApprovalPromptViewModel prompt);

    /// <summary>
    /// Brings the prompt's window to the front (the user clicked its Windows notification). Does
    /// nothing when the prompt is closed.
    /// </summary>
    Task ActivateAsync(ApprovalPromptViewModel prompt);
}
