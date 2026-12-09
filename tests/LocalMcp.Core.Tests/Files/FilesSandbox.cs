using System.Diagnostics;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Files;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Tests.Files;

/// <summary>
/// A temp tree for shared folder tests: <see cref="AppPaths.ForTemp"/> settings and data
/// folders plus <c>shares/</c> (folders to share) and <c>outside/</c> (what agents must never
/// reach), all deleted afterwards.
/// </summary>
internal sealed class FilesSandbox : IDisposable
{
    public FilesSandbox()
    {
        Paths = AppPaths.ForTemp();
        Root = Path.GetDirectoryName(Paths.SettingsDirectory)!;
        Shares = Directory.CreateDirectory(Path.Combine(Root, "shares")).FullName;
        Outside = Directory.CreateDirectory(Path.Combine(Root, "outside")).FullName;
        File.WriteAllText(Path.Combine(Outside, "secret.txt"), "outside secret");
    }

    public AppPaths Paths { get; }

    public string Root { get; }

    public string Shares { get; }

    public string Outside { get; }

    public string SettingsFile => Path.Combine(Paths.SettingsDirectory, JsonSharedFolders.FileName);

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public JsonSharedFolders NewStore() => new(Paths);

    /// <summary>Creates <c>shares/&lt;name&gt;</c> and returns its full path.</summary>
    public string MakeShare(string name) => Directory.CreateDirectory(Path.Combine(Shares, name)).FullName;

    public static string WriteFile(string directory, string relative, string content = "a,b\n1,2\n")
    {
        var path = Path.Combine(directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>Saves a shared folder over the real store and returns it.</summary>
    public static async Task<SharedFolder> ShareAsync(JsonSharedFolders store, string name, string path, FolderAccess access = FolderAccess.ReadOnly)
    {
        var folder = new SharedFolder { Name = name, Path = path, Access = access };
        await store.SaveAsync(folder, Ct);
        return folder;
    }

    /// <summary>The canonical (final) form of an existing path, as the resolver returns it.</summary>
    public static string Final(string path)
    {
        Assert.True(FileSystemPaths.TryResolve(Path.GetFullPath(path), out var target), $"Could not resolve {path}");
        return target.FinalPath;
    }

    /// <summary>A directory junction (Windows; needs no privilege).</summary>
    public static void CreateJunction(string link, string target)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Junctions exist only on Windows.");
        RunCmd($"mklink /J \"{link}\" \"{target}\"");
        Assert.True(Directory.Exists(link) || new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint), "Junction was not created.");
    }

    /// <summary>A hard link (Windows; needs no privilege).</summary>
    public static void CreateHardLink(string link, string target)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "These hard link tests use mklink.");
        RunCmd($"mklink /H \"{link}\" \"{target}\"");
        Assert.True(File.Exists(link), "Hard link was not created.");
    }

    /// <summary>
    /// A symbolic link to a file or directory. Creating one needs a privilege (or developer
    /// mode) on Windows; the test is skipped when that fails. Link tests run on Windows only:
    /// that is the platform the resolver protects, and the Unix code path is a fallback.
    /// </summary>
    public static void CreateSymlink(string link, string target, bool directory)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Link resolution is tested on Windows, the platform local-mcp runs on.");
        try
        {
            if (directory)
            {
                Directory.CreateSymbolicLink(link, target);
            }
            else
            {
                File.CreateSymbolicLink(link, target);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip($"Cannot create symbolic links here (needs the privilege or developer mode): {ex.Message}");
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
            {
                RemoveLinks(Root);
                Directory.Delete(Root, recursive: true);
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

    private static void RunCmd(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", "/c " + arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var error = process.StandardError.ReadToEnd();
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"cmd /c {arguments} failed: {error}");
    }
}
