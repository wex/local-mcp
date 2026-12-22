using System.IO;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Features.Clients;

/// <summary>What differs between the supported clients.</summary>
/// <param name="Name">Display name.</param>
/// <param name="ClientLabel">Value of <c>--client</c>, shown in the activity log.</param>
/// <param name="ConfigPath">The client's JSON file.</param>
/// <param name="Entry">The <c>mcpServers</c> entry that launches the bridge.</param>
/// <param name="Command">A shell command that adds the same entry, or null when the client has none.</param>
/// <param name="Notes">Shown under the title.</param>
/// <param name="Alternate">Another configuration format the client reads, shown for copying only.</param>
internal sealed record ClientDefinition(
    string Name,
    string ClientLabel,
    string ConfigPath,
    JsonObject Entry,
    string? Command,
    string Notes,
    AlternateFormat? Alternate = null);

/// <summary>A configuration the app shows but does not write.</summary>
/// <param name="Title">Heading, e.g. "VS Code's own mcp.json".</param>
/// <param name="Notes">Where it goes and when to use it.</param>
/// <param name="Snippet">The text to copy.</param>
internal sealed record AlternateFormat(string Title, string Notes, string Snippet);

/// <summary>One client card on the "Connect a client" page (SPEC 10).</summary>
internal sealed partial class ClientSetupViewModel : ObservableObject
{
    private readonly ClientDefinition _client;
    private readonly IClipboardService _clipboard;
    private readonly TimeProvider _time;

    public ClientSetupViewModel(ClientDefinition client, IClipboardService clipboard, TimeProvider time)
    {
        _client = client;
        _clipboard = clipboard;
        _time = time;
        Snippet = McpConfigFile.FormatSnippet(WellKnownNames.ServerName, client.Entry);
        RefreshStatus();
    }

    public string Name => _client.Name;

    public string Notes => _client.Notes;

    public string ConfigPath => _client.ConfigPath;

    public string Snippet { get; }

    public string? Command => _client.Command;

    public bool HasCommand => _client.Command is not null;

    public AlternateFormat? Alternate => _client.Alternate;

    public bool HasAlternate => _client.Alternate is not null;

    [ObservableProperty]
    public partial ConfigState State { get; private set; }

    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    /// <summary>
    /// What is wrong with the bridge the client's entry names (PLAN 7j): it points to another copy
    /// of local-mcp, or to a file that is gone. <see cref="State"/> is then <see cref="ConfigState.Different"/>
    /// and writing fixes it.
    /// </summary>
    [ObservableProperty]
    public partial BridgeProblem BridgeProblem { get; private set; }

    /// <summary>The bridge path the client's entry names when <see cref="BridgeProblem"/> is set, else null.</summary>
    [ObservableProperty]
    public partial string? ConfiguredBridgePath { get; private set; }

    /// <summary>Outcome of the last write or copy.</summary>
    [ObservableProperty]
    public partial string? ResultMessage { get; private set; }

    [ObservableProperty]
    public partial bool ResultIsError { get; private set; }

    public void RefreshStatus()
    {
        // Read-only: the client's file is changed only by Write, on the user's click.
        var inspection = McpConfigFile.Examine(ConfigPath, WellKnownNames.ServerName, _client.Entry);
        State = inspection.State;
        BridgeProblem = inspection.Problem;
        ConfiguredBridgePath = inspection.ConfiguredBridge;
        StatusText = inspection.State switch
        {
            ConfigState.NoFile => T.Get("Clients.StatusNoFile"),
            ConfigState.NotConfigured => T.Get("Clients.StatusNotConfigured"),
            ConfigState.Configured => T.Get("Clients.StatusConfigured"),
            ConfigState.Different => inspection.Problem switch
            {
                BridgeProblem.OtherCopy => T.Format("Clients.StatusOtherCopy", WellKnownNames.ServerName, inspection.ConfiguredBridge),
                BridgeProblem.Missing => T.Format("Clients.StatusBridgeGone", WellKnownNames.ServerName, inspection.ConfiguredBridge),
                _ => T.Format("Clients.StatusDifferent", WellKnownNames.ServerName),
            },
            ConfigState.Unreadable => T.Format("Clients.StatusUnreadable", inspection.Error),
            _ => string.Empty,
        };
    }

    /// <summary>Writes the entry into the client's file. Runs only when the user clicks the button.</summary>
    [RelayCommand]
    private void Write()
    {
        try
        {
            var result = McpConfigFile.Write(ConfigPath, WellKnownNames.ServerName, _client.Entry, _time.GetUtcNow());
            ResultIsError = false;
            ResultMessage = !result.Changed
                ? T.Get("Clients.AlreadyConfigured")
                : result.BackupPath is null
                    ? T.Format("Clients.CreatedFile", ConfigPath, Name)
                    : T.Format("Clients.UpdatedFile", ConfigPath, Path.GetFileName(result.BackupPath), Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ResultIsError = true;
            ResultMessage = T.Format("Clients.NothingWritten", ex.Message);
        }

        RefreshStatus();
    }

    [RelayCommand]
    private void CopySnippet() => Copy(Snippet, T.Get("Clients.ConfigurationCopied"));

    [RelayCommand]
    private void CopyAlternate()
    {
        if (Alternate is not null)
        {
            Copy(Alternate.Snippet, T.Get("Clients.ConfigurationCopied"));
        }
    }

    [RelayCommand]
    private void CopyCommand()
    {
        if (Command is not null)
        {
            Copy(Command, T.Get("Clients.CommandCopied"));
        }
    }

    private void Copy(string text, string message)
    {
        try
        {
            _clipboard.SetText(text);
            ResultIsError = false;
            ResultMessage = message;
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            ResultIsError = true;
            ResultMessage = T.Format("Clients.ClipboardBusy", ex.Message);
        }
    }
}
