using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using LocalMcp.Scripting.Ipc;
using Microsoft.Win32.SafeHandles;

namespace LocalMcp.Scripting.Worker;

/// <summary>
/// One running worker process, started suspended, put in its own <see cref="JobObject"/> and
/// only then resumed, so no worker code runs outside the job.
/// </summary>
/// <remarks>
/// <para>IPC: a named pipe with a random 128-bit name, created as the first and only instance
/// and restricted to the current user. The app opens the client end itself before the worker
/// exists, so no other process can connect, and hands that one handle to the worker as its
/// standard input and output. A second such pipe carries the worker's standard error, which is
/// kept (up to <see cref="MaxStandardErrorBytes"/>) for the app's log.</para>
/// <para>Inheritance: the process is created with <c>PROC_THREAD_ATTRIBUTE_HANDLE_LIST</c>, so
/// it inherits exactly those two handles and nothing else the app has open.</para>
/// <para>Environment: built from scratch (<see cref="WorkerEnvironment"/>); the command line is
/// the executable path only. No secret or connection string ever reaches the worker.</para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class WorkerProcess : IAsyncDisposable
{
    public const int MaxStandardErrorBytes = 8 * 1024;

    private readonly NamedPipeServerStream _pipe;
    private readonly NamedPipeServerStream _errorPipe;
    private readonly SafeWaitHandle _process;
    private readonly JobObject _job;
    private readonly Task<string> _standardError;
    private int _disposed;

    private WorkerProcess(NamedPipeServerStream pipe, NamedPipeServerStream errorPipe, SafeWaitHandle process, int processId, JobObject job)
    {
        _pipe = pipe;
        _errorPipe = errorPipe;
        _process = process;
        _job = job;
        ProcessId = processId;
        Channel = new IpcChannel(pipe, pipe, IpcProtocol.MaxWorkerFrameBytes);
        _standardError = ReadStandardErrorAsync(errorPipe);
    }

    public IpcChannel Channel { get; }

    public int ProcessId { get; }

    public JobObject Job => _job;

    /// <summary>Starts the worker. Throws <see cref="Win32Exception"/> or <see cref="IOException"/> when it cannot.</summary>
    public static async Task<WorkerProcess> StartAsync(string executable, IReadOnlyDictionary<string, string> environment, ulong memoryLimitBytes, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(executable);
        ArgumentNullException.ThrowIfNull(environment);

        NamedPipeServerStream? pipe = null;
        NamedPipeServerStream? errorPipe = null;
        JobObject? job = null;
        SafeWaitHandle? process = null;
        var processId = 0;
        try
        {
            NamedPipeClientStream workerEnd;
            (pipe, workerEnd) = await CreatePipeAsync(PipeDirection.InOut, cancellationToken).ConfigureAwait(false);
            using (workerEnd)
            {
                NamedPipeClientStream workerErrorEnd;
                (errorPipe, workerErrorEnd) = await CreatePipeAsync(PipeDirection.In, cancellationToken).ConfigureAwait(false);
                using (workerErrorEnd)
                {
                    job = JobObject.Create(memoryLimitBytes);
                    (process, processId) = CreateSuspended(executable, environment, workerEnd.SafePipeHandle, workerErrorEnd.SafePipeHandle, job);
                }

                // The worker now holds its own copies of both client ends; the app's are closed
                // by the using blocks, so the pipes break as soon as the worker is gone.
                var worker = new WorkerProcess(pipe, errorPipe, process, processId, job);
                (pipe, errorPipe, job, process) = (null, null, null, null);
                return worker;
            }
        }
        finally
        {
            job?.Dispose(); // kills a worker that was created but not handed out
            process?.Dispose();
            if (pipe is not null)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
            }

            if (errorPipe is not null)
            {
                await errorPipe.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Kills the worker (through its job). Safe to call at any time.</summary>
    public void Kill() => _job.Terminate();

    /// <summary>The worker's exit code, or null while it runs.</summary>
    public uint? ExitCode =>
        NativeMethods.WaitForSingleObject(_process, 0) == NativeMethods.WaitObject0 && NativeMethods.GetExitCodeProcess(_process, out var code)
            ? code
            : null;

    /// <summary>Waits up to <paramref name="timeout"/> for the process to end.</summary>
    public bool WaitForExit(TimeSpan timeout) =>
        NativeMethods.WaitForSingleObject(_process, (uint)Math.Clamp(timeout.TotalMilliseconds, 0, int.MaxValue)) == NativeMethods.WaitObject0;

    /// <summary>What the worker wrote to standard error (up to <see cref="MaxStandardErrorBytes"/>), once its end of the pipe is closed or after <paramref name="timeout"/>.</summary>
    public async Task<string> GetStandardErrorAsync(TimeSpan timeout)
    {
        try
        {
            return await _standardError.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return string.Empty;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _job.Terminate();
        WaitForExit(TimeSpan.FromSeconds(10));
        _job.Dispose();
        await _pipe.DisposeAsync().ConfigureAwait(false);
        await _errorPipe.DisposeAsync().ConfigureAwait(false);
        _process.Dispose();
    }

    private static async Task<(NamedPipeServerStream Server, NamedPipeClientStream Client)> CreatePipeAsync(PipeDirection serverDirection, CancellationToken cancellationToken)
    {
        var name = $"local-mcp-worker-{RandomNumberGenerator.GetHexString(32, lowercase: true)}";
        var server = new NamedPipeServerStream(
            name,
            serverDirection,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        try
        {
            var connected = server.WaitForConnectionAsync(cancellationToken);
            var clientDirection = serverDirection == PipeDirection.In ? PipeDirection.Out : PipeDirection.InOut;

            // Synchronous handle (the worker does blocking I/O on it), inheritable so it can be
            // put in the worker's handle list, anonymous impersonation so the app's side learns
            // nothing about the caller beyond the ACL check.
            var client = new NamedPipeClientStream(".", name, clientDirection, PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Anonymous, HandleInheritability.Inheritable);
            try
            {
                await client.ConnectAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                await connected.ConfigureAwait(false);
                return (server, client);
            }
            catch
            {
                await client.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// A token derived from this (elevated) process's token at the Safer "normal user" level
    /// (Administrators and other powerful groups for deny only, privileges removed) with the
    /// Medium integrity level, as a non-elevated process of the same user would have.
    /// </summary>
    internal static SafeAccessTokenHandle NormalUserToken()
    {
        Check(NativeMethods.SaferCreateLevel(NativeMethods.SaferScopeIdUser, NativeMethods.SaferLevelIdNormalUser, NativeMethods.SaferLevelOpen, out var level, IntPtr.Zero), "SaferCreateLevel");
        try
        {
            Check(NativeMethods.SaferComputeTokenFromLevel(level, IntPtr.Zero, out var token, 0, IntPtr.Zero), "SaferComputeTokenFromLevel");
            var medium = new System.Security.Principal.SecurityIdentifier("S-1-16-8192");
            var sid = new byte[medium.BinaryLength];
            medium.GetBinaryForm(sid, 0);
            var sidMemory = Marshal.AllocHGlobal(sid.Length);
            try
            {
                Marshal.Copy(sid, 0, sidMemory, sid.Length);
                var label = new NativeMethods.TokenMandatoryLabel { Sid = sidMemory, Attributes = NativeMethods.SeGroupIntegrity };
                Check(
                    NativeMethods.SetTokenInformation(token, NativeMethods.TokenIntegrityLevel, ref label, Marshal.SizeOf<NativeMethods.TokenMandatoryLabel>() + sid.Length),
                    "SetTokenInformation");
            }
            catch
            {
                token.Dispose();
                throw;
            }
            finally
            {
                Marshal.FreeHGlobal(sidMemory);
            }

            return token;
        }
        finally
        {
            NativeMethods.SaferCloseLevel(level);
        }
    }

    private static (SafeWaitHandle Process, int ProcessId) CreateSuspended(
        string executable,
        IReadOnlyDictionary<string, string> environment,
        SafePipeHandle standardInOut,
        SafePipeHandle standardError,
        JobObject job)
    {
        var inOutAdded = false;
        var errorAdded = false;
        var attributeList = IntPtr.Zero;
        var handles = IntPtr.Zero;
        try
        {
            standardInOut.DangerousAddRef(ref inOutAdded);
            standardError.DangerousAddRef(ref errorAdded);
            var inOut = standardInOut.DangerousGetHandle();
            var error = standardError.DangerousGetHandle();

            // The only handles the worker inherits.
            handles = Marshal.AllocHGlobal(2 * IntPtr.Size);
            Marshal.WriteIntPtr(handles, 0, inOut);
            Marshal.WriteIntPtr(handles, IntPtr.Size, error);

            var size = IntPtr.Zero;
            NativeMethods.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            attributeList = Marshal.AllocHGlobal(size);
            Check(NativeMethods.InitializeProcThreadAttributeList(attributeList, 1, 0, ref size), "InitializeProcThreadAttributeList");
            try
            {
                Check(
                    NativeMethods.UpdateProcThreadAttribute(attributeList, 0, (IntPtr)NativeMethods.ProcThreadAttributeHandleList, handles, (IntPtr)(2 * IntPtr.Size), IntPtr.Zero, IntPtr.Zero),
                    "UpdateProcThreadAttribute");

                var startup = new NativeMethods.StartupInfoEx
                {
                    StartupInfo = new NativeMethods.StartupInfo
                    {
                        Cb = Marshal.SizeOf<NativeMethods.StartupInfoEx>(),
                        Flags = NativeMethods.StartfUseStdHandles,
                        StdInput = inOut,
                        StdOutput = inOut,
                        StdError = error,
                    },
                    AttributeList = attributeList,
                };

                var commandLine = $"\"{executable}\"\0".ToCharArray();
                const uint flags = NativeMethods.CreateSuspended | NativeMethods.CreateNoWindow | NativeMethods.CreateUnicodeEnvironment
                    | NativeMethods.ExtendedStartupInfoPresent | NativeMethods.BelowNormalPriorityClass;
                NativeMethods.ProcessInformation info;
                if (Core.Runtime.ProcessElevation.IsElevated)
                {
                    // An elevated app must not hand administrator rights to agent-written code.
                    using var token = NormalUserToken();
                    Check(
                        NativeMethods.CreateProcessAsUser(
                            token,
                            executable,
                            commandLine,
                            IntPtr.Zero,
                            IntPtr.Zero,
                            inheritHandles: true,
                            flags,
                            EnvironmentBlock(environment),
                            Path.GetDirectoryName(executable)!,
                            ref startup,
                            out info),
                        "CreateProcessAsUser");
                }
                else
                {
                    Check(
                        NativeMethods.CreateProcess(
                            executable,
                            commandLine,
                            IntPtr.Zero,
                            IntPtr.Zero,
                            inheritHandles: true,
                            flags,
                            EnvironmentBlock(environment),
                            Path.GetDirectoryName(executable)!,
                            ref startup,
                            out info),
                        "CreateProcess");
                }

                var process = new SafeWaitHandle(info.Process, ownsHandle: true);
                using var thread = new SafeWaitHandle(info.Thread, ownsHandle: true);
                try
                {
                    job.Assign(process);
                    if (NativeMethods.ResumeThread(thread) == uint.MaxValue)
                    {
                        throw new Win32Exception(Marshal.GetLastPInvokeError(), "ResumeThread failed.");
                    }
                }
                catch
                {
                    NativeMethods.TerminateProcess(process, JobObject.KilledExitCode);
                    process.Dispose();
                    throw;
                }

                return (process, info.ProcessId);
            }
            finally
            {
                NativeMethods.DeleteProcThreadAttributeList(attributeList);
            }
        }
        finally
        {
            if (attributeList != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(attributeList);
            }

            if (handles != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(handles);
            }

            if (inOutAdded)
            {
                standardInOut.DangerousRelease();
            }

            if (errorAdded)
            {
                standardError.DangerousRelease();
            }
        }
    }

    /// <summary>A Unicode environment block: sorted <c>NAME=value</c> strings, each ending in a NUL, then a final NUL.</summary>
    private static char[] EnvironmentBlock(IReadOnlyDictionary<string, string> environment)
    {
        var sb = new StringBuilder();
        foreach (var (name, value) in environment.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append(name).Append('=').Append(value).Append('\0');
        }

        if (sb.Length == 0)
        {
            sb.Append('\0');
        }

        sb.Append('\0');
        return sb.ToString().ToCharArray();
    }

    private static async Task<string> ReadStandardErrorAsync(NamedPipeServerStream pipe)
    {
        using var kept = new MemoryStream();
        var buffer = new byte[4096];
        try
        {
            int n;
            while ((n = await pipe.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                var room = MaxStandardErrorBytes - (int)kept.Length;
                if (room > 0)
                {
                    kept.Write(buffer, 0, Math.Min(room, n));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The worker is gone or the run is being cleaned up.
        }

        return Encoding.UTF8.GetString(kept.GetBuffer(), 0, (int)kept.Length);
    }

    private static void Check(bool ok, string what)
    {
        if (!ok)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), $"{what} failed.");
        }
    }
}
