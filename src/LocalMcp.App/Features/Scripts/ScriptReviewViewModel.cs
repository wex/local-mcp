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
/// the editor. The review never pre-approves writes.
/// </summary>
internal sealed partial class ScriptReviewViewModel : ObservableObject
{
    private readonly IScriptLibrary _library;

    public ScriptReviewViewModel(SavedScript script, IScriptLibrary library)
    {
        ArgumentNullException.ThrowIfNull(script);
        Script = script;
        _library = library;
        Scan = ScriptSourceScan.Of(script.Source);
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

    public ScriptSourceScan Scan { get; }

    /// <summary>The profile names found in <c>open(...)</c>, comma-separated, or a sentence saying none were found.</summary>
    public string OpenedProfilesText => Scan.OpenedProfiles.Count > 0
        ? string.Join(", ", Scan.OpenedProfiles)
        : T.Get("Scripts.ReviewNoProfiles");

    public bool OpensComputedName => Scan.OpensComputedName;

    public bool CallsExec => Scan.CallsExec;

    public string WritesText => T.Get(Scan.CallsExec ? "Scripts.ReviewCallsExec" : "Scripts.ReviewNoExec");

    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApproveCommand))]
    public partial bool IsBusy { get; private set; }

    private bool CanApprove() => !IsBusy;

    /// <summary>Clears "needs review" and enables the script for agents; writes keep asking.</summary>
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
