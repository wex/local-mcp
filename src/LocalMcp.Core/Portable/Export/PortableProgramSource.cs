using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Portable.Export;

/// <summary>The program a portable copy is made from (PLAN 7j, "Sharing a copy").</summary>
/// <param name="Root">The folder that holds Velopack's stub and <c>Update.exe</c>.</param>
/// <param name="ProgramDirectory">The running program's own folder; it becomes <c>current\</c> in the copy.</param>
internal sealed record PortableProgram(string Root, string ProgramDirectory)
{
    public string Stub => Path.Combine(Root, PortableLayout.StubExecutable);

    public string Updater => Path.Combine(Root, PortableLayout.UpdaterExecutable);
}

/// <summary>Finds the program's files, so tests can make a copy from a fake program folder.</summary>
internal interface IPortableProgramSource
{
    /// <summary>The program, or null when this copy has no stub and no <c>Update.exe</c> (a development build).</summary>
    PortableProgram? Find();
}

/// <summary>
/// The running copy: <see cref="AppPaths.PortableRoot"/> in a portable copy, otherwise the
/// parent of the program's folder, which in an installed copy holds the stub and
/// <c>Update.exe</c> (and <c>packages\</c>, which a copy never takes).
/// </summary>
internal sealed class RunningProgramSource : IPortableProgramSource
{
    private readonly AppPaths _paths;
    private readonly string _programDirectory;

    public RunningProgramSource(AppPaths paths)
        : this(paths, AppContext.BaseDirectory)
    {
    }

    internal RunningProgramSource(AppPaths paths, string programDirectory)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentException.ThrowIfNullOrWhiteSpace(programDirectory);
        _paths = paths;
        _programDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(programDirectory));
    }

    public PortableProgram? Find()
    {
        var root = _paths.PortableRoot ?? Path.GetDirectoryName(_programDirectory);
        if (root is null || !Directory.Exists(_programDirectory))
        {
            return null;
        }

        var program = new PortableProgram(root, _programDirectory);
        return File.Exists(program.Stub) && File.Exists(program.Updater) ? program : null;
    }
}
