using LocalMcp.Core.Runtime;

namespace LocalMcp.Scripting.Python;

/// <summary>Where the app-managed uv and Python live: <c>AppPaths.DataDirectory\python\</c> (PLAN 7h).</summary>
internal sealed record PythonFolders(string Root)
{
    public static PythonFolders For(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return new PythonFolders(Path.Combine(paths.DataDirectory, "python"));
    }

    /// <summary>The downloaded uv.</summary>
    public string Uv => Path.Combine(Root, "uv");

    public string UvExe => Path.Combine(Uv, "uv.exe");

    /// <summary>A new uv during an update, moved to <see cref="UvExe"/> once it has installed the new CPython.</summary>
    public string UvStaging => Path.Combine(Root, "uv-new");

    public string StagedUvExe => Path.Combine(UvStaging, "uv.exe");

    /// <summary>The installed uv and CPython versions (<see cref="PythonInstallation"/>).</summary>
    public string InstallRecord => Path.Combine(Root, "install.json");

    /// <summary>Managed CPython installs (<c>UV_PYTHON_INSTALL_DIR</c>).</summary>
    public string CPython => Path.Combine(Root, "cpython");

    /// <summary>uv's package cache (<c>UV_CACHE_DIR</c>), which also holds the scripts' environments.</summary>
    public string Cache => Path.Combine(Root, "cache");

    /// <summary><c>UV_TOOL_DIR</c>; unused by runs, set so uv never falls back to the user's own.</summary>
    public string Tools => Path.Combine(Root, "tools");

    /// <summary>
    /// <c>UV_PYTHON_BIN_DIR</c> and <c>UV_TOOL_BIN_DIR</c>: uv would otherwise put executables in
    /// the user's <c>~\.local\bin</c>. Installs also pass <c>--no-bin</c>, so it stays empty.
    /// </summary>
    public string Bin => Path.Combine(Root, "bin");

    /// <summary>One folder per run, deleted afterwards; leftovers are removed when the runtime starts.</summary>
    public string Runs => Path.Combine(Root, "runs");

    /// <summary>TEMP for uv commands that are not runs (install, cache clean).</summary>
    public string Temp => Path.Combine(Root, "tmp");
}
