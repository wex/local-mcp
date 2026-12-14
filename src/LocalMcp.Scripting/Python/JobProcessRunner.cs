using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using LocalMcp.Scripting.Worker;
using Microsoft.Win32.SafeHandles;

namespace LocalMcp.Scripting.Python;

/// <summary>One process to run in a job object, with its console captured.</summary>
/// <param name="Arguments">Command-line arguments after the executable; quoted as Windows expects.</param>
/// <param name="Environment">The process's whole environment.</param>
/// <param name="MemoryLimitBytes">The job's cap on committed memory, all processes together.</param>
/// <param name="ActiveProcessLimit">How many processes may run in the job at once.</param>
/// <param name="TimeCap">When the job is killed for taking too long (<see cref="RunTimeCap"/>).</param>
/// <param name="MaxConsoleBytes">Console kept (<see cref="ConsoleCapture"/>).</param>
internal sealed record JobProcessSpec(
    string Executable,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string> Environment,
    ulong MemoryLimitBytes,
    uint ActiveProcessLimit,
    RunTimeCap TimeCap,
    int MaxConsoleBytes);

/// <summary>How a <see cref="JobProcessSpec"/> ended. <see cref="ConsoleEnd"/> is the last part of the console, for messages.</summary>
/// <param name="TimeCheck">The check that found the time cap (or its ceiling) reached, or null when the job ended in time.</param>
internal sealed record JobProcessOutcome(int ExitCode, string Console, bool ConsoleTruncated, string ConsoleEnd, RunTimeCheck? TimeCheck, bool MemoryLimitHit, TimeSpan Elapsed)
{
    /// <summary>The time cap killed the job.</summary>
    public bool TimedOut => TimeCheck is not null;
}

/// <summary>Runs a process in a job object (the seam tests replace for the runtime's own logic).</summary>
internal interface IJobProcessRunner
{
    /// <summary>
    /// Runs <paramref name="spec"/> to its end. The time cap (checked again whenever it could have
    /// been reached, see <see cref="RunTimeCap.WaitAsync"/>) and the memory cap kill every process
    /// in the job and are reported in the outcome; cancellation kills them all and throws
    /// <see cref="OperationCanceledException"/>. Failing to start throws
    /// <see cref="System.ComponentModel.Win32Exception"/> or <see cref="IOException"/>.
    /// </summary>
    Task<JobProcessOutcome> RunAsync(JobProcessSpec spec, CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IJobProcessRunner"/> on <see cref="SuspendedProcess"/> and <see cref="JobObject"/>:
/// started suspended in a fresh job (memory cap, active-process limit, kill on close, UI
/// restrictions), at Medium integrity when the app is elevated, with exactly the given
/// environment. Standard input is a pipe whose other end is already closed (reads see end of
/// file); standard output and error share one pipe, read into a <see cref="ConsoleCapture"/>.
/// When the first process ends, the rest of the job is killed, so nothing a run started outlives
/// it.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class JobProcessRunner(TimeProvider time) : IJobProcessRunner
{
    /// <summary>Called with each started process id (tests use it to check nothing is left behind).</summary>
    internal Action<int>? OnStarted { get; init; }

    private static readonly TimeSpan DrainWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MemoryVerdictWait = TimeSpan.FromMilliseconds(250);

    public async Task<JobProcessOutcome> RunAsync(JobProcessSpec spec, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);
        cancellationToken.ThrowIfCancellationRequested();

        var (output, outputClient) = await WorkerProcess.CreatePipeAsync(PipeDirection.In, cancellationToken, "local-mcp-python").ConfigureAwait(false);
        await using (output.ConfigureAwait(false))
        {
            JobObject job;
            SafeWaitHandle process;
            int processId;
            var started = time.GetTimestamp();
            using (outputClient)
            using (var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable))
            {
                job = JobObject.Create(spec.MemoryLimitBytes, spec.ActiveProcessLimit);
                try
                {
                    var stdin = input.ClientSafePipeHandle;
                    var stdout = outputClient.SafePipeHandle;
                    (process, processId) = SuspendedProcess.Start(
                        spec.Executable,
                        CommandLine(spec.Executable, spec.Arguments),
                        spec.WorkingDirectory,
                        spec.Environment,
                        stdin.DangerousGetHandle(),
                        stdout.DangerousGetHandle(),
                        stdout.DangerousGetHandle(),
                        [stdin, stdout],
                        job,
                        priorityClass: 0);
                }
                catch
                {
                    job.Dispose();
                    throw;
                }

                // The child holds its own copies; closing ours leaves its stdin at end of file and
                // lets the output pipe break once every process of the job is gone.
                input.DisposeLocalCopyOfClientHandle();
            }

            using (job)
            using (process)
            {
                OnStarted?.Invoke(processId);
                var capture = new ConsoleCapture(spec.MaxConsoleBytes);
                var reading = ReadAsync(output, capture);
                RunTimeCheck? timedOut = null;
                try
                {
                    timedOut = await WaitForExitAsync(process, spec.TimeCap, started, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    job.Terminate();
                    throw;
                }
                finally
                {
                    // Whatever the first process left running goes with it.
                    job.Terminate();
                    _ = NativeMethods.WaitForSingleObject(process, 5000);
                    try
                    {
                        await reading.WaitAsync(DrainWait, time, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        // A process outside the job held the pipe; the console is what arrived.
                    }
                }

                var exitCode = NativeMethods.GetExitCodeProcess(process, out var code) ? unchecked((int)code) : -1;
                if (exitCode != 0 && !job.MemoryLimitHit)
                {
                    // A process refused memory may fail on its own before the job's notification arrives.
                    try
                    {
                        await job.MemoryLimitReached.WaitAsync(MemoryVerdictWait, time, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                    }
                }

                var (text, truncated) = capture.Result();
                return new JobProcessOutcome(exitCode, text, truncated, capture.End(2048), timedOut, job.MemoryLimitHit, time.GetElapsedTime(started));
            }
        }
    }

    /// <summary>Waits for <paramref name="process"/>; null when it ended in time, else the check that found the cap reached.</summary>
    private async Task<RunTimeCheck?> WaitForExitAsync(SafeWaitHandle process, RunTimeCap cap, long started, CancellationToken cancellationToken)
    {
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handle = new ManualResetEvent(false) { SafeWaitHandle = new SafeWaitHandle(process.DangerousGetHandle(), ownsHandle: false) };
        var registration = ThreadPool.RegisterWaitForSingleObject(handle, (_, _) => exited.TrySetResult(), null, Timeout.Infinite, executeOnlyOnce: true);
        try
        {
            return await cap.WaitAsync(exited.Task, time, started, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            registration.Unregister(null);
        }
    }

    private static async Task ReadAsync(NamedPipeServerStream pipe, ConsoleCapture capture)
    {
        var buffer = new byte[8192];
        try
        {
            int n;
            while ((n = await pipe.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                capture.Append(buffer.AsSpan(0, n));
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Every writer is gone (a broken pipe), or the run is being cleaned up.
        }
    }

    /// <summary>A Windows command line: each argument quoted when needed, as <c>CommandLineToArgvW</c> reads it.</summary>
    internal static string CommandLine(string executable, IReadOnlyList<string> arguments)
    {
        var sb = new StringBuilder();
        sb.Append('"').Append(executable).Append('"');
        foreach (var argument in arguments)
        {
            sb.Append(' ');
            Quote(sb, argument);
        }

        return sb.ToString();
    }

    private static void Quote(StringBuilder sb, string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
        {
            sb.Append(argument);
            return;
        }

        sb.Append('"');
        var backslashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            if (c == '"')
            {
                sb.Append('\\', (backslashes * 2) + 1).Append('"');
            }
            else
            {
                sb.Append('\\', backslashes).Append(c);
            }

            backslashes = 0;
        }

        sb.Append('\\', backslashes * 2).Append('"');
    }
}
