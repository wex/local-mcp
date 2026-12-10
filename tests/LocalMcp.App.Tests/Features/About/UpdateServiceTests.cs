using System.IO;
using System.Net.Http;
using LocalMcp.App.Features.About;

namespace LocalMcp.App.Tests.Features.About;

public sealed class UpdateServiceTests
{
    [Fact]
    public async Task A_development_build_never_checks()
    {
        var client = new FakeUpdateClient { IsInstalled = false, FeedVersion = "2.0.0" };
        var time = UpdateTestSupport.NewTime();
        using var service = UpdateTestSupport.NewService(client, time);

        await service.StartAsync(TestContext.Current.CancellationToken);
        time.Advance(UpdateService.FirstCheckDelay + UpdateService.CheckInterval);
        await service.CheckNowAsync(TestContext.Current.CancellationToken);
        await service.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(UpdateStatus.NotInstalled, service.State.Status);
        Assert.Null(service.InstalledVersion);
        Assert.Equal(0, client.Checks);
    }

    [Fact]
    public async Task Checks_after_start_up_and_then_daily_and_downloads_without_installing()
    {
        var client = new FakeUpdateClient();
        var time = UpdateTestSupport.NewTime();
        using var service = UpdateTestSupport.NewService(client, time);
        await service.StartAsync(TestContext.Current.CancellationToken);

        Assert.Equal(UpdateStatus.Idle, service.State.Status);
        Assert.Equal(0, client.Checks);

        // First check shortly after start-up: up to date.
        await AdvanceUntilAsync(time, UpdateService.FirstCheckDelay, () => client.Checks == 1, "the first check");
        await UpdateTestSupport.WaitUntilAsync(() => service.State.Status == UpdateStatus.UpToDate, "up to date");
        Assert.Equal(time.GetUtcNow(), service.State.LastChecked);

        // Nothing more within the day. (Give the loop a moment to set its daily timer first.)
        await Task.Delay(200, TestContext.Current.CancellationToken);
        time.Advance(UpdateService.CheckInterval - TimeSpan.FromMinutes(1));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(1, client.Checks);

        // A day later a new version is out: it is downloaded and waits for the user.
        client.FeedVersion = "1.1.0";
        await AdvanceUntilAsync(time, TimeSpan.FromMinutes(1), () => client.Checks == 2, "the daily check");
        await UpdateTestSupport.WaitUntilAsync(() => service.State.Status == UpdateStatus.ReadyToRestart, "ready to restart");

        Assert.Equal("1.1.0", service.State.NewVersion);
        Assert.Equal(["1.1.0"], client.Downloads);
        Assert.Equal(0, client.Applies);

        await service.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task An_update_downloaded_earlier_is_ready_at_start_up()
    {
        var client = new FakeUpdateClient { PendingVersion = "1.2.0" };
        using var service = UpdateTestSupport.NewService(client, UpdateTestSupport.NewTime());

        Assert.Equal(UpdateStatus.ReadyToRestart, service.State.Status);
        Assert.Equal("1.2.0", service.State.NewVersion);

        // Checking again finds the same version and does not download it twice.
        client.FeedVersion = "1.2.0";
        await service.CheckNowAsync(TestContext.Current.CancellationToken);

        Assert.Equal(UpdateStatus.ReadyToRestart, service.State.Status);
        Assert.Empty(client.Downloads);
    }

    [Fact]
    public async Task A_failed_check_is_reported_not_thrown()
    {
        var client = new FakeUpdateClient { CheckFailure = new HttpRequestException("No such host is known. (api.github.com:443)") };
        using var service = UpdateTestSupport.NewService(client, UpdateTestSupport.NewTime());

        await service.CheckNowAsync(TestContext.Current.CancellationToken);

        Assert.Equal(UpdateStatus.Failed, service.State.Status);
        Assert.Equal("Could not check for updates: No such host is known. (api.github.com:443)", service.State.Error);

        // The next check that works clears the error.
        client.CheckFailure = null;
        await service.CheckNowAsync(TestContext.Current.CancellationToken);

        Assert.Equal(UpdateStatus.UpToDate, service.State.Status);
        Assert.Null(service.State.Error);
    }

    [Fact]
    public async Task A_failed_download_is_reported()
    {
        var client = new FakeUpdateClient { FeedVersion = "1.1.0", DownloadFailure = new IOException("There is not enough space on the disk.") };
        using var service = UpdateTestSupport.NewService(client, UpdateTestSupport.NewTime());

        await service.CheckNowAsync(TestContext.Current.CancellationToken);

        Assert.Equal(UpdateStatus.Failed, service.State.Status);
        Assert.Contains("not enough space", service.State.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_check_keeps_an_update_that_is_already_downloaded()
    {
        var client = new FakeUpdateClient { PendingVersion = "1.1.0", CheckFailure = new HttpRequestException("offline") };
        using var service = UpdateTestSupport.NewService(client, UpdateTestSupport.NewTime());

        await service.CheckNowAsync(TestContext.Current.CancellationToken);

        Assert.Equal(UpdateStatus.ReadyToRestart, service.State.Status);
        Assert.Equal("1.1.0", service.State.NewVersion);
        Assert.NotNull(service.State.Error);
    }

    [Fact]
    public async Task Only_one_check_runs_at_a_time()
    {
        var client = new FakeUpdateClient { CheckGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var service = UpdateTestSupport.NewService(client, UpdateTestSupport.NewTime());

        var first = service.CheckNowAsync(TestContext.Current.CancellationToken);
        Assert.Equal(UpdateStatus.Checking, service.State.Status);
        await service.CheckNowAsync(TestContext.Current.CancellationToken); // returns at once

        client.CheckGate.SetResult();
        await first;

        Assert.Equal(1, client.Checks);
        Assert.Equal(UpdateStatus.UpToDate, service.State.Status);
    }

    [Fact]
    public async Task Restart_starts_the_updater_only_when_an_update_is_ready()
    {
        var client = new FakeUpdateClient();
        using var service = UpdateTestSupport.NewService(client, UpdateTestSupport.NewTime());

        Assert.NotNull(service.PrepareRestart());
        Assert.Equal(0, client.Applies);

        client.FeedVersion = "1.1.0";
        await service.CheckNowAsync(TestContext.Current.CancellationToken);

        Assert.Null(service.PrepareRestart());
        Assert.Equal(1, client.Applies);
    }

    [Fact]
    public async Task A_failure_to_start_the_updater_is_reported()
    {
        var client = new FakeUpdateClient { FeedVersion = "1.1.0", ApplyFailure = new InvalidOperationException("Update.exe not found.") };
        using var service = UpdateTestSupport.NewService(client, UpdateTestSupport.NewTime());
        await service.CheckNowAsync(TestContext.Current.CancellationToken);

        var error = service.PrepareRestart();

        Assert.Equal("The update could not be started: Update.exe not found.", error);
        Assert.Equal(UpdateStatus.Failed, service.State.Status);
        Assert.Equal(error, service.State.Error);
    }

    private static async Task AdvanceUntilAsync(Microsoft.Extensions.Time.Testing.FakeTimeProvider time, TimeSpan step, Func<bool> condition, string what)
    {
        // The service registers its timer on the thread pool, so advance in steps until it fires.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        time.Advance(step);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for {what}.");
            }

            await Task.Delay(10);
            if (!condition())
            {
                time.Advance(TimeSpan.FromSeconds(1));
            }
        }
    }
}
