using System.IO;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Features.Clients;

/// <summary>What differs between the supported clients.</summary>
/// <param name="Name">Display name.</param>
/// <param name="ClientLabel">Value of <c>--client</c>, shown in the activity log.</param>
/// <param name="ConfigPath">The client's JSON file.</param>
/// <param name="Entry">The <c>mcpServers</c> entry that launches the bridge.</param>
/// <param name="Command">A shell command that adds the same entry, or null when the client has none.</param>
/// <param name="Notes">Shown under the title.</param>
internal sealed record ClientDefinition(
    string Name,
    string ClientLabel,
    string ConfigPath,
    JsonObject Entry,
    string? Command,
    string Notes);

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

    [ObservableProperty]
    public partial ConfigState State { get; private set; }

    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    /// <summary>Outcome of the last write or copy.</summary>
    [ObservableProperty]
    public partial string? ResultMessage { get; private set; }

    [ObservableProperty]
    public partial bool ResultIsError { get; private set; }

    public void RefreshStatus()
    {
        var (state, error) = McpConfigFile.Inspect(ConfigPath, WellKnownNames.ServerName, _client.Entry);
        State = state;
        StatusText = state switch
        {
            ConfigState.NoFile => "Not configured. The file does not exist yet; writing creates it.",
            ConfigState.NotConfigured => "Not configured.",
            ConfigState.Configured => "Configured. Restart the client if it was running when the entry was added.",
            ConfigState.Different => $"An entry named '{WellKnownNames.ServerName}' exists but launches something else. Writing replaces it.",
            ConfigState.Unreadable => $"The file could not be read: {error}",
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
                ? "Already configured; the file was not changed."
                : result.BackupPath is null
                    ? $"Created {ConfigPath}. Restart {Name} to connect."
                    : $"Updated {ConfigPath}. The previous file was saved as {Path.GetFileName(result.BackupPath)}. Restart {Name} to connect.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ResultIsError = true;
            ResultMessage = $"Nothing was written: {ex.Message}";
        }

        RefreshStatus();
    }

    [RelayCommand]
    private void CopySnippet() => Copy(Snippet, "Configuration copied.");

    [RelayCommand]
    private void CopyCommand()
    {
        if (Command is not null)
        {
            Copy(Command, "Command copied.");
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
            ResultMessage = $"The clipboard is busy: {ex.Message}";
        }
    }
}
