using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading.Channels;
using LocalMcp.Core.Localization;
using Microsoft.Win32.SafeHandles;

namespace LocalMcp.Core.Tunnels;

/// <summary>
/// How to start a tunnel agent. The secret travels only in <see cref="Environment"/>, never in
/// <see cref="Arguments"/>; <see cref="ToString"/> leaves environment values out.
/// </summary>
/// <param name="FileName">The agent program (full path).</param>
/// <param name="Arguments">Arguments, each passed as one argument (no shell).</param>
/// <param name="Environment">Variables set for the child only (added to the app's environment).</param>
/// <param name="RemovedPrefixes">Inherited variables with these prefixes are removed first, so the user's own agent settings cannot change the app's run.</param>
internal sealed record AgentLaunch(
    string FileName,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    IReadOnlyList<string> RemovedPrefixes)
{
    public override string ToString() =>
        $"{FileName} {string.Join(' ', Arguments)} (environment: {string.Join(", ", Environment.Keys)}; values hidden)";
}

/// <summary>A running agent.</summary>
internal interface IAgentProcess : IAsyncDisposable
{
    /// <summary>Lines of standard output and error, in arrival order; completes when both streams end.</summary>
    ChannelReader<string> Lines { get; }

    /// <summary>Completes with the exit code when the process has exited.</summary>
    Task<int> Exited { get; }

    /// <summary>Kills the agent (and anything it started). Safe to call more than once.</summary>
    void Kill();
}

/// <summary>Starts tunnel agents. Behind an interface so the tunnel's logic is tested with a fake agent.</summary>
internal interface IAgentLauncher
{
    /// <summary>Starts the agent; throws <see cref="InvalidOperationException"/> when it cannot be started.</summary>
    IAgentProcess Start(AgentLaunch launch);
}

/// <summary>
/// Starts the agent as a hidden child process in its own Windows job object with
/// kill-on-close: the agent dies with the app even when the app crashes, and
/// <see cref="IAgentProcess.Kill"/> ends it and anything it started.
/// </summary>
/// <remarks>
/// The process is assigned to the job right after it starts (Process.Start cannot create it
/// suspended). The agents do not start children at start-up, so nothing escapes the job in
/// that moment.
/// </remarks>
internal sealed class JobAgentLauncher : IAgentLauncher
{
    /// <summary>Longest line kept; longer ones are cut, so a misbehaving agent cannot grow memory.</summary>
    public const int MaxLineLength = 8 * 1024;

    public IAgentProcess Start(AgentLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        if (!OperatingSystem.IsWindows())
        {
            throw new InvalidOperationException("Tunnel agents run only on Windows.");
        }

        return WindowsAgentProcess.Start(launch);
    }

    [SupportedOSPlatform("windows")]
    private sealed class WindowsAgentProcess : IAgentProcess
    {
        private readonly Process _process;
        private readonly SafeFileHandle _job;
        private readonly Channel<string> _lines = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
        private int _openStreams = 2;
        private int _disposed;

        private WindowsAgentProcess(Process process, SafeFileHandle job)
        {
            _process = process;
            _job = job;
            Exited = WaitAsync();
        }

        public ChannelReader<string> Lines => _lines.Reader;

        public Task<int> Exited { get; }

        public static WindowsAgentProcess Start(AgentLaunch launch)
        {
            var info = new ProcessStartInfo(launch.FileName)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(launch.FileName) ?? Environment.CurrentDirectory,
            };
            foreach (var argument in launch.Arguments)
            {
                info.ArgumentList.Add(argument);
            }

            foreach (var name in info.Environment.Keys.ToList())
            {
                if (launch.RemovedPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                {
                    info.Environment.Remove(name);
                }
            }

            foreach (var (name, value) in launch.Environment)
            {
                info.Environment[name] = value;
            }

            var job = CreateJob();
            var process = new Process { StartInfo = info, EnableRaisingEvents = true };
            try
            {
                if (!process.Start())
                {
                    throw new InvalidOperationException(CoreText.Message("Tunnel.NotStarted", launch.FileName));
                }
            }
            catch (Win32Exception ex)
            {
                process.Dispose();
                job.Dispose();
                throw new InvalidOperationException(CoreText.Message("Tunnel.NotStartedBecause", launch.FileName, ex.Message), ex);
            }

            if (!NativeMethods.AssignProcessToJobObject(job, process.SafeHandle))
            {
                var error = Marshal.GetLastPInvokeError();
                TryKill(process);
                process.Dispose();
                job.Dispose();
                throw new InvalidOperationException(CoreText.Message("Tunnel.NoJobObject", launch.FileName, new Win32Exception(error).Message));
            }

            process.StandardInput.Close();
            var agent = new WindowsAgentProcess(process, job);
            process.OutputDataReceived += (_, e) => agent.OnLine(e.Data);
            process.ErrorDataReceived += (_, e) => agent.OnLine(e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return agent;
        }

        public void Kill()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            NativeMethods.TerminateJobObject(_job, 1);
            TryKill(_process);
        }

        public async ValueTask DisposeAsync()
        {
            Kill();
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                await Exited.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }

            _job.Dispose();
            _process.Dispose();
            _lines.Writer.TryComplete();
        }

        private static SafeFileHandle CreateJob()
        {
            var job = NativeMethods.CreateJobObject(IntPtr.Zero, null);
            if (job.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                job.Dispose();
                throw new InvalidOperationException(CoreText.Message("Tunnel.JobObjectNotCreated", new Win32Exception(error).Message));
            }

            var limits = new NativeMethods.JobObjectExtendedLimitInformationData
            {
                BasicLimitInformation = new NativeMethods.JobObjectBasicLimitInformation
                {
                    LimitFlags = NativeMethods.JobObjectLimitKillOnJobClose | NativeMethods.JobObjectLimitDieOnUnhandledException,
                },
            };
            if (!NativeMethods.SetInformationJobObject(job, NativeMethods.JobObjectExtendedLimitInformation, ref limits, Marshal.SizeOf(limits)))
            {
                var error = Marshal.GetLastPInvokeError();
                job.Dispose();
                throw new InvalidOperationException(CoreText.Message("Tunnel.JobObjectNotSetUp", new Win32Exception(error).Message));
            }

            return job;
        }

        private static void TryKill(Process process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
            }
        }

        private async Task<int> WaitAsync()
        {
            await _process.WaitForExitAsync().ConfigureAwait(false);
            return _process.ExitCode;
        }

        private void OnLine(string? line)
        {
            if (line is null)
            {
                if (Interlocked.Decrement(ref _openStreams) == 0)
                {
                    _lines.Writer.TryComplete();
                }

                return;
            }

            _lines.Writer.TryWrite(line.Length <= MaxLineLength ? line : line[..MaxLineLength]);
        }
    }
}
