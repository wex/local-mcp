using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Features.Profiles;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Transport.Http;

namespace LocalMcp.App.Features.Clients;

/// <summary>One client token in the list: never the token value.</summary>
internal sealed class ClientTokenRow
{
    public ClientTokenRow(ClientToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        Id = token.Id;
        Label = token.Label;
        Created = token.CreatedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        LastUsed = token.LastUsedAt is { } used ? used.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : "Never";
    }

    public Guid Id { get; }

    public string Label { get; }

    public string Created { get; }

    public string LastUsed { get; }
}

/// <summary>
/// The "HTTP" section of the Clients page (SPEC 4.1): turn the loopback HTTP listener on or
/// off, its port, the client tokens (create, copy once, revoke, last used) and how a generic
/// HTTP client connects. Create it on the UI thread: it captures the current
/// <see cref="SynchronizationContext"/> and posts listener and token changes there.
/// </summary>
internal sealed partial class HttpClientsViewModel : ObservableObject, IDisposable
{
    private readonly IHttpTransportSettings _settings;
    private readonly IClientTokenStore _tokens;
    private readonly HttpTransportStatus _status;
    private readonly IClipboardService _clipboard;
    private readonly IConfirmationPrompt _confirm;
    private readonly SynchronizationContext? _uiContext;

    public HttpClientsViewModel(
        IHttpTransportSettings settings,
        IClientTokenStore tokens,
        HttpTransportStatus status,
        IClipboardService clipboard,
        IConfirmationPrompt confirm)
    {
        _settings = settings;
        _tokens = tokens;
        _status = status;
        _clipboard = clipboard;
        _confirm = confirm;
        _uiContext = SynchronizationContext.Current;
        Fill(settings.Current);
        ReadStatus();
        _status.Changed += OnStatusChanged;
        _tokens.Changed += OnTokensChanged;
    }

    /// <summary>The on/off switch as edited; applied by <see cref="SaveCommand"/>.</summary>
    [ObservableProperty]
    public partial bool IsEnabled { get; set; }

    [ObservableProperty]
    public partial string PortText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string IdleMinutesText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial HttpTransportState State { get; private set; }

    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    /// <summary>The endpoint of the saved settings.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GenericSnippet))]
    public partial string EndpointUrl { get; private set; } = string.Empty;

    public ObservableCollection<ClientTokenRow> Tokens { get; } = [];

    public bool HasTokens => Tokens.Count > 0;

    [ObservableProperty]
    public partial string NewTokenLabel { get; set; } = string.Empty;

    /// <summary>The token just created, shown once until <see cref="HideNewTokenCommand"/> or the next creation.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNewToken))]
    public partial string? NewTokenValue { get; private set; }

    [ObservableProperty]
    public partial string? NewTokenFor { get; private set; }

    public bool HasNewToken => NewTokenValue is not null;

    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    [ObservableProperty]
    public partial string? InfoMessage { get; private set; }

    [ObservableProperty]
    public partial string? TokenMessage { get; private set; }

    [ObservableProperty]
    public partial bool TokenMessageIsError { get; private set; }

    public const string PortHint = "1024 to 65535. The listener binds 127.0.0.1 and [::1] only: other computers cannot reach it.";

    public const string TokenHint =
        "Each HTTP client needs its own token. Its name appears in the activity log and in approval prompts. "
        + "The token is shown once; only a hash is kept. Anyone who has it can use your databases through local-mcp, so treat it like a password.";

    public const string GenericHint =
        "For clients that cannot start a program and connect over HTTP instead (Streamable HTTP). Send the token in the Authorization header with every request. "
        + "Clients that can start a program are better served by the bridge above: no token, no open port.";

    /// <summary>The header every request carries.</summary>
    public const string HeaderLine = "Authorization: Bearer <token>";

    /// <summary>An <c>mcpServers</c> entry for clients that take a URL and headers.</summary>
    public string GenericSnippet => McpConfigFile.FormatSnippet(
        WellKnownNames.ServerName,
        new JsonObject
        {
            ["type"] = "http",
            ["url"] = EndpointUrl,
            ["headers"] = new JsonObject { ["Authorization"] = "Bearer <token>" },
        });

    /// <summary>Reads the settings, status and tokens.</summary>
    public async Task LoadAsync()
    {
        Fill(_settings.Current);
        ErrorMessage = _settings.Problem;
        InfoMessage = null;
        ReadStatus();
        await ReloadTokensAsync().ConfigureAwait(true);
    }

    public void Dispose()
    {
        _status.Changed -= OnStatusChanged;
        _tokens.Changed -= OnTokensChanged;
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        ErrorMessage = null;
        InfoMessage = null;
        if (!int.TryParse(PortText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port))
        {
            ErrorMessage = $"The port must be a whole number between {HttpTransportOptions.MinPort} and {HttpTransportOptions.MaxPort}.";
            return;
        }

        if (!int.TryParse(IdleMinutesText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
        {
            ErrorMessage = "The idle timeout must be a whole number of minutes.";
            return;
        }

        var options = new HttpTransportOptions { Enabled = IsEnabled, Port = port, IdleTimeout = TimeSpan.FromMinutes(minutes) };
        try
        {
            await _settings.SaveAsync(options).ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            ErrorMessage = ex.Message;
            return;
        }

        Fill(_settings.Current);
        InfoMessage = options.Enabled
            ? "Saved. Open HTTP sessions end if the port changed."
            : "Saved. HTTP is off and its sessions have ended.";
    }

    [RelayCommand]
    private async Task CreateTokenAsync()
    {
        TokenMessage = null;
        NewTokenValue = null;
        NewTokenFor = null;
        var label = NewTokenLabel.Trim();
        try
        {
            var created = await _tokens.CreateAsync(label).ConfigureAwait(true);
            NewTokenFor = created.Token.Label;
            NewTokenValue = created.Value;
            NewTokenLabel = string.Empty;
            TokenMessageIsError = false;
            TokenMessage = $"Token for '{created.Token.Label}' created. Copy it now: it is not shown again.";
        }
        catch (LocalMcpException ex)
        {
            TokenMessageIsError = true;
            TokenMessage = ex.Message;
        }

        await ReloadTokensAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private void CopyNewToken()
    {
        if (NewTokenValue is not null)
        {
            Copy(NewTokenValue, "Token copied. Paste it into the client's settings.");
        }
    }

    [RelayCommand]
    private void HideNewToken()
    {
        NewTokenValue = null;
        NewTokenFor = null;
        TokenMessage = null;
    }

    [RelayCommand]
    private async Task RevokeAsync(ClientTokenRow? row)
    {
        if (row is null
            || !_confirm.Confirm("Revoke token", $"Revoke the token of '{row.Label}'? That client can no longer connect, and its open sessions end."))
        {
            return;
        }

        try
        {
            await _tokens.RevokeAsync(row.Id).ConfigureAwait(true);
            if (NewTokenFor == row.Label)
            {
                HideNewToken();
            }

            TokenMessageIsError = false;
            TokenMessage = $"Token of '{row.Label}' revoked.";
        }
        catch (LocalMcpException ex)
        {
            TokenMessageIsError = true;
            TokenMessage = ex.Message;
        }

        await ReloadTokensAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private void CopyUrl() => Copy(EndpointUrl, "URL copied.");

    [RelayCommand]
    private void CopyGenericSnippet() => Copy(GenericSnippet, "Configuration copied. Replace <token> with a token from the list above.");

    private async Task ReloadTokensAsync()
    {
        IReadOnlyList<ClientToken> tokens;
        try
        {
            tokens = await _tokens.ListAsync().ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            TokenMessageIsError = true;
            TokenMessage = ex.Message;
            tokens = [];
        }

        // Remote tokens are listed in the remote access section; they do not work on this port.
        Tokens.Clear();
        foreach (var token in tokens.Where(t => t.Kind == ClientTokenKind.Local))
        {
            Tokens.Add(new ClientTokenRow(token));
        }

        OnPropertyChanged(nameof(HasTokens));
    }

    private void Fill(HttpTransportOptions options)
    {
        IsEnabled = options.Enabled;
        PortText = options.Port.ToString(CultureInfo.InvariantCulture);
        IdleMinutesText = ((int)options.IdleTimeout.TotalMinutes).ToString(CultureInfo.InvariantCulture);
        EndpointUrl = options.EndpointUrl;
    }

    private void ReadStatus()
    {
        State = _status.State;
        StatusText = _status.Message;
    }

    private void Copy(string text, string message)
    {
        try
        {
            _clipboard.SetText(text);
            TokenMessageIsError = false;
            TokenMessage = message;
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            TokenMessageIsError = true;
            TokenMessage = $"The clipboard is busy: {ex.Message}";
        }
    }

    private void OnStatusChanged(object? sender, EventArgs e) => OnUiThread(ReadStatus);

    private void OnTokensChanged(object? sender, EventArgs e) => OnUiThread(() => _ = ReloadTokensAsync());

    private void OnUiThread(Action action)
    {
        if (_uiContext is null || SynchronizationContext.Current == _uiContext)
        {
            action();
        }
        else
        {
            _uiContext.Post(_ => action(), null);
        }
    }
}
