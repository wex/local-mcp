using LocalMcp.App.Features.Clients;
using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Features.Tunnel;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Tests.Features.Tunnel;

internal sealed class FakeTunnelService : ITunnelService
{
    private TunnelStatus _status = TunnelStatus.Initial;

    public event EventHandler? StatusChanged;

    public List<string> Calls { get; } = [];

    public TunnelStatus Status => _status;

    public void Set(TunnelStatus status)
    {
        _status = status;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task StartAsync(CancellationToken cancellationToken = default) => Record("start");

    public Task StopAsync(CancellationToken cancellationToken = default) => Record("stop");

    public Task AcceptReportedUrlAsync(CancellationToken cancellationToken = default) => Record("accept");

    public Task KeepStoredUrlAsync(CancellationToken cancellationToken = default) => Record("keep");

    public Task RefreshAsync(CancellationToken cancellationToken = default) => Record("refresh");

    public Task AttachAsync(CancellationToken cancellationToken = default) => Record("attach");

    public Task DetachAsync(CancellationToken cancellationToken = default) => Record("detach");

    private Task Record(string call)
    {
        Calls.Add(call);
        return Task.CompletedTask;
    }
}

internal sealed class FakeTunnelSettings : ITunnelSettings
{
    public TunnelOptions Current { get; set; } = new();

    public string? Problem { get; set; }

    public event EventHandler? Changed;

    public int Saves { get; private set; }

    public Task SaveAsync(TunnelOptions options, CancellationToken cancellationToken = default)
    {
        if (options.Check() is { Count: > 0 } errors)
        {
            throw new LocalMcpException(ErrorCode.Usage, string.Join(" ", errors));
        }

        Saves++;
        Current = options;
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }
}

internal sealed class FakeTunnelSecrets : ITunnelSecrets
{
    public Dictionary<TunnelSecretKind, string> Values { get; } = [];

    public event EventHandler? Changed;

    public Task<bool> HasAsync(TunnelSecretKind kind, CancellationToken cancellationToken = default) => Task.FromResult(Values.ContainsKey(kind));

    public Task<string?> GetAsync(TunnelSecretKind kind, CancellationToken cancellationToken = default) =>
        Task.FromResult(Values.TryGetValue(kind, out var v) ? v : null);

    public Task SetAsync(TunnelSecretKind kind, string value, CancellationToken cancellationToken = default)
    {
        Values[kind] = value.Trim();
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task RemoveAsync(TunnelSecretKind kind, CancellationToken cancellationToken = default)
    {
        Values.Remove(kind);
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }
}

internal sealed class FakeTunnelSetup : ITunnelSetup
{
    public TunnelAgentInfo? Agent { get; set; }

    public List<(string Token, string Host)> SetUps { get; } = [];

    public int Installs { get; private set; }

    public int Downloads { get; private set; }

    public Exception? Failure { get; set; }

    public TunnelAgentInfo FindAgent(TunnelProvider provider) => Agent ?? new TunnelAgentInfo(provider, null, null, "not found");

    public Task<int> InstallNgrokAsync(CancellationToken cancellationToken = default)
    {
        Installs++;
        return Task.FromResult(0);
    }

    public Task<string> DownloadCloudflaredAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        Downloads++;
        progress?.Report(1);
        return Task.FromResult(@"C:\data\cloudflared.exe");
    }

    public Task<CloudflareTunnelConfig> SetUpCloudflareAsync(string apiToken, string hostname, CancellationToken cancellationToken = default)
    {
        SetUps.Add((apiToken, hostname));
        if (Failure is not null)
        {
            throw Failure;
        }

        return Task.FromResult(new CloudflareTunnelConfig("acc", "zone", hostname, "tid", "local-mcp-pc", 47822));
    }
}

internal sealed class RecordingBrowser : IExternalLauncher
{
    public List<Uri> Opened { get; } = [];

    public void OpenUrl(Uri url) => Opened.Add(url);
}

internal sealed class RecordingClipboard : IClipboardService
{
    public string? Text { get; private set; }

    public void SetText(string text) => Text = text;
}

internal sealed class ScriptedConfirm : IConfirmationPrompt
{
    public bool Answer { get; set; } = true;

    public List<(string Title, string Message)> Asked { get; } = [];

    public bool Confirm(string title, string message)
    {
        Asked.Add((title, message));
        return Answer;
    }
}
