using System.Globalization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.Core.Workspace;

/// <summary>
/// What a valid <see cref="WorkspaceOptions"/> is on this computer. The memory and thread
/// limits depend on the machine, so the rules are an instance; tests pass their own machine.
/// </summary>
public sealed class WorkspaceSettingsRules
{
    public const long MiB = 1024L * 1024;

    /// <summary>The smallest DuckDB <c>memory_limit</c> accepted.</summary>
    public const long MinMemoryLimitBytes = 64 * MiB;

    /// <summary>The smallest workspace size cap accepted.</summary>
    public const long MinMaxBytesPerWorkspace = 100 * MiB;

    /// <summary>The smallest total cap on saved workspaces accepted.</summary>
    public const long MinMaxBytesSavedWorkspaces = 100 * MiB;

    /// <summary>The longest timeout a cancellation timer accepts (about 24.8 days), as for profile limits.</summary>
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromMilliseconds(int.MaxValue);

    public WorkspaceSettingsRules(long physicalMemoryBytes, int processorCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(physicalMemoryBytes, MinMemoryLimitBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(processorCount, 1);
        PhysicalMemoryBytes = physicalMemoryBytes;
        ProcessorCount = processorCount;
    }

    /// <summary>The largest memory limit accepted: the computer's physical memory.</summary>
    public long PhysicalMemoryBytes { get; }

    /// <summary>The largest thread count accepted: the number of logical processors.</summary>
    public int ProcessorCount { get; }

    /// <summary>
    /// This computer. The memory is what the runtime sees as available to the process, which is
    /// the physical memory unless a job object or container limits it.
    /// </summary>
    public static WorkspaceSettingsRules ForThisMachine()
    {
        var memory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return new WorkspaceSettingsRules(Math.Max(memory, MinMemoryLimitBytes), Math.Max(1, Environment.ProcessorCount));
    }

    /// <summary>Throws <see cref="LocalMcpException"/> with <see cref="ErrorCode.Usage"/> naming every invalid value.</summary>
    public void Validate(WorkspaceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = Check(options);
        if (errors.Count > 0)
        {
            throw new LocalMcpException(ErrorCode.Usage, CoreText.Join(" ", errors));
        }
    }

    /// <summary>One sentence per invalid value; empty when the options are valid.</summary>
    public IReadOnlyList<string> Check(WorkspaceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();

        if (options.MemoryLimitBytes < MinMemoryLimitBytes || options.MemoryLimitBytes > PhysicalMemoryBytes)
        {
            errors.Add(CoreText.Message("WorkspaceSettings.MemoryRange", FormatBytes(MinMemoryLimitBytes), FormatBytes(PhysicalMemoryBytes)));
        }

        if (options.Threads < 1 || options.Threads > ProcessorCount)
        {
            errors.Add(CoreText.Message("WorkspaceSettings.ThreadsRange", ProcessorCount));
        }

        if (options.MaxBytesPerWorkspace < MinMaxBytesPerWorkspace)
        {
            errors.Add(CoreText.Message("WorkspaceSettings.SizeCapMin", FormatBytes(MinMaxBytesPerWorkspace)));
        }

        if (options.MaxBytesSavedWorkspaces < MinMaxBytesSavedWorkspaces)
        {
            errors.Add(CoreText.Message("WorkspaceSettings.SavedSizeCapMin", FormatBytes(MinMaxBytesSavedWorkspaces)));
        }

        if (options.QueryLimits is not { } limits)
        {
            errors.Add(CoreText.Message("WorkspaceSettings.QueryLimitsMissing"));
        }
        else
        {
            if (limits.MaxRows <= 0)
            {
                errors.Add(CoreText.Message("WorkspaceSettings.QueryRows"));
            }

            if (limits.MaxBytes <= 0)
            {
                errors.Add(CoreText.Message("WorkspaceSettings.QuerySize"));
            }

            if (limits.Timeout <= TimeSpan.Zero || limits.Timeout > MaxTimeout)
            {
                errors.Add(CoreText.Message("WorkspaceSettings.QueryTimeout"));
            }
        }

        if (options.FileTimeout <= TimeSpan.Zero || options.FileTimeout > MaxTimeout)
        {
            errors.Add(CoreText.Message("WorkspaceSettings.FileTimeout"));
        }

        return errors;
    }

    /// <summary>
    /// The options with the machine-dependent values (memory, threads) lowered to what this
    /// computer has. Settings roam with the user profile, so a file written on a bigger computer
    /// stays usable here.
    /// </summary>
    public WorkspaceOptions FitToMachine(WorkspaceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options with
        {
            MemoryLimitBytes = Math.Min(options.MemoryLimitBytes, PhysicalMemoryBytes),
            Threads = Math.Min(options.Threads, ProcessorCount),
        };
    }

    /// <summary>The app's defaults, fitted to this computer.</summary>
    public WorkspaceOptions Defaults() => FitToMachine(new WorkspaceOptions());

    /// <summary>Bytes as MiB or GiB, e.g. <c>64 MiB</c>, <c>15.9 GiB</c>.</summary>
    public static string FormatBytes(long bytes)
    {
        const long GiB = 1024 * MiB;
        if (bytes >= GiB)
        {
            var gib = (double)bytes / GiB;
            return string.Create(CultureInfo.InvariantCulture, $"{(gib % 1 == 0 ? gib.ToString("0", CultureInfo.InvariantCulture) : gib.ToString("0.0", CultureInfo.InvariantCulture))} GiB");
        }

        if (bytes >= MiB)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / MiB} MiB");
        }

        if (bytes >= 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024} KiB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes} bytes");
    }
}
