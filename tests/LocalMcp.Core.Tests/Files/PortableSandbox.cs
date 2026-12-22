using LocalMcp.Core.Files;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Tests.Files;

/// <summary>
/// A portable copy in a temp folder (PLAN 7j): <c>copy-a/project/</c> with <c>settings/</c>,
/// <c>machine/</c> and <c>files/</c>, and next to the copy an <c>outside/</c> folder that
/// nothing in the project may reach. <see cref="MoveTo"/> gives the same project under
/// another root, as after the folder was moved to another place or computer.
/// </summary>
internal sealed class PortableSandbox : IDisposable
{
    public PortableSandbox()
    {
        Base = Path.Combine(Path.GetTempPath(), "local-mcp-tests", Guid.NewGuid().ToString("N"));
        Outside = Directory.CreateDirectory(Path.Combine(Base, "outside")).FullName;
        File.WriteAllText(Path.Combine(Outside, "secret.txt"), "outside secret");
        Paths = AppPaths.ForPortable(Path.Combine(Base, "copy-a"), "machine-a");
        Directory.CreateDirectory(Paths.SettingsDirectory);
        Directory.CreateDirectory(Paths.MachineDirectory);
        Directory.CreateDirectory(Paths.ProjectFilesDirectory!);
    }

    /// <summary>The folder that holds the copies and <see cref="Outside"/>.</summary>
    public string Base { get; }

    public string Outside { get; }

    /// <summary>The paths of the copy as it is now.</summary>
    public AppPaths Paths { get; private set; }

    public string Project => Paths.ProjectDirectory!;

    public string Files => Paths.ProjectFilesDirectory!;

    public JsonSharedFolders NewStore() => new(Paths);

    /// <summary>Creates <c>project/files/&lt;relative&gt;</c> and returns its full path.</summary>
    public string MakeFolder(string relative) => Directory.CreateDirectory(Path.Combine(Files, relative)).FullName;

    /// <summary>
    /// Moves the whole copy to <c>&lt;base&gt;/&lt;name&gt;</c> and opens it as another account on
    /// another computer would. Close every store of the old place first.
    /// </summary>
    public AppPaths MoveTo(string name, string machineId = "machine-b")
    {
        var target = Path.Combine(Base, name);
        Directory.Move(Paths.PortableRoot!, target);
        return Paths = AppPaths.ForPortable(target, machineId);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Base))
            {
                RemoveLinks(Base);
                Directory.Delete(Base, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort.
        }
    }

    /// <summary>Deletes links first so a recursive delete never walks into a link target.</summary>
    private static void RemoveLinks(string directory)
    {
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                entry.Delete();
            }
            else if (entry is DirectoryInfo sub)
            {
                RemoveLinks(sub.FullName);
            }
        }
    }
}
