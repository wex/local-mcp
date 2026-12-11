using System.IO;
using LocalMcp.App.Shell;
using LocalMcp.Core.Runtime;
using Microsoft.Extensions.Logging.Abstractions;

namespace LocalMcp.App.Tests.Shell;

/// <summary>A Run key in memory, so tests never touch the real registry.</summary>
internal sealed class FakeRunKey : IRunKey
{
    public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>When set, every call throws it (e.g. to simulate a policy that blocks the key).</summary>
    public Exception? Failure { get; set; }

    public string? GetValue(string name)
    {
        ThrowIfFailing();
        return Values.TryGetValue(name, out var value) ? value : null;
    }

    public void SetValue(string name, string value)
    {
        ThrowIfFailing();
        Values[name] = value;
    }

    public void DeleteValue(string name)
    {
        ThrowIfFailing();
        Values.Remove(name);
    }

    private void ThrowIfFailing()
    {
        if (Failure is not null)
        {
            throw Failure;
        }
    }
}

internal static class ShellTestSupport
{
    public const string ExePath = @"C:\Program Files\local-mcp\LocalMcp.exe";

    public static ShellSettingsStore NewSettingsStore(AppPaths? paths = null) =>
        new(paths ?? AppPaths.ForTemp(), NullLogger<ShellSettingsStore>.Instance);

    public static StartWithWindowsViewModel NewStartWithWindows(FakeRunKey runKey) =>
        new(new StartupRegistration(runKey, ExePath, _ => true), NullLogger<StartWithWindowsViewModel>.Instance);

    // WPF set up on several STA threads at once can deadlock (seen as a hung full test run with
    // the page-rendering and app-host tests stuck), so these actions run one at a time.
    private static readonly Lock StaGate = new();

    /// <summary>
    /// Runs <paramref name="action"/> on a fresh STA thread, as WPF elements require. Only one
    /// such action runs at a time across the test assembly.
    /// </summary>
    public static void RunOnSta(Action action)
    {
        lock (StaGate)
        {
            RunOnStaCore(action);
        }
    }

    private static void RunOnStaCore(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
#pragma warning disable CA1031 // Rethrown on the test thread below.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                failure = ex;
            }
            finally
            {
                // A dispatcher left running on each finished STA thread made the whole run end
                // with "Foreground threads were left running" (WP 10C); shut it down if one exists.
                System.Windows.Threading.Dispatcher.FromThread(Thread.CurrentThread)?.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            throw new InvalidOperationException("STA action failed: " + failure.Message, failure);
        }
    }

    public static void DeleteQuietly(AppPaths paths)
    {
        var root = Path.GetDirectoryName(paths.SettingsDirectory);
        if (root is not null && Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
