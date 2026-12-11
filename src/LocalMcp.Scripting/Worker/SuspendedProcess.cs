using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LocalMcp.Scripting.Worker;

/// <summary>
/// Starts a process suspended, puts it in a <see cref="JobObject"/> and only then resumes it,
/// so none of its code runs outside the job. Shared by the script worker
/// (<see cref="WorkerProcess"/>) and Python runs (<c>Python/JobProcessRunner</c>).
/// </summary>
/// <remarks>
/// <para>Inheritance: the process is created with <c>PROC_THREAD_ATTRIBUTE_HANDLE_LIST</c>, so it
/// inherits exactly the handles given and nothing else the app has open.</para>
/// <para>Environment: exactly the dictionary given, nothing from the app's own.</para>
/// <para>Elevation: when the app runs elevated the process gets a Safer "normal user" token at
/// Medium integrity (<see cref="NormalUserToken"/>), so agent-written code never runs with
/// administrator rights.</para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal static class SuspendedProcess
{
    /// <summary>
    /// Starts <paramref name="executable"/> in <paramref name="job"/>. Throws
    /// <see cref="Win32Exception"/> when it cannot; a process created but not resumed is killed.
    /// </summary>
    /// <param name="commandLine">The whole command line, the quoted executable first.</param>
    /// <param name="inherit">The only handles the process inherits (inheritable, distinct); the standard handles must be among them.</param>
    public static (SafeWaitHandle Process, int ProcessId) Start(
        string executable,
        string commandLine,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        IntPtr standardInput,
        IntPtr standardOutput,
        IntPtr standardError,
        IReadOnlyList<SafeHandle> inherit,
        JobObject job,
        uint priorityClass)
    {
        ArgumentException.ThrowIfNullOrEmpty(executable);
        ArgumentException.ThrowIfNullOrEmpty(commandLine);
        ArgumentException.ThrowIfNullOrEmpty(workingDirectory);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(inherit);
        ArgumentNullException.ThrowIfNull(job);

        var added = new bool[inherit.Count];
        var attributeList = IntPtr.Zero;
        var handles = IntPtr.Zero;
        try
        {
            handles = Marshal.AllocHGlobal(Math.Max(1, inherit.Count) * IntPtr.Size);
            for (var i = 0; i < inherit.Count; i++)
            {
                inherit[i].DangerousAddRef(ref added[i]);
                Marshal.WriteIntPtr(handles, i * IntPtr.Size, inherit[i].DangerousGetHandle());
            }

            var size = IntPtr.Zero;
            NativeMethods.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            attributeList = Marshal.AllocHGlobal(size);
            Check(NativeMethods.InitializeProcThreadAttributeList(attributeList, 1, 0, ref size), "InitializeProcThreadAttributeList");
            try
            {
                Check(
                    NativeMethods.UpdateProcThreadAttribute(attributeList, 0, (IntPtr)NativeMethods.ProcThreadAttributeHandleList, handles, (IntPtr)(inherit.Count * IntPtr.Size), IntPtr.Zero, IntPtr.Zero),
                    "UpdateProcThreadAttribute");

                var startup = new NativeMethods.StartupInfoEx
                {
                    StartupInfo = new NativeMethods.StartupInfo
                    {
                        Cb = Marshal.SizeOf<NativeMethods.StartupInfoEx>(),
                        Flags = NativeMethods.StartfUseStdHandles,
                        StdInput = standardInput,
                        StdOutput = standardOutput,
                        StdError = standardError,
                    },
                    AttributeList = attributeList,
                };

                var command = (commandLine + "\0").ToCharArray();
                var flags = NativeMethods.CreateSuspended | NativeMethods.CreateNoWindow | NativeMethods.CreateUnicodeEnvironment
                    | NativeMethods.ExtendedStartupInfoPresent | priorityClass;
                NativeMethods.ProcessInformation info;
                if (Core.Runtime.ProcessElevation.IsElevated)
                {
                    // An elevated app must not hand administrator rights to agent-written code.
                    using var token = NormalUserToken();
                    Check(
                        NativeMethods.CreateProcessAsUser(token, executable, command, IntPtr.Zero, IntPtr.Zero, inheritHandles: true, flags, EnvironmentBlock(environment), workingDirectory, ref startup, out info),
                        "CreateProcessAsUser");
                }
                else
                {
                    Check(
                        NativeMethods.CreateProcess(executable, command, IntPtr.Zero, IntPtr.Zero, inheritHandles: true, flags, EnvironmentBlock(environment), workingDirectory, ref startup, out info),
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

            for (var i = 0; i < inherit.Count; i++)
            {
                if (added[i])
                {
                    inherit[i].DangerousRelease();
                }
            }
        }
    }

    /// <summary>
    /// A token derived from this (elevated) process's token at the Safer "normal user" level
    /// (Administrators and other powerful groups for deny only, privileges removed) with the
    /// Medium integrity level, as a non-elevated process of the same user would have.
    /// </summary>
    public static SafeAccessTokenHandle NormalUserToken()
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

    /// <summary>A Unicode environment block: sorted <c>NAME=value</c> strings, each ending in a NUL, then a final NUL.</summary>
    internal static char[] EnvironmentBlock(IReadOnlyDictionary<string, string> environment)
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

    private static void Check(bool ok, string what)
    {
        if (!ok)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), $"{what} failed.");
        }
    }
}
