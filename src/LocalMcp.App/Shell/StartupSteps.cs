using LocalMcp.App.Composition;

namespace LocalMcp.App.Shell;

/// <summary>Runs the app's <see cref="IStartupStep"/>s (PLAN 7j) before the host starts.</summary>
public static class StartupSteps
{
    /// <summary>
    /// Runs <paramref name="steps"/> in <see cref="IStartupStep.Order"/>, one at a time, on the
    /// caller's context (the UI thread in the app). Returns false as soon as one step does: the
    /// later steps do not run and the app must end without starting the host. An exception from
    /// a step is the caller's start-up failure.
    /// </summary>
    public static async Task<bool> RunAsync(IEnumerable<IStartupStep> steps, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(steps);

        // OrderBy is stable: steps of the same order run as they were registered.
        foreach (var step in steps.OrderBy(s => s.Order).ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await step.RunAsync(cancellationToken).ConfigureAwait(true))
            {
                return false;
            }
        }

        return true;
    }
}
