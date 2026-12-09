using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Features.Approval;

/// <summary>
/// The app's <see cref="IApprovalService"/> (SPEC 7.2): one modeless window per request, so
/// several requests can wait at once and be answered in any order. The server owns the
/// two-minute timeout and cancels the token; the window is then closed and
/// <see cref="OperationCanceledException"/> is thrown.
/// </summary>
internal sealed class ApprovalService : IApprovalService
{
    private readonly IApprovalPresenter _presenter;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly List<ApprovalPromptViewModel> _pending = [];

    public ApprovalService(IApprovalPresenter presenter, TimeProvider time)
    {
        _presenter = presenter;
        _time = time;
    }

    /// <summary>Prompts waiting for an answer, oldest first.</summary>
    public IReadOnlyList<ApprovalPromptViewModel> Pending
    {
        get
        {
            lock (_gate)
            {
                return [.. _pending];
            }
        }
    }

    public async Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var prompt = new ApprovalPromptViewModel(request, _time.GetUtcNow());
        lock (_gate)
        {
            _pending.Add(prompt);
        }

        try
        {
            await _presenter.ShowAsync(prompt).ConfigureAwait(false);
            return await prompt.Decision.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _pending.Remove(prompt);
            }

            await _presenter.CloseAsync(prompt).ConfigureAwait(false);
        }
    }
}
