using System.IO;
using LocalMcp.App.Shell;

namespace LocalMcp.App.Features.About;

/// <summary>
/// Work done when Velopack's installer or uninstaller runs the app with a hook argument
/// (<see cref="Program"/>). Hooks have a few seconds and no UI, so they never throw.
/// </summary>
internal static class InstallHooks
{
    /// <summary>
    /// Before uninstall: remove "Start with Windows" if it points into this installation, so
    /// Windows does not try to start a deleted program at every sign-in. Settings, profiles and
    /// secrets under %AppData% are left alone.
    /// </summary>
    public static void BeforeUninstall()
    {
        try
        {
            var installRoot = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))?.FullName;
            if (installRoot is not null)
            {
                RemoveStartupRegistration(new CurrentUserRunKey(), installRoot);
            }
        }
#pragma warning disable CA1031 // A failed clean-up must not stop the uninstall.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    /// <summary>Deletes the Run value when its executable lies under <paramref name="installRoot"/>.</summary>
    /// <returns>True if the value was removed.</returns>
    public static bool RemoveStartupRegistration(IRunKey runKey, string installRoot)
    {
        ArgumentNullException.ThrowIfNull(runKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(installRoot);

        var command = runKey.GetValue(StartupRegistration.ValueName);
        var path = command is null ? null : StartupRegistration.ExtractExecutablePath(command);
        if (path is null || !IsUnder(path, installRoot))
        {
            return false;
        }

        runKey.DeleteValue(StartupRegistration.ValueName);
        return true;
    }

    private static bool IsUnder(string path, string root)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
