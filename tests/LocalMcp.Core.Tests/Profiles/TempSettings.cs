using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Tests.Profiles;

/// <summary>A fresh <see cref="AppPaths.ForTemp"/> pair that is deleted afterwards.</summary>
internal sealed class TempSettings : IDisposable
{
    public AppPaths Paths { get; } = AppPaths.ForTemp();

    public string Root => Path.GetDirectoryName(Paths.SettingsDirectory)!;

    /// <summary>Every file under the settings directory, as raw bytes.</summary>
    public IEnumerable<(string Path, byte[] Bytes)> SettingsFiles() =>
        Directory.Exists(Paths.SettingsDirectory)
            ? Directory.EnumerateFiles(Paths.SettingsDirectory, "*", SearchOption.AllDirectories).Select(f => (f, File.ReadAllBytes(f)))
            : [];

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort.
        }
    }
}
