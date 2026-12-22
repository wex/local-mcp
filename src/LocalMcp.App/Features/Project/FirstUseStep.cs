using System.IO;
using LocalMcp.App.Composition;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.App.Features.Project;

/// <summary>
/// Start-up step 200 (PLAN 7j, "First use on a computer"): when this Windows account has not
/// used the portable project on this computer, asks how to open it, before the host starts and
/// so before any agent can connect. An installed copy, an answered project and an empty one
/// pass without a dialog.
/// </summary>
/// <remarks>
/// The step ends the app (false) when the user closes the dialog without answering, which
/// changes nothing; when an answer could not be carried out; and when the project's settings
/// cannot be read at all, because then the app cannot tell what would start acting. In the last
/// two cases the user sees why first. The answer is recorded last, so every one of these asks
/// again at the next start.
/// </remarks>
internal sealed class FirstUseStep : IStartupStep
{
    /// <summary>After the project folder's own checks (100): the dialog needs a usable project.</summary>
    public const int StepOrder = 200;

    private readonly IFirstUse _firstUse;
    private readonly IFirstUseDialog _dialog;

    public FirstUseStep(IFirstUse firstUse, IFirstUseDialog dialog)
    {
        ArgumentNullException.ThrowIfNull(firstUse);
        ArgumentNullException.ThrowIfNull(dialog);
        _firstUse = firstUse;
        _dialog = dialog;
    }

    public int Order => StepOrder;

    public async Task<bool> RunAsync(CancellationToken cancellationToken)
    {
        FirstUseSummary? pending;
        try
        {
            pending = await _firstUse.GetPendingAsync(cancellationToken).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is LocalMcpException or IOException or UnauthorizedAccessException)
        {
            _dialog.ShowError(T.Format("Project.FirstUseNotRead", CoreText.ForUser(ex)));
            return false;
        }

        if (pending is null)
        {
            return true;
        }

        var viewModel = new FirstUseViewModel(pending, _firstUse);
        await _dialog.ShowAsync(viewModel).ConfigureAwait(true);
        if (viewModel.Outcome == FirstUseOutcome.Failed)
        {
            _dialog.ShowError(T.Format("Project.FirstUseFailed", viewModel.Error));
            return false;
        }

        return viewModel.Outcome is FirstUseOutcome.UsedAsIs or FirstUseOutcome.Reviewed;
    }
}
