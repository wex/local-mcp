using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Python;

namespace LocalMcp.Scripting.Python;

/// <summary>
/// Where a Python install was last used (PLAN 7j): the full path of its <c>python\</c> folder and
/// the Windows account and computer (<see cref="LocalMcp.Core.Runtime.MachineIdentity"/>). A
/// portable project's folder can be moved, zipped or handed on, and uv names things by path, so
/// the runtime looks again when either differs.
/// </summary>
internal sealed record PythonPlace(string Folder, string Machine)
{
    public static PythonPlace Of(PythonFolders folders, string machineId)
    {
        ArgumentNullException.ThrowIfNull(folders);
        ArgumentException.ThrowIfNullOrEmpty(machineId);
        return new PythonPlace(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folders.Root)), machineId);
    }

    /// <summary>The same folder (Windows paths: case is ignored) for the same account on the same computer.</summary>
    public bool IsSameAs(PythonPlace other) =>
        string.Equals(Folder, other.Folder, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Machine, other.Machine, StringComparison.Ordinal);
}

/// <summary>
/// What is installed under <see cref="PythonFolders"/> (PLAN 7i): the uv version from the
/// install record (<see cref="PythonFolders.InstallRecord"/>, written after each successful
/// install), and the managed CPython versions from uv's install folders, which are the truth for
/// Python. Compared with <see cref="PythonPins"/> it tells whether an update is needed.
/// </summary>
/// <param name="HasUv">Whether <c>uv.exe</c> is there.</param>
/// <param name="UvVersion">The installed uv's version, or null when unknown (a damaged record).</param>
/// <param name="RecordedPython">The CPython version the record names, or null.</param>
/// <param name="PythonVersions">Installed CPython versions (full versions with <c>python.exe</c>), newest first.</param>
/// <param name="Place">Where the record says the install was last used, or null when it does not say (records from before Wave 12, a missing or damaged record).</param>
internal sealed record PythonInstallation(bool HasUv, string? UvVersion, string? RecordedPython, IReadOnlyList<string> PythonVersions, PythonPlace? Place = null)
{
    /// <summary>
    /// The uv of an install without a record: the app wrote none before Wave 11, and the only uv
    /// it had pinned until then was this one.
    /// </summary>
    public const string UnrecordedUvVersion = "0.13.14";

    private const int SchemaVersion = 1;

    /// <summary>A path longer than Windows allows is not a path.</summary>
    private const int MaxFolderLength = 32767;

    /// <summary>uv and at least one CPython are there.</summary>
    public bool IsInstalled => HasUv && PythonVersions.Count > 0;

    /// <summary>The pinned uv and the pinned CPython are installed.</summary>
    public bool IsCurrent =>
        HasUv
        && string.Equals(UvVersion, PythonPins.UvVersion, StringComparison.Ordinal)
        && PythonVersions.Contains(PythonPins.PythonVersion, StringComparer.Ordinal);

    /// <summary>The CPython runs would use: the pinned one when present, else the recorded one, else the newest.</summary>
    public string? CurrentPython =>
        PythonVersions.Contains(PythonPins.PythonVersion, StringComparer.Ordinal) ? PythonPins.PythonVersion
        : RecordedPython is not null && PythonVersions.Contains(RecordedPython, StringComparer.Ordinal) ? RecordedPython
        : PythonVersions.Count > 0 ? PythonVersions[0]
        : null;

    /// <summary>Reads the record and the CPython folders. Never throws for a missing or damaged record.</summary>
    public static PythonInstallation Read(PythonFolders folders)
    {
        ArgumentNullException.ThrowIfNull(folders);
        var hasUv = File.Exists(folders.UvExe);
        var (uv, python, place) = ReadRecord(folders.InstallRecord);
        return new PythonInstallation(hasUv, uv, python, InstalledPythons(folders.CPython), place);
    }

    /// <summary>
    /// Writes the record (atomically: a temporary file moved into place); <paramref name="pythonVersion"/>
    /// null while no CPython is installed yet, <paramref name="place"/> null for a record that
    /// does not say where it was used (as before Wave 12).
    /// </summary>
    public static void Write(PythonFolders folders, string uvVersion, string? pythonVersion, PythonPlace? place = null)
    {
        ArgumentNullException.ThrowIfNull(folders);
        var json = new JsonObject
        {
            ["schemaVersion"] = SchemaVersion,
            ["uv"] = uvVersion,
            ["python"] = pythonVersion,
        };
        if (place is not null)
        {
            json["folder"] = place.Folder;
            json["machine"] = place.Machine;
        }

        Directory.CreateDirectory(folders.Root);
        var temp = folders.InstallRecord + ".tmp";
        File.WriteAllText(temp, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, folders.InstallRecord, overwrite: true);
    }

    /// <summary>
    /// The folders of uv's managed install of <paramref name="version"/> (<c>cpython-3.14.10-windows-x86_64-none</c>);
    /// links (uv's minor-version link <c>cpython-3.14-...</c>) are left out.
    /// </summary>
    public static IReadOnlyList<string> FoldersOf(string cpythonRoot, string version)
    {
        if (!Directory.Exists(cpythonRoot))
        {
            return [];
        }

        var prefix = $"cpython-{version}-";
        return [.. Directory.EnumerateDirectories(cpythonRoot)
            .Where(d => Path.GetFileName(d).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !IsLinkOrUnreadable(d))];
    }

    /// <summary>
    /// Whether <paramref name="entry"/> is a junction or a symbolic link: a reparse point that
    /// names a target. Other reparse points (a sync tool's placeholder for a real folder) are not
    /// links. Throws what reading the entry throws.
    /// </summary>
    public static bool IsLink(FileSystemInfo entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Attributes.HasFlag(FileAttributes.ReparsePoint) && entry.LinkTarget is not null;
    }

    private static (string? Uv, string? Python, PythonPlace? Place) ReadRecord(string path)
    {
        if (!File.Exists(path))
        {
            return (UnrecordedUvVersion, null, null);
        }

        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            var place = Text(node?["folder"], MaxFolderLength) is { } folder && Text(node?["machine"]) is { } machine
                ? new PythonPlace(folder, machine)
                : null;
            return (Text(node?["uv"]), Text(node?["python"]), place);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Unknown: the install no longer counts as current, and installing again writes a good record.
            return (null, null, null);
        }
    }

    private static string? Text(JsonNode? node, int maxLength = 64) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 && text.Length <= maxLength ? text : null;

    private static List<string> InstalledPythons(string cpythonRoot)
    {
        var found = new List<(Version Version, string Text)>();
        if (!Directory.Exists(cpythonRoot))
        {
            return [];
        }

        foreach (var directory in Directory.EnumerateDirectories(cpythonRoot, "cpython-*"))
        {
            var parts = Path.GetFileName(directory).Split('-');
            if (parts.Length < 2
                || !Version.TryParse(parts[1], out var version)
                || version.Build < 0
                || version.Revision >= 0
                || IsLinkOrUnreadable(directory)
                || !File.Exists(Path.Combine(directory, "python.exe")))
            {
                continue;
            }

            if (!found.Exists(f => string.Equals(f.Text, parts[1], StringComparison.Ordinal)))
            {
                found.Add((version, parts[1]));
            }
        }

        return [.. found.OrderByDescending(f => f.Version).Select(f => f.Text)];
    }

    private static bool IsLinkOrUnreadable(string directory)
    {
        try
        {
            return IsLink(new DirectoryInfo(directory));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}
