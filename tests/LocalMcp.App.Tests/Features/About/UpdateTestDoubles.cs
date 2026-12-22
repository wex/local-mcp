using LocalMcp.App.Features.About;
using LocalMcp.App.Shell;
using LocalMcp.Core.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.App.Tests.Features.About;

/// <summary>An updater without an installation or network: tests set what the feed returns.</summary>
internal sealed class FakeUpdateClient : IUpdateClient
{
    private bool _isInstalled = true;
    private string? _installedVersion = "1.0.0";
    private string? _pendingVersion;
    private int _calls;

    /// <summary>
    /// How many times anything was asked of the updater: every read of a property and every call
    /// of a method. A portable copy must leave it at zero (PLAN 7j), because the first question
    /// makes the real client create Velopack's manager.
    /// </summary>
    public int Calls => _calls;

    public bool IsInstalled
    {
        get
        {
            Interlocked.Increment(ref _calls);
            return _isInstalled;
        }
        set => _isInstalled = value;
    }

    public string? InstalledVersion
    {
        get
        {
            Interlocked.Increment(ref _calls);
            return _installedVersion;
        }
        set => _installedVersion = value;
    }

    public string? PendingVersion
    {
        get
        {
            Interlocked.Increment(ref _calls);
            return _pendingVersion;
        }
        set => _pendingVersion = value;
    }

    /// <summary>The version the feed offers; null means up to date.</summary>
    public string? FeedVersion { get; set; }

    /// <summary>When set, <see cref="CheckAsync"/> throws it.</summary>
    public Exception? CheckFailure { get; set; }

    /// <summary>When set, <see cref="DownloadAsync"/> throws it.</summary>
    public Exception? DownloadFailure { get; set; }

    /// <summary>When set, <see cref="ApplyAfterExit"/> throws it.</summary>
    public Exception? ApplyFailure { get; set; }

    /// <summary>When set, <see cref="CheckAsync"/> waits for it, so a test can observe the Checking state.</summary>
    public TaskCompletionSource? CheckGate { get; set; }

    public int Checks { get; private set; }

    public List<string> Downloads { get; } = [];

    public int Applies { get; private set; }

    public async Task<AvailableUpdate?> CheckAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        Checks++;
        if (CheckGate is not null)
        {
            await CheckGate.Task.WaitAsync(cancellationToken);
        }

        if (CheckFailure is not null)
        {
            throw CheckFailure;
        }

        return FeedVersion is null ? null : new AvailableUpdate(FeedVersion);
    }

    public Task DownloadAsync(AvailableUpdate update, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        if (DownloadFailure is not null)
        {
            throw DownloadFailure;
        }

        Downloads.Add(update.Version);
        _pendingVersion = update.Version;
        return Task.CompletedTask;
    }

    public void ApplyAfterExit()
    {
        Interlocked.Increment(ref _calls);
        if (ApplyFailure is not null)
        {
            throw ApplyFailure;
        }

        Applies++;
    }
}

internal sealed class FakeShellCommands : IShellCommands
{
    public int Exits { get; private set; }

    public void ShowMainWindow()
    {
    }

    public void Exit() => Exits++;
}

internal static class UpdateTestSupport
{
    public static readonly DateTimeOffset Start = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    public static FakeTimeProvider NewTime()
    {
        var time = new FakeTimeProvider(Start);
        time.SetLocalTimeZone(TimeZoneInfo.Utc);
        return time;
    }

    public static UpdateService NewService(FakeUpdateClient client, TimeProvider time) =>
        new(client, time, NullLogger<UpdateService>.Instance);

    /// <summary>The updater of a copy whose files are in <paramref name="paths"/> (a portable copy's, for one).</summary>
    public static UpdateService NewService(FakeUpdateClient client, TimeProvider time, AppPaths paths) =>
        new(client, time, NullLogger<UpdateService>.Instance, paths);

    /// <summary>Waits (in real time) until <paramref name="condition"/> holds; the service runs on the thread pool.</summary>
    public static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting until {what}.");
            }

            await Task.Delay(10);
        }
    }
}
