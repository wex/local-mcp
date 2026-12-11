using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace LocalMcp.Scripting.Worker;

/// <summary>
/// A Windows job object holding one worker process: a hard cap on committed memory, at most one
/// process by default (the worker cannot start others; a Python run allows more, since uv starts
/// Python and packages may start helpers), no UI access (desktop, clipboard, global atoms,
/// other processes' windows), no error dialog on a crash, and every process killed when the job
/// is closed, so a worker never outlives the app. When the worker reaches the memory cap the
/// job is killed at once and <see cref="MemoryLimitHit"/> is set.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class JobObject : IDisposable
{
    /// <summary>Exit code of processes killed through the job.</summary>
    public const uint KilledExitCode = 0xC0DE0001;

    private readonly SafeFileHandle _handle;
    private readonly UIntPtr _key;
    private readonly TaskCompletionSource _memoryLimit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    private JobObject(SafeFileHandle handle, UIntPtr key)
    {
        _handle = handle;
        _key = key;
    }

    public SafeFileHandle Handle => _handle;

    public bool MemoryLimitHit => _memoryLimit.Task.IsCompleted;

    /// <summary>Completes when the job's memory cap was reached (the job is already killed then).</summary>
    public Task MemoryLimitReached => _memoryLimit.Task;

    /// <param name="memoryLimitBytes">Hard cap on the committed memory of all processes in the job.</param>
    /// <param name="activeProcessLimit">How many processes may run in the job at once.</param>
    public static JobObject Create(ulong memoryLimitBytes, uint activeProcessLimit = 1)
    {
        ArgumentOutOfRangeException.ThrowIfZero(activeProcessLimit);

        var handle = NativeMethods.CreateJobObject(IntPtr.Zero, null);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new Win32Exception(error, "CreateJobObject failed.");
        }

        JobObject? job = null;
        try
        {
            var limits = new NativeMethods.JobObjectExtendedLimitInformationData
            {
                BasicLimitInformation = new NativeMethods.JobObjectBasicLimitInformation
                {
                    LimitFlags = NativeMethods.JobObjectLimitKillOnJobClose
                        | NativeMethods.JobObjectLimitDieOnUnhandledException
                        | NativeMethods.JobObjectLimitActiveProcess
                        | NativeMethods.JobObjectLimitJobMemory,
                    ActiveProcessLimit = activeProcessLimit,
                },
                JobMemoryLimit = checked((UIntPtr)memoryLimitBytes),
            };
            Check(NativeMethods.SetInformationJobObject(handle, NativeMethods.JobObjectExtendedLimitInformation, ref limits, Marshal.SizeOf(limits)), "SetInformationJobObject(limits)");

            var ui = new NativeMethods.JobObjectBasicUiRestrictionsData { UiRestrictionsClass = NativeMethods.JobObjectUiLimitAll };
            Check(NativeMethods.SetInformationJobObject(handle, NativeMethods.JobObjectBasicUiRestrictions, ref ui, Marshal.SizeOf(ui)), "SetInformationJobObject(ui)");

            var monitor = JobMonitor.Shared;
            var key = monitor.NextKey();
            job = new JobObject(handle, key);
            monitor.Register(key, job.OnMessage);
            var port = new NativeMethods.JobObjectAssociateCompletionPort { CompletionKey = (IntPtr)(nint)(nuint)key, CompletionPort = monitor.PortHandle };
            Check(NativeMethods.SetInformationJobObject(handle, NativeMethods.JobObjectAssociateCompletionPortInformation, ref port, Marshal.SizeOf(port)), "SetInformationJobObject(port)");
            return job;
        }
        catch
        {
            if (job is not null)
            {
                job.Dispose();
            }
            else
            {
                handle.Dispose();
            }

            throw;
        }
    }

    public void Assign(SafeWaitHandle process) =>
        Check(NativeMethods.AssignProcessToJobObject(_handle, process), "AssignProcessToJobObject");

    /// <summary>Kills every process in the job. Safe to call more than once and after the processes exited.</summary>
    public void Terminate()
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            NativeMethods.TerminateJobObject(_handle, KilledExitCode);
        }
    }

    /// <summary>Peak committed memory of the job so far, in bytes.</summary>
    public ulong PeakMemoryBytes =>
        NativeMethods.QueryInformationJobObject(_handle, NativeMethods.JobObjectExtendedLimitInformation, out var info, Marshal.SizeOf<NativeMethods.JobObjectExtendedLimitInformationData>(), IntPtr.Zero)
            ? (ulong)info.PeakJobMemoryUsed
            : 0;

    /// <summary>Closes the job, which kills whatever still runs in it.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        JobMonitor.Shared.Unregister(_key);
        _handle.Dispose();
    }

    private void OnMessage(uint message)
    {
        if (message is NativeMethods.JobObjectMsgJobMemoryLimit or NativeMethods.JobObjectMsgProcessMemoryLimit)
        {
            _memoryLimit.TrySetResult();
            Terminate();
        }
    }

    private static void Check(bool ok, string what)
    {
        if (!ok)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), $"{what} failed.");
        }
    }
}

/// <summary>
/// One I/O completion port for every worker job, read by one background thread, so a job's
/// memory-limit notification is acted on without polling.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class JobMonitor
{
    private static readonly Lazy<JobMonitor> Instance = new(() => new JobMonitor(), LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly SafeFileHandle _port;
    private readonly ConcurrentDictionary<UIntPtr, Action<uint>> _listeners = new();
    private long _nextKey;

    private JobMonitor()
    {
        _port = NativeMethods.CreateIoCompletionPort(new IntPtr(-1), IntPtr.Zero, UIntPtr.Zero, 1);
        if (_port.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateIoCompletionPort failed.");
        }

        var thread = new Thread(Loop) { IsBackground = true, Name = "local-mcp job monitor" };
        thread.Start();
    }

    public static JobMonitor Shared => Instance.Value;

    public IntPtr PortHandle => _port.DangerousGetHandle();

    public UIntPtr NextKey() => checked((UIntPtr)(ulong)Interlocked.Increment(ref _nextKey));

    public void Register(UIntPtr key, Action<uint> onMessage) => _listeners[key] = onMessage;

    public void Unregister(UIntPtr key) => _listeners.TryRemove(key, out _);

    private void Loop()
    {
        while (true)
        {
            if (!NativeMethods.GetQueuedCompletionStatus(_port, out var message, out var key, out _, NativeMethods.Infinite))
            {
                continue;
            }

            if (_listeners.TryGetValue(key, out var listener))
            {
                try
                {
                    listener(message);
                }
#pragma warning disable CA1031 // The monitor thread must survive a failing listener.
                catch (Exception)
#pragma warning restore CA1031
                {
                }
            }
        }
    }
}
