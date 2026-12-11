using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.App.Features.Scripts;

/// <summary>One row of the parameter table; parameter i is <c>args[i]</c> in the script.</summary>
internal sealed partial class ScriptParameterRow : ObservableObject
{
    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Description { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool Required { get; set; } = true;
}

/// <summary>A choice in the editor's language box.</summary>
internal sealed record ScriptLanguageOption(string Label, ScriptLanguage Value)
{
    public override string ToString() => Label;
}

/// <summary>
/// Edits one saved script, new or existing (SPEC 9.5). The store validates names, source and
/// parameters; its messages are shown under the form.
/// </summary>
/// <remarks>
/// "Allow writes without asking" approves one exact source. The editor remembers the source it
/// was given for (when the script was opened with it on, when the box was ticked, or when it
/// was saved). Saving another source with the box still ticked asks the user to confirm it
/// again; if they do not, the box is cleared and the script is saved without it.
/// <para>
/// A new script chooses its language (PLAN 7h); a saved script keeps it. A Python script can be
/// marked "run without asking", which approves one exact source (and so its PEP 723 packages)
/// the same way: changing the source asks to confirm it again, and otherwise clears it.
/// </para>
/// </remarks>
internal sealed partial class ScriptEditorViewModel : ObservableObject
{
    private readonly IScriptLibrary _library;
    private readonly IConfirmationPrompt _confirm;
    private readonly IPythonRuntime? _python;

    /// <summary>The source "allow writes without asking" was given for; null while the box is off.</summary>
    private string? _approvedSource;

    /// <summary>The source "run without asking" was given for; null while the box is off.</summary>
    private string? _runApprovedSource;

    /// <param name="existing">The script to edit, or null for a new one.</param>
    /// <param name="library">The store.</param>
    /// <param name="confirm">Asks to confirm a pre-approval again after the source changed.</param>
    /// <param name="draftSource">A new script's source, e.g. from the activity log.</param>
    /// <param name="python">Reads a Python script's packages; null when Python is not part of this build.</param>
    /// <param name="draftLanguage">A new script's language.</param>
    public ScriptEditorViewModel(
        SavedScript? existing,
        IScriptLibrary library,
        IConfirmationPrompt confirm,
        string? draftSource = null,
        IPythonRuntime? python = null,
        ScriptLanguage draftLanguage = ScriptLanguage.JavaScript)
    {
        _library = library;
        _confirm = confirm;
        _python = python;
        Language = existing?.Language ?? draftLanguage;

        Id = existing?.Id ?? Guid.NewGuid();
        IsNew = existing is null;
        Name = existing?.Name ?? string.Empty;
        Description = existing?.Description ?? string.Empty;
        Source = existing?.Source ?? draftSource ?? string.Empty;
        EnabledForAgents = existing?.EnabledForAgents ?? true;
        foreach (var p in existing?.Parameters ?? [])
        {
            Parameters.Add(new ScriptParameterRow { Name = p.Name, Description = p.Description, Required = p.Required });
        }

        // Set after Source: the stored flags were given for the stored source.
        AllowWritesWithoutAsking = existing?.AllowWritesWithoutAsking ?? false;
        RunWithoutAsking = existing is { Language: ScriptLanguage.Python, RunWithoutAsking: true };
        Packages = IsPython ? PythonPackages.Of(_python, Source) : PythonPackages.None;

        // Saving from the editor counts as review (PLAN 7e): the saved script never needs
        // review, and whether it is enabled stays the user's choice in the form.
        if (existing is { NeedsReview: true })
        {
            Notice = T.Get("Scripts.EditUnreviewedNotice");
        }
    }

    /// <summary>Raised after a successful save, with the script as sent to the store.</summary>
    public event EventHandler<SavedScript>? Saved;

    public Guid Id { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Heading), nameof(CanChooseLanguage))]
    public partial bool IsNew { get; private set; }

    /// <summary>JavaScript or Python; chosen for a new script, fixed once saved.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPython), nameof(SourceHint), nameof(SourceChangedSinceRunApproval))]
    public partial ScriptLanguage Language { get; set; }

    public static IReadOnlyList<ScriptLanguageOption> LanguageOptions { get; } =
    [
        new("JavaScript", ScriptLanguage.JavaScript),
        new("Python", ScriptLanguage.Python),
    ];

    /// <summary>Only a new script chooses its language.</summary>
    public bool CanChooseLanguage => IsNew;

    public bool IsPython => Language == ScriptLanguage.Python;

    /// <summary>How the source runs, under the source box.</summary>
    public string SourceHint => T.Get(IsPython ? "Scripts.SourceHintPython" : "Scripts.SourceHint");

    /// <summary>A Python script's PEP 723 block as the runtime reads it (refreshed as the source changes).</summary>
    [ObservableProperty]
    public partial PythonPackages Packages { get; private set; }

    public string Heading => T.Get(IsNew ? "Scripts.HeadingNew" : "Scripts.HeadingEdit");

    [ObservableProperty]
    public partial string Name { get; set; }

    [ObservableProperty]
    public partial string Description { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceChangedSinceApproval), nameof(SourceChangedSinceRunApproval))]
    public partial string Source { get; set; }

    public ObservableCollection<ScriptParameterRow> Parameters { get; } = [];

    [ObservableProperty]
    public partial bool EnabledForAgents { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceChangedSinceApproval))]
    public partial bool AllowWritesWithoutAsking { get; set; }

    /// <summary>The box is on, but for an earlier source: saving asks to confirm it again.</summary>
    public bool SourceChangedSinceApproval =>
        AllowWritesWithoutAsking && !string.Equals(Source, _approvedSource, StringComparison.Ordinal);

    /// <summary>Python only: each run skips the approval prompt (PLAN 7h). Saved only for Python.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceChangedSinceRunApproval))]
    public partial bool RunWithoutAsking { get; set; }

    /// <summary>"Run without asking" is on, but for an earlier source: saving asks to confirm it again.</summary>
    public bool SourceChangedSinceRunApproval =>
        IsPython && RunWithoutAsking && !string.Equals(Source, _runApprovedSource, StringComparison.Ordinal);

    /// <summary>Validation or save error shown under the form; null when there is none.</summary>
    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    /// <summary>Feedback after saving, shown next to the Save button.</summary>
    [ObservableProperty]
    public partial string? InfoMessage { get; private set; }

    /// <summary>A note at the top of the form, e.g. where a draft came from; cleared by a successful save.</summary>
    [ObservableProperty]
    public partial string? Notice { get; set; }

    partial void OnAllowWritesWithoutAskingChanged(bool value) => _approvedSource = value ? Source : null;

    partial void OnRunWithoutAskingChanged(bool value) => _runApprovedSource = value ? Source : null;

    partial void OnSourceChanged(string value) => RefreshPackages();

    partial void OnLanguageChanged(ScriptLanguage value) => RefreshPackages();

    /// <summary>Reads the packages again; only a Python script has them.</summary>
    private void RefreshPackages()
    {
        if (IsPython)
        {
            Packages = PythonPackages.Of(_python, Source);
        }
    }

    [RelayCommand]
    private void AddParameter() => Parameters.Add(new ScriptParameterRow());

    [RelayCommand]
    private void RemoveParameter(ScriptParameterRow? row)
    {
        if (row is not null)
        {
            Parameters.Remove(row);
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        ErrorMessage = null;
        InfoMessage = null;

        var errors = new List<string>();
        var name = Name.Trim();
        if (name.Length == 0)
        {
            errors.Add(T.Get("Scripts.NameRequired"));
        }

        for (var i = 0; i < Parameters.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(Parameters[i].Name))
            {
                errors.Add(T.Format("Scripts.ParameterNeedsName", i + 1, i));
            }
        }

        if (errors.Count > 0)
        {
            ErrorMessage = string.Join(Environment.NewLine, errors);
            return;
        }

        var writesTurnedOff = false;
        if (SourceChangedSinceApproval && !_confirm.Confirm(
            T.Get("Scripts.AllowWritesWithoutAsking"),
            T.Get("Scripts.ConfirmWritesQuestion") + Environment.NewLine + Environment.NewLine +
            T.Get("Scripts.ConfirmWritesYes") + Environment.NewLine +
            T.Get("Scripts.ConfirmWritesNo")))
        {
            AllowWritesWithoutAsking = false;
            writesTurnedOff = true;
        }

        var runTurnedOff = false;
        if (SourceChangedSinceRunApproval && !_confirm.Confirm(
            T.Get("Scripts.RunWithoutAsking"),
            T.Get("Scripts.ConfirmRunQuestion") + Environment.NewLine + Environment.NewLine +
            T.Get("Scripts.ConfirmRunYes") + Environment.NewLine +
            T.Get("Scripts.ConfirmRunNo")))
        {
            RunWithoutAsking = false;
            runTurnedOff = true;
        }

        var script = new SavedScript
        {
            Id = Id,
            Name = name,
            Description = Description.Trim(),
            Language = Language,
            Source = Source,
            Parameters = Parameters.Select(p => new ScriptParameter(p.Name.Trim(), p.Description.Trim(), p.Required)).ToList(),
            EnabledForAgents = EnabledForAgents,
            AllowWritesWithoutAsking = AllowWritesWithoutAsking,
            RunWithoutAsking = IsPython && RunWithoutAsking,
            NeedsReview = false,
        };

        try
        {
            await _library.SaveAsync(script).ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            var message = ex.Code == ErrorCode.Usage ? CoreText.ForUser(ex) : $"{ex.Code.ToWire()}: {CoreText.ForUser(ex)}";
            var lines = new List<string> { message };
            if (writesTurnedOff)
            {
                lines.Add(T.Get("Scripts.WritesTurnedOff"));
            }

            if (runTurnedOff)
            {
                lines.Add(T.Get("Scripts.RunTurnedOff"));
            }

            ErrorMessage = string.Join(Environment.NewLine, lines);
            return;
        }

        // The confirmed (or newly ticked) settings now belong to the saved source.
        _approvedSource = script.AllowWritesWithoutAsking ? script.Source : null;
        _runApprovedSource = script.RunWithoutAsking ? script.Source : null;
        OnPropertyChanged(nameof(SourceChangedSinceApproval));
        OnPropertyChanged(nameof(SourceChangedSinceRunApproval));
        Name = name;
        IsNew = false;
        Notice = null;
        InfoMessage = (writesTurnedOff, runTurnedOff) switch
        {
            (true, false) => T.Get("Scripts.SavedWritesTurnedOff"),
            (false, true) => T.Get("Scripts.SavedRunTurnedOff"),
            (true, true) => T.Get("Scripts.SavedWritesTurnedOff") + Environment.NewLine + T.Get("Scripts.RunTurnedOff"),
            _ => T.Get("Scripts.Saved"),
        };
        Saved?.Invoke(this, script);
    }
}
