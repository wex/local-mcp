using LocalMcp.App.Features.About;
using LocalMcp.App.Shell;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.App.Tests.Features.About;

/// <summary>An updater without an installation or network: tests set what the feed returns.</summary>
internal sealed class FakeUpdateClient : IUpdateClient
{
    public bool IsInstalled { get; set; } = true;

    public string? InstalledVersion { get; set; } = "1.0.0";

    public string? PendingVersion { get; set; }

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
        if (DownloadFailure is not null)
        {
            throw DownloadFailure;
        }

        Downloads.Add(update.Version);
        PendingVersion = update.Version;
        return Task.CompletedTask;
    }

    public void ApplyAfterExit()
    {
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
