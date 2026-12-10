using System.Text.RegularExpressions;
using LocalMcp.Core.Contracts;
using Microsoft.Extensions.Logging;

namespace LocalMcp.Core.Tunnels;

/// <summary>
/// <see cref="ITunnelService"/>: runs the provider's agent while remote access is on and the
/// remote listener listens (remote listener first, then the agent), restarts it with a
/// back-off when it exits, stops it at once when remote access is turned off (the kill switch),
/// on the user's Stop and when the app exits. Before every start the agent's Authenticode
/// signature and signer are checked; the token is read from DPAPI just before the start and
/// given to the child only in its environment.
/// </summary>
/// <remarks>
/// With remote access off, the user's Start learns the public URL: Cloudflare's is known from
/// its settings; ngrok runs until it reports its URL and is stopped again (traffic cannot reach
/// the app then: the remote listener is off). The URL is stored as the remote access public URL
/// when none is stored; a different one is never stored without the user
/// (<see cref="TunnelState.UrlChanged"/>), and meanwhile the remote listener keeps refusing the
/// new host. Agent output is read line by line with the token removed; it is never logged
/// verbatim except error lines, redacted.
/// </remarks>
internal sealed partial class TunnelManager : ITunnelService, IAsyncDisposable
{
    /// <summary>Waits between restarts: the n-th restart waits the n-th value, then the last one.</summary>
    internal static readonly TimeSpan[] Backoff =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromMinutes(2),
    ];

    /// <summary>An agent online this long counts as healthy: its next failure restarts the back-off.</summary>
    internal static readonly TimeSpan StableAfter = TimeSpan.FromMinutes(2);

    /// <summary>Failed attempts after which learning the URL (remote access off) gives up.</summary>
    internal const int DiscoveryAttempts = 3;

    private readonly ITunnelSettings _settings;
    private readonly ITunnelSecrets _secrets;
    private readonly IRemoteAccessSettings _remote;
    private readonly IRemoteListenerState? _listener;
    private readonly Dictionary<TunnelProvider, ITunnelProvider> _providers;
    private readonly IAuthenticodeVerifier _verifier;
    private readonly IAgentLauncher _launcher;
    private readonly TimeProvider _time;
    private readonly ILogger<TunnelManager> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _lock = new();

    private TunnelStatus _status = TunnelStatus.Initial;
    private Run? _run;
    private bool _attached;
    private bool _wanted;
    private bool _discovery;
    private bool _sticky;
    private bool _lastRemoteEnabled;
    private int _disposed;

    public TunnelManager(
        ITunnelSettings settings,
        ITunnelSecrets secrets,
        IRemoteAccessSettings remote,
        IEnumerable<IRemoteListenerState> listener,
        IEnumerable<ITunnelProvider> providers,
        IAuthenticodeVerifier verifier,
        IAgentLauncher launcher,
        TimeProvider time,
        ILogger<TunnelManager> logger)
    {
        _settings = settings;
        _secrets = secrets;
        _remote = remote;
        _listener = listener.LastOrDefault();
        _providers = providers.GroupBy(p => p.Kind).ToDictionary(g => g.Key, g => g.Last());
        _verifier = verifier;
        _launcher = launcher;
        _time = time;
        _logger = logger;
    }

    public event EventHandler? StatusChanged;

    public TunnelStatus Status
    {
        get
        {
            lock (_lock)
            {
                return _status;
            }
        }
    }

    public async Task AttachAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_attached)
            {
                return;
            }

            _attached = true;
            _settings.Changed += OnSettingsChanged;
            _secrets.Changed += OnSettingsChanged;
            _remote.Changed += OnRemoteChanged;
            if (_listener is not null)
            {
                _listener.Changed += OnListenerChanged;
            }

            _lastRemoteEnabled = _remote.Current.Enabled;
            _wanted = _lastRemoteEnabled && _settings.Current.StartWithRemoteAccess;
            await ReconcileAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DetachAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_attached)
            {
                return;
            }

            _attached = false;
            _settings.Changed -= OnSettingsChanged;
            _secrets.Changed -= OnSettingsChanged;
            _remote.Changed -= OnRemoteChanged;
            if (_listener is not null)
            {
                _listener.Changed -= OnListenerChanged;
            }

            _wanted = false;
            _discovery = false;
            await StopRunAsync().ConfigureAwait(false);
            if (Status.State is not (TunnelState.Manual or TunnelState.NotInstalled or TunnelState.NotSignedIn))
            {
                Publish(Status with { State = TunnelState.Stopped, OnlineSince = null, RetryAt = null, Problem = TunnelProblem.None, Detail = null });
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task StartAsync(CancellationToken cancellationToken = default) => ExclusiveAsync(() =>
    {
        _wanted = true;
        _sticky = false;
        _discovery = !_remote.Current.Enabled;
    }, cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken = default) => ExclusiveAsync(() =>
    {
        _wanted = false;
        _discovery = false;
        _sticky = false;
    }, cancellationToken);

    public Task RefreshAsync(CancellationToken cancellationToken = default) => ExclusiveAsync(() => { }, cancellationToken);

    public async Task AcceptReportedUrlAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var status = Status;
            if (status.State != TunnelState.UrlChanged || status.PublicUrl is not { } url)
            {
                return;
            }

            await _remote.SaveAsync(_remote.Current with { PublicBaseUrl = url }, cancellationToken).ConfigureAwait(false);
            LogUrlAccepted(url);
            _sticky = false;
            var running = _run is { Loop.IsCompleted: false, Key.Discovery: false };
            Publish(status with
            {
                State = running ? TunnelState.Online : TunnelState.Stopped,
                StoredUrl = null,
                OnlineSince = running ? _time.GetUtcNow() : null,
            });
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task KeepStoredUrlAsync(CancellationToken cancellationToken = default) => ExclusiveAsync(() =>
    {
        if (Status.State == TunnelState.UrlChanged)
        {
            _wanted = false;
            _discovery = false;
            _sticky = false;
        }
    }, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await DetachAsync().ConfigureAwait(false);
        await StopRunAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    /// <summary>The token and anything that looks like one, replaced by <c>[hidden]</c>.</summary>
    internal static string Redact(string line, string? secret)
    {
        if (!string.IsNullOrEmpty(secret))
        {
            line = line.Replace(secret, "[hidden]", StringComparison.Ordinal);
        }

        return TokenLike().Replace(line, "$1$2[hidden]");
    }

    private async Task ExclusiveAsync(Action change, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            change();
            await ReconcileAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Brings the agent in line with the settings, the secrets and remote access. Called under the gate.</summary>
    private async Task ReconcileAsync()
    {
        var options = _settings.Current;
        if (_settings.Problem is { } problem || options.Provider == TunnelProvider.Manual || !_providers.TryGetValue(options.Provider, out var provider))
        {
            await StopRunAsync().ConfigureAwait(false);
            Publish(new TunnelStatus(TunnelState.Manual, options.Provider) { Detail = _settings.Problem });
            return;
        }

        var path = provider.Locate(options);
        if (path is null)
        {
            await StopRunAsync().ConfigureAwait(false);
            Publish(new TunnelStatus(TunnelState.NotInstalled, options.Provider));
            return;
        }

        if (!await IsSignedInAsync(provider, options).ConfigureAwait(false))
        {
            await StopRunAsync().ConfigureAwait(false);
            Publish(new TunnelStatus(TunnelState.NotSignedIn, options.Provider) { AgentPath = path });
            return;
        }

        var remote = _remote.Current;
        if (options.Provider == TunnelProvider.Cloudflare && options.Cloudflare is { } cf && cf.Port != remote.Port)
        {
            await StopRunAsync().ConfigureAwait(false);
            Publish(new TunnelStatus(TunnelState.Error, options.Provider)
            {
                Problem = TunnelProblem.SetupOutdated,
                Detail = $"The Cloudflare tunnel routes to port {cf.Port}, but remote access uses port {remote.Port}. Set the tunnel up again.",
                AgentPath = path,
            });
            return;
        }

        if (!_wanted || !_attached)
        {
            await StopRunAsync().ConfigureAwait(false);
            if (!(_sticky && Status.Provider == options.Provider))
            {
                Publish(new TunnelStatus(TunnelState.Stopped, options.Provider) { AgentPath = path });
            }

            return;
        }

        var key = new RunKey(options.Provider, path, remote.Port, options.NgrokDomain, options.Cloudflare?.TunnelId, Discovery: !remote.Enabled);
        if (remote.Enabled)
        {
            _discovery = false;
            if (_listener is null || !_listener.IsListening)
            {
                await StopRunAsync().ConfigureAwait(false);
                Publish(_listener?.HasFailed == true
                    ? new TunnelStatus(TunnelState.Error, options.Provider) { Problem = TunnelProblem.ListenerFailed, AgentPath = path }
                    : new TunnelStatus(TunnelState.WaitingForListener, options.Provider) { AgentPath = path });
                return;
            }
        }
        else if (!_discovery)
        {
            await StopRunAsync().ConfigureAwait(false);
            Publish(new TunnelStatus(TunnelState.Stopped, options.Provider) { AgentPath = path });
            return;
        }
        else if (provider.KnownPublicUrl(options) is { } known)
        {
            // Cloudflare: the URL is known; nothing needs to run to learn it.
            await StopRunAsync().ConfigureAwait(false);
            _wanted = false;
            _discovery = false;
            await DecideUrlAsync(known, path, options.Provider, running: false, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        if (_run is { } current && !current.Loop.IsCompleted && current.Key == key)
        {
            return;
        }

        await StopRunAsync().ConfigureAwait(false);
        StartRun(provider, options, key);
    }

    private async Task<bool> IsSignedInAsync(ITunnelProvider provider, TunnelOptions options)
    {
        if (provider.Kind == TunnelProvider.Cloudflare && options.Cloudflare is null)
        {
            return false;
        }

        try
        {
            return await _secrets.HasAsync(provider.SecretKind).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is LocalMcpException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private void StartRun(ITunnelProvider provider, TunnelOptions options, RunKey key)
    {
        var cts = new CancellationTokenSource();
        var run = new Run(key, cts);
        Publish(new TunnelStatus(TunnelState.Starting, key.Provider) { AgentPath = key.AgentPath });
        run.Loop = Task.Run(() => RunLoopAsync(run, provider, options));
        _run = run;
    }

    private async Task StopRunAsync()
    {
        var run = _run;
        _run = null;
        if (run is null)
        {
            return;
        }

        lock (_lock)
        {
            run.Cts.Cancel();
        }

        try
        {
            await run.Loop.ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The loop logs its own failures; stopping must not fail.
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        run.Cts.Dispose();
        LogStopped(run.Key.Provider);
    }

    private async Task RunLoopAsync(Run run, ITunnelProvider provider, TunnelOptions options)
    {
        var ct = run.Cts.Token;
        var attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            var check = _verifier.Verify(run.Key.AgentPath, provider.Signer);
            if (!check.IsTrusted)
            {
                LogSignatureRefused(run.Key.AgentPath, check.Problem ?? "unknown");
                EndRun(run, TunnelProblem.SignatureFailed, check.Problem);
                return;
            }

            string? secret;
            try
            {
                secret = await _secrets.GetAsync(provider.SecretKind, ct).ConfigureAwait(false);
            }
            catch (LocalMcpException ex)
            {
                EndRun(run, TunnelProblem.BadToken, ex.Message);
                return;
            }

            if (secret is null)
            {
                PublishFor(run, new TunnelStatus(TunnelState.NotSignedIn, run.Key.Provider) { AgentPath = run.Key.AgentPath });
                return;
            }

            var outcome = await RunOnceAsync(run, provider, options, secret, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || outcome.Ended)
            {
                return;
            }

            if (outcome.Error is { Fatal: true } fatal)
            {
                EndRun(run, fatal.Problem, fatal.Detail);
                return;
            }

            if (outcome.OnlineFor >= StableAfter)
            {
                attempt = 0;
            }

            attempt++;
            if (run.Key.Discovery && attempt >= DiscoveryAttempts)
            {
                EndRun(run, TunnelProblem.AgentFailed, outcome.Error?.Detail ?? outcome.Exit);
                return;
            }

            var delay = Backoff[Math.Min(attempt - 1, Backoff.Length - 1)];
            LogRestarting(run.Key.Provider, outcome.Error?.Detail ?? outcome.Exit, delay);
            PublishFor(run, new TunnelStatus(TunnelState.Starting, run.Key.Provider)
            {
                Problem = TunnelProblem.AgentFailed,
                Detail = outcome.Error?.Detail ?? outcome.Exit,
                RetryAt = _time.GetUtcNow() + delay,
                AgentPath = run.Key.AgentPath,
            });
            try
            {
                await Task.Delay(delay, _time, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Starts the agent once and reads it until it exits, the run is cancelled, or the run ends (URL learned, fatal error).</summary>
    private async Task<Outcome> RunOnceAsync(Run run, ITunnelProvider provider, TunnelOptions options, string secret, CancellationToken ct)
    {
        AgentLaunch launch;
        IAgentProcess process;
        try
        {
            launch = provider.BuildLaunch(options, run.Key.AgentPath, secret, run.Key.Port);
            LogStarting(run.Key.Provider, launch);
            process = _launcher.Start(launch);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return new Outcome(new AgentEvent.Failed(TunnelProblem.AgentFailed, Redact(ex.Message, secret), Fatal: false), TimeSpan.Zero, "The agent could not be started.", Ended: false);
        }

        PublishFor(run, new TunnelStatus(TunnelState.Starting, run.Key.Provider) { AgentPath = run.Key.AgentPath });
        DateTimeOffset? onlineAt = null;
        AgentEvent.Failed? lastError = null;
        var knownUrl = provider.KnownPublicUrl(options);
        await using (process.ConfigureAwait(false))
        {
            try
            {
                await foreach (var raw in process.Lines.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    var line = Redact(raw, secret);
                    switch (provider.Parse(line))
                    {
                        case AgentEvent.UrlReported reported when onlineAt is null:
                        {
                            var decision = await DecideUrlAsync(reported.Url, run.Key.AgentPath, run.Key.Provider, running: true, ct, run).ConfigureAwait(false);
                            if (decision == UrlDecision.EndRun)
                            {
                                return new Outcome(null, TimeSpan.Zero, string.Empty, Ended: true);
                            }

                            onlineAt = _time.GetUtcNow();
                            break;
                        }

                        case AgentEvent.Connected when onlineAt is null && knownUrl is not null:
                        {
                            var decision = await DecideUrlAsync(knownUrl, run.Key.AgentPath, run.Key.Provider, running: true, ct, run).ConfigureAwait(false);
                            if (decision == UrlDecision.EndRun)
                            {
                                return new Outcome(null, TimeSpan.Zero, string.Empty, Ended: true);
                            }

                            onlineAt = _time.GetUtcNow();
                            break;
                        }

                        case AgentEvent.Failed failed:
                            // A fatal error is what the user must act on; what the agent says while dying does not replace it.
                            if (lastError is not { Fatal: true })
                            {
                                lastError = failed;
                            }

                            LogAgentError(run.Key.Provider, failed.Detail);
                            if (failed.Fatal)
                            {
                                process.Kill();
                            }

                            break;
                    }
                }

                var code = await process.Exited.WaitAsync(ct).ConfigureAwait(false);
                var onlineFor = onlineAt is { } at ? _time.GetUtcNow() - at : TimeSpan.Zero;
                return new Outcome(lastError, onlineFor, $"The agent stopped (exit code {code}).", Ended: false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                process.Kill();
                return new Outcome(null, TimeSpan.Zero, string.Empty, Ended: true);
            }
        }
    }

    /// <summary>
    /// Handles the URL the agent reports (or the known one): stores it when none is stored,
    /// goes online when it is the stored one, and otherwise asks the user. While learning the
    /// URL (remote access off) the run ends after this.
    /// </summary>
    private async Task<UrlDecision> DecideUrlAsync(string url, string agentPath, TunnelProvider provider, bool running, CancellationToken ct, Run? run = null)
    {
        var discovery = run is null || run.Key.Discovery;
        var remote = _remote.Current;
        var stored = remote.PublicBaseUrl;
        if (stored is null)
        {
            try
            {
                await _remote.SaveAsync(remote with { PublicBaseUrl = url }, ct).ConfigureAwait(false);
                LogUrlStored(url);
            }
            catch (LocalMcpException ex)
            {
                EndRunOrPublish(run, TunnelProblem.AgentFailed, ex.Message, agentPath, provider);
                return UrlDecision.EndRun;
            }

            stored = url;
        }

        if (TunnelUrls.Same(stored, url))
        {
            if (discovery)
            {
                FinishDiscovery(run, new TunnelStatus(TunnelState.Stopped, provider) { PublicUrl = url, AgentPath = agentPath });
                return UrlDecision.EndRun;
            }

            PublishFor(run, new TunnelStatus(TunnelState.Online, provider) { PublicUrl = url, OnlineSince = _time.GetUtcNow(), AgentPath = agentPath });
            return UrlDecision.Continue;
        }

        LogUrlChanged(url, stored);
        var changed = new TunnelStatus(TunnelState.UrlChanged, provider) { PublicUrl = url, StoredUrl = stored, AgentPath = agentPath };
        if (discovery || !running)
        {
            FinishDiscovery(run, changed);
            return UrlDecision.EndRun;
        }

        // Keep running: the remote listener refuses the new host until the user accepts it.
        PublishFor(run, changed);
        return UrlDecision.Continue;
    }

    /// <summary>Ends a run that learned the URL: nothing is wanted any more, and the status stays until the user acts.</summary>
    private void FinishDiscovery(Run? run, TunnelStatus status) => PublishFor(run, status, EndWanting);

    /// <summary>Ends the run for good (no restart) with an error the user must act on.</summary>
    private void EndRun(Run run, TunnelProblem problem, string? detail) =>
        PublishFor(run, new TunnelStatus(TunnelState.Error, run.Key.Provider) { Problem = problem, Detail = detail, AgentPath = run.Key.AgentPath }, EndWanting);

    private void EndWanting()
    {
        _wanted = false;
        _discovery = false;
        _sticky = true;
    }

    private void EndRunOrPublish(Run? run, TunnelProblem problem, string detail, string agentPath, TunnelProvider provider)
    {
        if (run is not null)
        {
            EndRun(run, problem, detail);
            return;
        }

        PublishFor(null, new TunnelStatus(TunnelState.Error, provider) { Problem = problem, Detail = detail, AgentPath = agentPath }, EndWanting);
    }

    /// <summary>Publishes unless <paramref name="run"/> was stopped meanwhile (a stopped run never overwrites a newer status).</summary>
    /// <remarks><paramref name="alsoUnderLock"/> changes the run flags in the same step, so a concurrent stop sees both or neither.</remarks>
    private void PublishFor(Run? run, TunnelStatus status, Action? alsoUnderLock = null)
    {
        bool changed;
        lock (_lock)
        {
            if (run is not null && run.Cts.IsCancellationRequested)
            {
                return;
            }

            alsoUnderLock?.Invoke();
            changed = status != _status;
            _status = status;
        }

        if (changed)
        {
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void Publish(TunnelStatus status) => PublishFor(null, status);

    private void OnSettingsChanged(object? sender, EventArgs e) => Background(() => ExclusiveAsync(() => _sticky = false, CancellationToken.None));

    private void OnListenerChanged(object? sender, EventArgs e) => Background(() => ExclusiveAsync(() => { }, CancellationToken.None));

    private void OnRemoteChanged(object? sender, EventArgs e)
    {
        // The kill switch acts at once: the agent is stopped before anything else runs.
        Background(() => ExclusiveAsync(
            () =>
            {
                var enabled = _remote.Current.Enabled;
                if (_lastRemoteEnabled && !enabled)
                {
                    _wanted = false;
                    _discovery = false;
                    _sticky = false;
                    LogKillSwitch();
                }
                else if (!_lastRemoteEnabled && enabled && _settings.Current.StartWithRemoteAccess)
                {
                    _wanted = true;
                    _sticky = false;
                }

                _lastRemoteEnabled = enabled;
            },
            CancellationToken.None));
    }

    private void Background(Func<Task> work) => _ = BackgroundAsync(work);

    private async Task BackgroundAsync(Func<Task> work)
    {
        try
        {
            await Task.Run(work).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }
#pragma warning disable CA1031 // An event handler must not crash the app; the failure is logged.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogBackgroundFailed(ex);
        }
    }

    [GeneratedRegex(@"(?i)\b(authtoken|token|secret)(\s*[:=]\s*""?)[^\s""]+", RegexOptions.CultureInvariant)]
    private static partial Regex TokenLike();

    /// <remarks><see cref="AgentLaunch.ToString"/> names the environment variables but never their values.</remarks>
    [LoggerMessage(Level = LogLevel.Information, Message = "Starting the {Provider} tunnel agent: {Launch}")]
    private partial void LogStarting(TunnelProvider provider, AgentLaunch launch);

    [LoggerMessage(Level = LogLevel.Information, Message = "The {Provider} tunnel agent was stopped.")]
    private partial void LogStopped(TunnelProvider provider);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The {Provider} tunnel agent reported an error: {Detail}")]
    private partial void LogAgentError(TunnelProvider provider, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The {Provider} tunnel agent will be restarted in {Delay}: {Reason}")]
    private partial void LogRestarting(TunnelProvider provider, string reason, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Error, Message = "The tunnel agent {Path} was not started: {Problem}")]
    private partial void LogSignatureRefused(string path, string problem);

    [LoggerMessage(Level = LogLevel.Information, Message = "The tunnel's public URL {Url} was stored as the remote access public URL.")]
    private partial void LogUrlStored(string url);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The tunnel reports {Url}, but the stored public URL is {Stored}. Waiting for the user.")]
    private partial void LogUrlChanged(string url, string stored);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The user accepted the tunnel's new public URL {Url}.")]
    private partial void LogUrlAccepted(string url);

    [LoggerMessage(Level = LogLevel.Information, Message = "Remote access was turned off: the tunnel agent is stopped.")]
    private partial void LogKillSwitch();

    [LoggerMessage(Level = LogLevel.Error, Message = "Updating the tunnel failed.")]
    private partial void LogBackgroundFailed(Exception exception);

    private enum UrlDecision
    {
        Continue,
        EndRun,
    }

    /// <summary>What a run is for; a run whose key no longer matches the settings is restarted.</summary>
    private sealed record RunKey(TunnelProvider Provider, string AgentPath, int Port, string? NgrokDomain, string? CloudflareTunnelId, bool Discovery);

    private sealed class Run(RunKey key, CancellationTokenSource cts)
    {
        public RunKey Key { get; } = key;

        public CancellationTokenSource Cts { get; } = cts;

        public Task Loop { get; set; } = Task.CompletedTask;
    }

    private sealed record Outcome(AgentEvent.Failed? Error, TimeSpan OnlineFor, string Exit, bool Ended);
}
