using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Features.Profiles;
using LocalMcp.Core.Contracts;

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

/// <summary>
/// Edits one saved script, new or existing (SPEC 9.5). The store validates names, source and
/// parameters; its messages are shown under the form.
/// </summary>
/// <remarks>
/// "Allow writes without asking" approves one exact source. The editor remembers the source it
/// was given for (when the script was opened with it on, when the box was ticked, or when it
/// was saved). Saving another source with the box still ticked asks the user to confirm it
/// again; if they do not, the box is cleared and the script is saved without it.
/// </remarks>
internal sealed partial class ScriptEditorViewModel : ObservableObject
{
    public const string AllowWritesWarning =
        "When this is on, the script's conn.exec calls run without the approval prompt on profiles in 'ask' mode: " +
        "you approve this exact source by saving it. Profiles in 'never' mode still refuse every write. " +
        "If the source changes later, you are asked to confirm this again.";

    private readonly IScriptLibrary _library;
    private readonly IConfirmationPrompt _confirm;

    /// <summary>The source "allow writes without asking" was given for; null while the box is off.</summary>
    private string? _approvedSource;

    public ScriptEditorViewModel(SavedScript? existing, IScriptLibrary library, IConfirmationPrompt confirm, string? draftSource = null)
    {
        _library = library;
        _confirm = confirm;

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

        // Set after Source: the stored flag was given for the stored source.
        AllowWritesWithoutAsking = existing?.AllowWritesWithoutAsking ?? false;
    }

    /// <summary>Raised after a successful save, with the script as sent to the store.</summary>
    public event EventHandler<SavedScript>? Saved;

    public Guid Id { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Heading))]
    public partial bool IsNew { get; private set; }

    public string Heading => IsNew ? "New script" : "Edit script";

    [ObservableProperty]
    public partial string Name { get; set; }

    [ObservableProperty]
    public partial string Description { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceChangedSinceApproval))]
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
            errors.Add("Name is required.");
        }

        for (var i = 0; i < Parameters.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(Parameters[i].Name))
            {
                errors.Add($"Parameter {i + 1} (args[{i}]) needs a name.");
            }
        }

        if (errors.Count > 0)
        {
            ErrorMessage = string.Join(Environment.NewLine, errors);
            return;
        }

        var writesTurnedOff = false;
        if (SourceChangedSinceApproval && !_confirm.Confirm(
            "Allow writes without asking",
            "The source changed after 'Allow writes without asking' was turned on. Keep allowing this script's " +
            "conn.exec calls without the approval prompt for the new source?" + Environment.NewLine + Environment.NewLine +
            "Yes: keep it for the source you are saving." + Environment.NewLine +
            "No: save the script with the setting turned off, so its writes ask for approval again."))
        {
            AllowWritesWithoutAsking = false;
            writesTurnedOff = true;
        }

        var script = new SavedScript
        {
            Id = Id,
            Name = name,
            Description = Description.Trim(),
            Source = Source,
            Parameters = Parameters.Select(p => new ScriptParameter(p.Name.Trim(), p.Description.Trim(), p.Required)).ToList(),
            EnabledForAgents = EnabledForAgents,
            AllowWritesWithoutAsking = AllowWritesWithoutAsking,
        };

        try
        {
            await _library.SaveAsync(script).ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            var message = ex.Code == ErrorCode.Usage ? ex.Message : $"{ex.Code.ToWire()}: {ex.Message}";
            ErrorMessage = writesTurnedOff
                ? message + Environment.NewLine + "'Allow writes without asking' was turned off because the source changed."
                : message;
            return;
        }

        // The confirmed (or newly ticked) setting now belongs to the saved source.
        _approvedSource = script.AllowWritesWithoutAsking ? script.Source : null;
        OnPropertyChanged(nameof(SourceChangedSinceApproval));
        Name = name;
        IsNew = false;
        Notice = null;
        InfoMessage = writesTurnedOff
            ? "Saved. 'Allow writes without asking' was turned off because the source changed: this script's writes ask for approval again."
            : "Saved.";
        Saved?.Invoke(this, script);
    }
}
