using System.IO.Compression;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Portable.Export;

/// <summary>What goes into the zip, and writing it.</summary>
internal sealed partial class PortableCopyExporter
{
    /// <summary>Progress is reported at most once per this many bytes.</summary>
    private const long ProgressStep = 512 * 1024;

    private static readonly DateTimeOffset EarliestZipTime = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset LatestZipTime = new(2107, 12, 31, 23, 59, 58, TimeSpan.Zero);

    /// <summary>The parts of a copy, as <see cref="PortableCopyEstimate"/> counts them.</summary>
    private enum CopyPart
    {
        Program,
        Project,
        Files,
        Python,
    }

    /// <summary>
    /// Every entry of the copy, in the order it is written: the program, the staged project, the
    /// ticked shared folders, Python. This list is the whole copy: nothing else is ever read.
    /// </summary>
    /// <param name="program">Null only for an estimate in a copy that cannot be exported.</param>
    private static IEnumerable<CopyItem> Items(PortableProgram? program, CopyPlan plan, AppPaths staged, CancellationToken cancellationToken)
    {
        const string Project = PortableLayout.ProjectFolder + "/";

        if (program is not null)
        {
            // The program's files as they are: they are signed, and the stub does not start without Update.exe.
            yield return FileItem(CopyPart.Program, PortableLayout.StubExecutable, program.Stub);
            yield return FileItem(CopyPart.Program, PortableLayout.UpdaterExecutable, program.Updater);
            yield return new CopyItem(CopyPart.Program, PortableLayout.VelopackMarker, null, IsDirectory: false, 0);
            foreach (var item in Tree(CopyPart.Program, PortableLayout.ProgramFolder, program.ProgramDirectory, visibleOnly: false, null, cancellationToken))
            {
                yield return item;
            }
        }

        yield return FileItem(CopyPart.Project, Project + PortableLayout.ProjectFile, staged.ProjectFilePath!);
        foreach (var item in Tree(CopyPart.Project, Project + PortableLayout.SettingsFolder, staged.SettingsDirectory, visibleOnly: false, null, cancellationToken))
        {
            yield return item;
        }

        if (Directory.Exists(staged.SavedWorkspacesDirectory))
        {
            foreach (var item in Tree(CopyPart.Project, Project + Path.GetFileName(staged.SavedWorkspacesDirectory), staged.SavedWorkspacesDirectory, visibleOnly: false, null, cancellationToken))
            {
                yield return item;
            }
        }

        foreach (var folder in plan.Folders)
        {
            // The folder itself always exists in the copy, so its share is available even when empty.
            var prefix = Project + PortableLayout.FilesFolder + "/" + folder.Name;
            yield return new CopyItem(CopyPart.Files, prefix, null, IsDirectory: true, 0);
            foreach (var item in Tree(CopyPart.Files, prefix, folder.SourcePath, visibleOnly: true, null, cancellationToken))
            {
                yield return item;
            }
        }

        if (plan.PythonRoot is { } python)
        {
            var prefix = Project + PythonFolder + "/";
            yield return FileItem(CopyPart.Python, prefix + PythonInstallRecord, Path.Combine(python, PythonInstallRecord));
            foreach (var folder in new[] { PythonUvFolder, PythonCPythonFolder })
            {
                foreach (var item in Tree(CopyPart.Python, prefix + folder, Path.Combine(python, folder), visibleOnly: false, null, cancellationToken))
                {
                    yield return item;
                }
            }

            var cache = Path.Combine(python, PythonCacheFolder);
            if (plan.Request.IncludePythonPackages && Directory.Exists(cache))
            {
                static bool Environments(string relative) => string.Equals(relative, PythonEnvironmentsFolder, StringComparison.OrdinalIgnoreCase);
                foreach (var item in Tree(CopyPart.Python, prefix + PythonCacheFolder, cache, visibleOnly: false, Environments, cancellationToken))
                {
                    yield return item;
                }
            }
        }
    }

    private static CopyItem FileItem(CopyPart part, string entryName, string path) =>
        new(part, entryName, path, IsDirectory: false, new FileInfo(path).Length);

    private static IEnumerable<CopyItem> Tree(CopyPart part, string prefix, string root, bool visibleOnly, Func<string, bool>? skipDirectory, CancellationToken cancellationToken) =>
        PortableTree.Enumerate(root, visibleOnly, skipDirectory, cancellationToken)
            .Select(e => new CopyItem(part, prefix + "/" + e.RelativePath, e.IsDirectory ? null : e.FullPath, e.IsDirectory, e.Length));

    /// <summary>Streams the items into a new zip at <paramref name="path"/> and flushes it to disk.</summary>
    private static async Task WriteZipAsync(string path, IEnumerable<CopyItem> items, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.Asynchronous);
        await using (output.ConfigureAwait(false))
        {
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                var buffer = new byte[128 * 1024];
                long written = 0;
                long reported = 0;
                foreach (var item in items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (item.IsDirectory)
                    {
                        archive.CreateEntry(item.EntryName + "/");
                        continue;
                    }

                    var entry = archive.CreateEntry(item.EntryName, CompressionLevel.Optimal);
                    if (item.SourcePath is null)
                    {
                        // An empty file, such as Velopack's marker.
                        await entry.Open().DisposeAsync().ConfigureAwait(false);
                        continue;
                    }

                    FileStream input;
                    try
                    {
                        entry.LastWriteTime = ZipTime(File.GetLastWriteTime(item.SourcePath));
                        input = new FileStream(item.SourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        throw NotRead(item, ex);
                    }

                    await using (input.ConfigureAwait(false))
                    {
                        var entryStream = entry.Open();
                        await using (entryStream.ConfigureAwait(false))
                        {
                            while (true)
                            {
                                int read;
                                try
                                {
                                    read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                                }
                                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                                {
                                    throw NotRead(item, ex);
                                }

                                if (read == 0)
                                {
                                    break;
                                }

                                await entryStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                                written += read;
                                if (written - reported >= ProgressStep)
                                {
                                    reported = written;
                                    progress?.Report(written);
                                }
                            }
                        }
                    }
                }

                progress?.Report(written);
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            output.Flush(flushToDisk: true);
        }
    }

    private static LocalMcpException NotRead(CopyItem item, Exception inner) =>
        CoreText.Error(ErrorCode.Usage, inner, "Portable.FileNotRead", item.EntryName, inner.Message);

    /// <summary>A zip entry holds times from 1980 to 2107.</summary>
    private static DateTimeOffset ZipTime(DateTime time)
    {
        var value = new DateTimeOffset(time);
        return value < EarliestZipTime ? EarliestZipTime : value > LatestZipTime ? LatestZipTime : value;
    }

    /// <param name="EntryName">The entry's name in the zip, with forward slashes.</param>
    /// <param name="SourcePath">The file to read; null for an empty file or a folder.</param>
    private readonly record struct CopyItem(CopyPart Part, string EntryName, string? SourcePath, bool IsDirectory, long Length);
}
