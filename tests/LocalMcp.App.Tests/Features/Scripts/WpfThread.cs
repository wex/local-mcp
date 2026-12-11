using System.Windows.Threading;
using LocalMcp.App.Tests.Shell;

namespace LocalMcp.App.Tests.Features.Scripts;

/// <summary>
/// Runs a WPF test action on STA through <see cref="ShellTestSupport.RunOnSta"/> and shuts the
/// thread's dispatcher down afterwards. A dispatcher left running on each of many finished STA
/// threads made the full test run end with "Foreground threads were left running" (WP 10C).
/// </summary>
internal static class WpfThread
{
    public static void Run(Action action) =>
        ShellTestSupport.RunOnSta(() =>
        {
            try
            {
                action();
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
}
