using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.App.Features.Project;

/// <summary>How the first-use dialog ended.</summary>
internal enum FirstUseOutcome
{
    /// <summary>Not answered: the window was closed, or is still open. Nothing was changed.</summary>
    Unanswered,

    UsedAsIs,

    Reviewed,

    /// <summary>An answer was given but a store failed; <see cref="FirstUseViewModel.Error"/> says why.</summary>
    Failed,
}

/// <summary>One line of the dialog's list of what the project holds.</summary>
internal sealed record FirstUseCount(string Label, string Value);

/// <summary>
/// The first-use dialog of a portable project (PLAN 7j): what the project holds, what in it acts
/// without asking, what happens whichever choice is made, and the two answers. An answer is
/// carried out by <see cref="IFirstUse"/>; the dialog closes after it (<see cref="CloseRequested"/>)
/// whether it worked or not, and <see cref="Outcome"/> tells the start-up step which.
/// </summary>
internal sealed partial class FirstUseViewModel : ObservableObject
{
    private readonly IFirstUse _firstUse;

    public FirstUseViewModel(FirstUseSummary summary, IFirstUse firstUse)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(firstUse);
        _firstUse = firstUse;
        Summary = summary;

        Counts =
        [
            Count("Project.CountProfiles", summary.Profiles),
            Count("Project.CountApis", summary.Apis),
            Count("Project.CountJavaScriptScripts", summary.JavaScriptScripts),
            Count("Project.CountPythonScripts", summary.PythonScripts),
            Count("Project.CountSavedWorkspaces", summary.SavedWorkspaces),
            Count("Project.CountSharedFolders", summary.SharedFolders),
        ];

        var warnings = new List<string>();
        if (summary.WritesWithoutAsking.Count > 0)
        {
            warnings.Add(T.Format("Project.WarningWrites", Names(summary.WritesWithoutAsking)));
        }

        if (summary.ScriptsWithoutAsking.Count > 0)
        {
            warnings.Add(T.Format("Project.WarningScripts", Names(summary.ScriptsWithoutAsking)));
        }

        if (summary.PythonOn)
        {
            warnings.Add(T.Get("Project.WarningPython"));
        }

        Warnings = warnings;

        var eitherWay = new List<string>();
        if (summary.AbsoluteFolders.Count > 0)
        {
            eitherWay.Add(T.Format("Project.EitherWayFolders", Names(summary.AbsoluteFolders)));
        }

        if (summary.AbsoluteSqliteProfiles.Count > 0)
        {
            eitherWay.Add(T.Format("Project.EitherWaySqlite", Names(summary.AbsoluteSqliteProfiles)));
        }

        if (summary.SecretsToEnter > 0)
        {
            eitherWay.Add(T.Format("Project.EitherWaySecrets", summary.SecretsToEnter));
        }

        if (eitherWay.Count == 0)
        {
            eitherWay.Add(T.Get("Project.EitherWayNothing"));
        }

        EitherWay = eitherWay;
    }

    /// <summary>Raised once, after an answer was carried out or failed: the window closes itself.</summary>
    public event EventHandler? CloseRequested;

    public FirstUseSummary Summary { get; }

    public string Title => T.Format("Project.FirstUseTitle", Summary.ProjectName);

    public IReadOnlyList<FirstUseCount> Counts { get; }

    /// <summary>Whether anything in the project acts without asking; the warning block is shown only then.</summary>
    public bool HasWarning => Warnings.Count > 0;

    /// <summary>What acts without asking: sources in write mode Allow, pre-approved scripts, Python being on.</summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>What happens whichever answer is given; never empty.</summary>
    public IReadOnlyList<string> EitherWay { get; }

    public FirstUseOutcome Outcome { get; private set; }

    /// <summary>Why the answer failed, for the user; null unless <see cref="Outcome"/> is <see cref="FirstUseOutcome.Failed"/>.</summary>
    public string? Error { get; private set; }

    /// <summary>An answer is being carried out; the window does not close meanwhile.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UseAsIsCommand), nameof(ReviewFirstCommand))]
    public partial bool IsBusy { get; private set; }

    private bool CanAnswer => !IsBusy && Outcome == FirstUseOutcome.Unanswered;

    [RelayCommand(CanExecute = nameof(CanAnswer))]
    private Task UseAsIsAsync() => AnswerAsync(FirstUseOutcome.UsedAsIs, _firstUse.UseAsIsAsync);

    [RelayCommand(CanExecute = nameof(CanAnswer))]
    private Task ReviewFirstAsync() => AnswerAsync(FirstUseOutcome.Reviewed, _firstUse.ReviewFirstAsync);

    private async Task AnswerAsync(FirstUseOutcome answer, Func<CancellationToken, Task> carryOut)
    {
        if (!CanAnswer)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await carryOut(CancellationToken.None).ConfigureAwait(true);
            Outcome = answer;
        }
        catch (Exception ex) when (ex is LocalMcpException or IOException or UnauthorizedAccessException)
        {
            // The answer is recorded last, so the next start asks again.
            Error = CoreText.ForUser(ex);
            Outcome = FirstUseOutcome.Failed;
        }
        finally
        {
            IsBusy = false;
        }

        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private static FirstUseCount Count(string key, int value) => new(T.Get(key), value.ToString("N0", CultureInfo.CurrentCulture));

    private static string Names(IReadOnlyList<string> names) => string.Join(", ", names);
}
