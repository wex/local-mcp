using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Versioning;
using LocalMcp.Core.Runtime;
using LocalMcp.Scripting.Python;

namespace LocalMcp.Scripting.Tests.Python;

/// <summary>
/// The job launch of Python runs, with <c>cmd.exe</c> (and PowerShell for memory) standing in
/// for uv: environment, console, exit code, child processes, and the time, memory and
/// cancellation kills.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class JobProcessRunnerTests : IDisposable
{
    private static readonly string Cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
    private static readonly string PowerShell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");

    private readonly ConcurrentQueue<int> _started = new();
    private readonly PythonFolders _folders = PythonFolders.For(AppPaths.ForTemp());

    // A copy of ping.exe under a name no other test or program uses, in the runs' working
    // folder (cmd finds it there by name, so no quoting is needed), so the check that the
    // job's children are gone cannot be fooled by another ping on the machine.
    private string? _ping;

    private string Ping
    {
        get
        {
            if (_ping is null)
            {
                _ping = $"lmcp-ping-{Guid.NewGuid():N}.exe";
                File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "PING.EXE"), Path.Combine(Path.GetTempPath(), _ping));
            }

            return _ping;
        }
    }

    public void Dispose()
    {
        if (_ping is not null)
        {
            try
            {
                File.Delete(Path.Combine(Path.GetTempPath(), _ping));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A ping still exiting holds its file; the temp folder is cleaned up later.
            }
        }
    }

    public JobProcessRunnerTests()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Python runs on Windows only.");
    }

    private JobProcessRunner Runner => new(TimeProvider.System) { OnStarted = _started.Enqueue };

    private JobProcessSpec Spec(string command, TimeSpan? timeout = null, uint processes = 32, IReadOnlyDictionary<string, string>? environment = null, string? executable = null, IReadOnlyList<string>? arguments = null, RunTimeCap? timeCap = null) =>
        new(
            executable ?? Cmd,
            arguments ?? ["/d", "/s", "/c", command],
            Path.GetTempPath(),
            environment ?? PythonEnvironment.Build(_folders, Path.GetTempPath(), null, allowPythonDownloads: false),
            512UL * 1024 * 1024,
            processes,
            timeCap ?? RunTimeCap.Fixed(timeout ?? TimeSpan.FromSeconds(30)),
            16 * 1024);

    [Fact]
    public async Task Stdout_and_stderr_share_the_console_and_the_exit_code_comes_back()
    {
        var outcome = await Runner.RunAsync(Spec("echo out& echo err 1>&2& exit 3"), TestContext.Current.CancellationToken);

        Assert.Equal(3, outcome.ExitCode);
        Assert.Contains("out", outcome.Console, StringComparison.Ordinal);
        Assert.Contains("err", outcome.Console, StringComparison.Ordinal);
        Assert.False(outcome.TimedOut);
        Assert.False(outcome.MemoryLimitHit);
        Assert.False(outcome.ConsoleTruncated);
    }

    [Fact]
    public async Task The_child_sees_exactly_the_environment_given()
    {
        Environment.SetEnvironmentVariable("LOCALMCP_TEST_SECRET", "do-not-leak");
        try
        {
            var environment = PythonEnvironment.Build(_folders, Path.GetTempPath(), new Uri("http://proxy.example:8080/"), allowPythonDownloads: false);

            var outcome = await Runner.RunAsync(Spec("set", environment: environment), TestContext.Current.CancellationToken);

            var seen = outcome.Console.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split('=', 2))
                .ToDictionary(p => p[0], p => p[1], StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("LOCALMCP_TEST_SECRET", seen.Keys);

            // cmd.exe adds only these of its own.
            Assert.Empty(seen.Keys.Except(environment.Keys, StringComparer.OrdinalIgnoreCase).Except(["PROMPT", "PATHEXT", "COMSPEC"], StringComparer.OrdinalIgnoreCase));
            foreach (var (name, value) in environment)
            {
                Assert.Equal(value, seen[name]);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("LOCALMCP_TEST_SECRET", null);
        }
    }

    [Fact]
    public async Task Standard_input_is_at_end_of_file()
    {
        var watch = Stopwatch.StartNew();

        var outcome = await Runner.RunAsync(Spec("set /p X=& echo after"), TestContext.Current.CancellationToken);

        Assert.Contains("after", outcome.Console, StringComparison.Ordinal);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Child_processes_are_allowed_up_to_the_limit()
    {
        var allowed = await Runner.RunAsync(Spec("ping -n 1 127.0.0.1 | findstr /c:127.0.0.1"), TestContext.Current.CancellationToken);
        var limited = await Runner.RunAsync(Spec("ping -n 1 127.0.0.1 | findstr /c:127.0.0.1", processes: 1), TestContext.Current.CancellationToken);

        Assert.Equal(0, allowed.ExitCode);
        Assert.Contains("127.0.0.1", allowed.Console, StringComparison.Ordinal);
        Assert.NotEqual(0, limited.ExitCode); // the JS worker's limit of one would stop uv starting Python
    }

    [Fact]
    public async Task The_time_cap_kills_the_process_and_its_children()
    {
        var since = DateTime.Now;
        var watch = Stopwatch.StartNew();

        var outcome = await Runner.RunAsync(Spec($"echo started& {Ping} -n 60 127.0.0.1 >nul", timeout: TimeSpan.FromSeconds(1)), TestContext.Current.CancellationToken);

        Assert.True(outcome.TimedOut);
        Assert.Contains("started", outcome.Console, StringComparison.Ordinal);
        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));
        AssertNothingLeft(since);
    }

    [Fact]
    public async Task Time_that_does_not_count_lets_a_process_run_past_its_cap()
    {
        // As if the process waited for an approval the whole time: nothing counts.
        var cap = new RunTimeCap(TimeSpan.FromMilliseconds(500), () => TimeSpan.MaxValue, TimeSpan.FromSeconds(30));

        var outcome = await Runner.RunAsync(Spec("ping -n 3 127.0.0.1 >nul& echo done", timeCap: cap), TestContext.Current.CancellationToken);

        Assert.False(outcome.TimedOut);
        Assert.Equal(0, outcome.ExitCode);
        Assert.Contains("done", outcome.Console, StringComparison.Ordinal);
        Assert.True(outcome.Elapsed > TimeSpan.FromSeconds(1.5), outcome.Elapsed.ToString());
    }

    [Fact]
    public async Task The_ceiling_ends_a_process_whatever_does_not_count()
    {
        var since = DateTime.Now;
        var cap = new RunTimeCap(TimeSpan.FromMilliseconds(500), () => TimeSpan.MaxValue, TimeSpan.FromSeconds(1));

        var outcome = await Runner.RunAsync(Spec($"echo started& {Ping} -n 60 127.0.0.1 >nul", timeCap: cap), TestContext.Current.CancellationToken);

        Assert.True(outcome.TimedOut);
        Assert.True(outcome.TimeCheck!.Value.CeilingReached);
        Assert.Equal(TimeSpan.Zero, outcome.TimeCheck.Value.Counted);
        AssertNothingLeft(since);
    }

    [Fact]
    public async Task Cancelling_kills_the_process_and_its_children()
    {
        var since = DateTime.Now;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Runner.RunAsync(Spec($"{Ping} -n 60 127.0.0.1 >nul"), cts.Token));

        AssertNothingLeft(since);
    }

    [Fact]
    public async Task The_memory_cap_kills_the_job()
    {
        Assert.SkipUnless(File.Exists(PowerShell), "Windows PowerShell is not installed.");
        var spec = Spec(string.Empty, executable: PowerShell, arguments: ["-NoProfile", "-NonInteractive", "-Command", "$a = [byte[]]::new(1GB); $a[0] = 1; 'allocated'"]) with
        {
            MemoryLimitBytes = 400UL * 1024 * 1024,
        };

        var outcome = await Runner.RunAsync(spec, TestContext.Current.CancellationToken);

        Assert.True(outcome.MemoryLimitHit, outcome.Console);
        Assert.DoesNotContain("allocated", outcome.Console, StringComparison.Ordinal);
        Assert.NotEqual(0, outcome.ExitCode);
    }

    [Fact]
    public async Task A_missing_executable_fails_to_start()
    {
        await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() => Runner.RunAsync(Spec("x", executable: Path.Combine(Path.GetTempPath(), "no-such-uv.exe")), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(new[] { "run", "--script", "main.py" }, "\"C:\\uv\\uv.exe\" run --script main.py")]
    [InlineData(new[] { "a b", "" }, "\"C:\\uv\\uv.exe\" \"a b\" \"\"")]
    [InlineData(new[] { "say \"hi\"", "C:\\dir with space\\" }, "\"C:\\uv\\uv.exe\" \"say \\\"hi\\\"\" \"C:\\dir with space\\\\\"")]
    public void Arguments_are_quoted_for_the_command_line(string[] arguments, string expected)
    {
        Assert.Equal(expected, JobProcessRunner.CommandLine("C:\\uv\\uv.exe", arguments));
    }

    private void AssertNothingLeft(DateTime since)
    {
        Assert.NotEmpty(_started);
        foreach (var pid in _started)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                Assert.True(process.HasExited, $"Process {pid} is still running.");
            }
            catch (ArgumentException)
            {
                // Gone.
            }
        }

        // The ping copy was a child of cmd.exe in the job: it must be gone too. Its name is
        // unique to this test, so no other ping on the machine can match.
        _ = since;
        foreach (var ping in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Ping)))
        {
            using (ping)
            {
                Assert.True(ping.HasExited, $"ping {ping.Id} is still running.");
            }
        }
    }
}
