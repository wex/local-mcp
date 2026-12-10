using System.Collections.Concurrent;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Testing;

/// <summary>
/// <see cref="IApprovalService"/> whose prompts stay open until the test answers them, for
/// the remote write paths of PLAN 7e (wait, pending, retry). Records every prompt, whether
/// it is still open, and whether the caller closed it by cancelling.
/// </summary>
public sealed class ManualApprovalService : IApprovalService
{
    private readonly ConcurrentQueue<Prompt> _prompts = new();

    /// <summary>Every prompt shown, oldest first.</summary>
    public IReadOnlyList<Prompt> Prompts => _prompts.ToArray();

    /// <summary>The prompts not yet answered or closed.</summary>
    public IReadOnlyList<Prompt> Open => _prompts.Where(p => !p.IsClosed).ToArray();

    /// <summary>Raised on the caller's thread when a prompt is shown.</summary>
    public event EventHandler<Prompt>? Shown;

    public async Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var prompt = new Prompt(request);
        _prompts.Enqueue(prompt);
        Shown?.Invoke(this, prompt);
        await using var registration = cancellationToken.Register(() => prompt.Cancel()).ConfigureAwait(false);
        return await prompt.Answer.ConfigureAwait(false);
    }

    /// <summary>One prompt: answer it with <see cref="Allow"/> or <see cref="Deny"/>.</summary>
    public sealed class Prompt
    {
        private readonly TaskCompletionSource<ApprovalDecision> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Prompt(ApprovalRequest request) => Request = request;

        public ApprovalRequest Request { get; }

        /// <summary>True once answered or closed by the caller's cancellation.</summary>
        public bool IsClosed => _answer.Task.IsCompleted;

        /// <summary>True when the caller closed the prompt (its token was cancelled) before an answer.</summary>
        public bool WasCancelled => _answer.Task.IsCanceled;

        internal Task<ApprovalDecision> Answer => _answer.Task;

        public void Allow() => _answer.TrySetResult(ApprovalDecision.Allow);

        public void Deny() => _answer.TrySetResult(ApprovalDecision.Deny);

        internal void Cancel() => _answer.TrySetCanceled();
    }
}
