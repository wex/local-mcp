using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.App.Features.Scripts;

/// <summary>
/// The review of a script that needs it (PLAN 7e), usually one imported from a project package:
/// what agents would see, the full source read-only, the profiles it opens and whether it
/// writes. "Approve and enable" is the one way to enable such a script besides saving it from
/// the editor. The review never pre-approves writes, and never marks a Python script to run
/// without asking (PLAN 7h): it shows the language and, for Python, the packages the script
/// declares.
/// </summary>
internal sealed partial class ScriptReviewViewModel : ObservableObject
{
    private readonly IScriptLibrary _library;

    /// <param name="script">The script under review.</param>
    /// <param name="library">The store.</param>
    /// <param name="python">Reads a Python script's packages; null when Python is not part of this build.</param>
    public ScriptReviewViewModel(SavedScript script, IScriptLibrary library, IPythonRuntime? python = null)
    {
        ArgumentNullException.ThrowIfNull(script);
        Script = script;
        _library = library;
        Scan = ScriptSourceScan.Of(script.Source, script.Language);
        Packages = IsPython ? PythonPackages.Of(python, script.Source) : PythonPackages.None;
    }

    /// <summary>Raised after the script was approved, with the script as stored.</summary>
    public event EventHandler<SavedScript>? Approved;

    /// <summary>Raised when the user asks to edit the script instead.</summary>
    public event EventHandler? EditRequested;

    /// <summary>Raised by Close.</summary>
    public event EventHandler? Closed;

    /// <summary>The script under review, exactly as it was read: approving stores this source.</summary>
    public SavedScript Script { get; }

    public Guid Id => Script.Id;

    public string Name => Script.Name;

    public string Description => Script.Description.Length > 0 ? Script.Description : T.Get("Scripts.ReviewNoDescription");

    public IReadOnlyList<ScriptParameter> Parameters => Script.Parameters;

    public bool HasParameters => Script.Parameters.Count > 0;

    public string Source => Script.Source;

    public ScriptLanguage Language => Script.Language;

    /// <summary>"JavaScript" or "Python".</summary>
    public string LanguageText => Script.Language.ToString();

    public bool IsPython => Script.Language == ScriptLanguage.Python;

    /// <summary>A Python script's PEP 723 block as the runtime reads it.</summary>
    public PythonPackages Packages { get; }

    /// <summary>The warning above a Python script's review: what approving it lets agents run.</summary>
    public static string PythonWarning => T.Get("Scripts.ReviewPythonWarning");

    /// <summary>How the profiles list was found: <c>open(...)</c>, or <c>localmcp.open(...)</c> in Python.</summary>
    public string ProfilesHint => T.Get(IsPython ? "Scripts.ReviewProfilesHintPython" : "Scripts.ReviewProfilesHint");

    public string ComputedProfileText => T.Get(IsPython ? "Scripts.ReviewComputedProfilePython" : "Scripts.ReviewComputedProfile");

    public ScriptSourceScan Scan { get; }

    /// <summary>The profile names found in <c>open(...)</c>, comma-separated, or a sentence saying none were found.</summary>
    public string OpenedProfilesText => Scan.OpenedProfiles.Count > 0
        ? string.Join(", ", Scan.OpenedProfiles)
        : T.Get(IsPython ? "Scripts.ReviewNoProfilesPython" : "Scripts.ReviewNoProfiles");

    public bool OpensComputedName => Scan.OpensComputedName;

    public bool CallsExec => Scan.CallsExec;

    public string WritesText => T.Get(Scan.CallsExec ? "Scripts.ReviewCallsExec" : "Scripts.ReviewNoExec");

    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApproveCommand))]
    public partial bool IsBusy { get; private set; }

    private bool CanApprove() => !IsBusy;

    /// <summary>Clears "needs review" and enables the script for agents; writes and Python runs keep asking.</summary>
    [RelayCommand(CanExecute = nameof(CanApprove))]
    private async Task ApproveAsync()
    {
        ErrorMessage = null;
        IsBusy = true;
        var approved = Script with
        {
            NeedsReview = false,
            EnabledForAgents = true,
            AllowWritesWithoutAsking = false,
            RunWithoutAsking = false,
        };
        try
        {
            await _library.SaveAsync(approved).ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            ErrorMessage = ex.Code == ErrorCode.Usage ? CoreText.ForUser(ex) : $"{ex.Code.ToWire()}: {CoreText.ForUser(ex)}";
            return;
        }
        finally
        {
            IsBusy = false;
        }

        Approved?.Invoke(this, approved);
    }

    [RelayCommand]
    private void Edit() => EditRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void Close() => Closed?.Invoke(this, EventArgs.Empty);
}
