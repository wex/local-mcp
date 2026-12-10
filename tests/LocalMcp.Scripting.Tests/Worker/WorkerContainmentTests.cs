using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Scripting.Worker;
using LocalMcp.Testing;
using static LocalMcp.Scripting.Tests.Worker.ProbeRunner;

namespace LocalMcp.Scripting.Tests.Worker;

/// <summary>
/// Runaway, hostile and broken workers: each is stopped, mapped to its code, and leaves no
/// process behind, while this (the app's) process carries on.
/// </summary>
public sealed class WorkerContainmentTests
{
    [Fact]
    public async Task A_busy_loop_past_the_timeout_is_killed_with_TIMEOUT()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();
        var limits = SmallLimits with { Timeout = TimeSpan.FromSeconds(1) };
        var watch = Stopwatch.StartNew();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => probe.RunAsync(Steps(Op("log", ("text", "before")), Op("spin")), limits: limits, cancellationToken: ct));

        Assert.Equal(ErrorCode.Timeout, ex.Code);
        Assert.Contains("timeout of 1 s", ex.Message, StringComparison.Ordinal);
        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(8));
        Assert.Null(ex.Details); // the worker was killed: its console is lost
        probe.AssertNoWorkerLeft();
    }

    [Fact]
    public async Task Time_spent_serving_host_calls_does_not_count_toward_the_timeout()
    {
        // An approval prompt can take up to two minutes; the script must not time out meanwhile.
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();
        var limits = SmallLimits with { Timeout = TimeSpan.FromSeconds(1) };
        var host = new FakeScriptHost
        {
            OnExec = async (_, _, _, token) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(2), token);
                return new ExecResult(1, 2000);
            },
        };

        var result = await probe.RunAsync(Steps(Op("exec", ("profile", "p"), ("sql", "delete from t"))), host, limits, cancellationToken: ct);

        Assert.Equal(1, (long)Assert.IsType<JsonArray>(result.Output)[0]!["rows_affected"]!);
        Assert.True(result.ElapsedMs >= 2000);
    }

    [Fact]
    public async Task Worker_time_adds_up_across_host_calls()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();
        var limits = SmallLimits with { Timeout = TimeSpan.FromSeconds(1) };
        var host = new FakeScriptHost { OnTables = (_, _, _) => Task.FromResult<IReadOnlyList<TableInfo>>([]) };

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => probe.RunAsync(
            Steps(Op("sleep", ("ms", 900)), Op("tables", ("profile", "p")), Op("sleep", ("ms", 900)), Op("tables", ("profile", "p"))),
            host,
            limits,
            cancellationToken: ct));

        Assert.Equal(ErrorCode.Timeout, ex.Code);
        Assert.Single(host.Calls); // killed during the second sleep
        probe.AssertNoWorkerLeft();
    }

    [Fact]
    public async Task Managed_memory_past_the_limit_is_LIMIT_EXCEEDED()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => probe.RunAsync(Steps(Op("alloc")), cancellationToken: ct));

        Assert.Equal(ErrorCode.LimitExceeded, ex.Code);
        Assert.Contains("32 MiB", ex.Message, StringComparison.Ordinal);
        Assert.False(Assert.Single(probe.Stats).MemoryLimitHit); // the GC heap limit stopped it, below the job cap
        probe.AssertNoWorkerLeft();
    }

    [Fact]
    public async Task Native_memory_past_the_job_cap_is_killed_with_LIMIT_EXCEEDED()
    {
        // Native memory is outside the GC's heap limit; only the job object's cap stops it.
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => probe.RunAsync(Steps(Op("log", ("text", "before")), Op("alloc", ("native", true))), cancellationToken: ct));

        Assert.Equal(ErrorCode.LimitExceeded, ex.Code);
        Assert.Null(ex.Details); // the job killed the worker: its console is lost
        var stats = Assert.Single(probe.Stats);
        Assert.True(stats.MemoryLimitHit);
        Assert.Equal(probe.Options.JobMemoryLimitBytes(SmallLimits), stats.MemoryLimitBytes);
        Assert.True(stats.PeakMemoryBytes > stats.MemoryLimitBytes - (4UL * 1024 * 1024), $"peak {stats.PeakMemoryBytes}, cap {stats.MemoryLimitBytes}");
        // Windows' peak figure includes charges the limit check does not: usually a few
        // hundred KiB, on CI runners seen just over 1 MiB.
        Assert.True(stats.PeakMemoryBytes <= stats.MemoryLimitBytes + (2UL * 1024 * 1024), $"peak {stats.PeakMemoryBytes}, cap {stats.MemoryLimitBytes}");
        probe.AssertNoWorkerLeft();
    }

    [Fact]
    public async Task Allocating_within_the_limit_succeeds()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();

        var result = await probe.RunAsync(Steps(Op("alloc", ("mb", 24)), Op("alloc", ("mb", 24), ("native", true))), cancellationToken: ct);

        Assert.Equal("""["allocated 24 MiB","allocated 24 MiB"]""", result.Output!.ToJsonString());
    }

    [Fact]
    public async Task Runaway_recursion_is_LIMIT_EXCEEDED()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => probe.RunAsync(Steps(Op("stack")), cancellationToken: ct));

        Assert.Equal(ErrorCode.LimitExceeded, ex.Code);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("length")]
    [InlineData("type")]
    [InlineData("version")]
    [InlineData("extra")]
    [InlineData("call")]
    [InlineData("params")]
    [InlineData("failed_console_type")]
    [InlineData("failed_console_flag_only")]
    [InlineData("failed_console_flag_missing")]
    public async Task A_worker_writing_garbage_to_the_pipe_is_killed_with_INTERNAL(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();
        var host = new FakeScriptHost();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => probe.RunAsync(Steps(Op("garbage", ("kind", kind))), host, cancellationToken: ct));

        Assert.Equal(ErrorCode.Internal, ex.Code);
        Assert.Contains("invalid message", ex.Message, StringComparison.Ordinal);
        Assert.Empty(host.Calls);
        probe.AssertNoWorkerLeft();
    }

    [Fact]
    public async Task A_console_in_a_failed_message_is_capped_by_the_app()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => probe.RunAsync(
            Steps(Op("garbage", ("kind", "failed_console_big"))),
            limits: SmallLimits with { MaxConsoleBytes = 10 },
            cancellationToken: ct));

        Assert.Equal(ErrorCode.ScriptError, ex.Code);
        Assert.Equal("""{"console":"0123456789","console_truncated":true}""", ex.Details!.ToJsonString());
        probe.AssertNoWorkerLeft();
    }

    [Fact]
    public async Task A_worker_that_exits_mid_run_is_INTERNAL()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => probe.RunAsync(Steps(Op("log", ("text", "x")), Op("exit", ("code", 3))), cancellationToken: ct));

        Assert.Equal(ErrorCode.Internal, ex.Code);
        Assert.Contains("stopped unexpectedly", ex.Message, StringComparison.Ordinal);
        Assert.Null(ex.Details);
        probe.AssertNoWorkerLeft();
    }

    [Fact]
    public async Task Cancellation_kills_a_running_worker()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMilliseconds(500));
        var watch = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe.RunAsync(Steps(Op("spin")), cancellationToken: cts.Token));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
        probe.AssertNoWorkerLeft();
    }

    [Fact]
    public async Task Cancellation_during_a_host_call_reaches_the_host_and_kills_the_worker()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var hostCancelled = new TaskCompletionSource();
        var host = new FakeScriptHost
        {
            OnQuery = async (_, _, _, token) =>
            {
                await cts.CancelAsync();
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                catch (OperationCanceledException)
                {
                    hostCancelled.SetResult();
                    throw;
                }

                throw new InvalidOperationException("unreachable");
            },
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            probe.RunAsync(Steps(Op("query", ("profile", "p"), ("sql", "select 1"))), host, cancellationToken: cts.Token));

        Assert.True(hostCancelled.Task.IsCompleted);
        probe.AssertNoWorkerLeft();
    }

    [Fact]
    public async Task An_already_cancelled_run_starts_no_worker()
    {
        var probe = new ProbeRunner();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe.RunAsync("[]", cancellationToken: cts.Token));

        Assert.Empty(probe.Started);
    }

    [Fact]
    public async Task The_worker_gets_a_minimal_environment_without_the_apps_variables()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();
        Environment.SetEnvironmentVariable("LOCALMCP_TEST_SECRET", "Password=hunter2");
        try
        {
            var result = await probe.RunAsync(Steps(Op("env")), cancellationToken: ct);

            var names = Assert.IsType<JsonArray>(Assert.IsType<JsonArray>(result.Output)[0]).Select(n => (string)n!).ToList();
            Assert.Subset(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SystemRoot", "DOTNET_ROOT", "DOTNET_EnableDiagnostics", "DOTNET_gcServer", "DOTNET_GCHeapHardLimit" },
                names.ToHashSet(StringComparer.OrdinalIgnoreCase));
            Assert.DoesNotContain("LOCALMCP_TEST_SECRET", names);
            Assert.DoesNotContain("PATH", names, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("USERPROFILE", names, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LOCALMCP_TEST_SECRET", null);
        }
    }

    [Fact]
    public async Task The_worker_cannot_start_other_processes()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();

        var result = await probe.RunAsync(Steps(Op("spawn")), cancellationToken: ct);

        Assert.Equal("""["blocked"]""", result.Output!.ToJsonString());
    }

    [Fact]
    public async Task The_worker_does_not_inherit_the_apps_inheritable_handles()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();
        using var pipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var handle = pipe.GetClientHandleAsString();

        var result = await probe.RunAsync(Steps(Op("handle", ("value", handle))), cancellationToken: ct);

        Assert.Equal("[false]", result.Output!.ToJsonString());
        pipe.DisposeLocalCopyOfClientHandle();
        var buffer = new byte[1];
        Assert.Equal(0, await pipe.ReadAsync(buffer, ct)); // nobody else holds the write end
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task Closing_the_job_kills_the_worker()
    {
        // What happens to every worker when the app itself dies: Windows closes the job handle.
        var ct = TestContext.Current.CancellationToken;
        var options = new WorkerOptions();
        var worker = await WorkerProcess.StartAsync(options.ExecutablePath, options.Environment(SmallLimits), options.JobMemoryLimitBytes(SmallLimits), ct);
        await using (worker)
        {
            Assert.NotNull(await worker.Channel.ReadAsync(ct)); // hello: it runs
            Assert.Null(worker.ExitCode);

            worker.Job.Dispose();

            Assert.True(worker.WaitForExit(TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    public async Task Start_time_and_memory_overhead_are_measured()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();

        for (var i = 0; i < 5; i++)
        {
            await probe.RunAsync(Steps(Op("echo"), Op("tables", ("profile", "p"))), new FakeScriptHost { OnTables = (_, _, _) => Task.FromResult<IReadOnlyList<TableInfo>>([]) }, cancellationToken: ct);
        }

        var stats = probe.Stats;
        var output = TestContext.Current.TestOutputHelper;
        foreach (var s in stats)
        {
            output?.WriteLine($"worker {s.ProcessId}: start {s.StartMs} ms, peak committed {s.PeakMemoryBytes / 1024.0 / 1024:0.0} MiB, cap {s.MemoryLimitBytes / 1024 / 1024} MiB");
        }

        // The runtime overhead must fit well inside what WorkerOptions reserves for it.
        Assert.All(stats, s => Assert.True((long)s.PeakMemoryBytes < probe.Options.NativeOverheadBytes / 2, $"peak {s.PeakMemoryBytes}"));
        probe.AssertNoWorkerLeft();
    }
}
