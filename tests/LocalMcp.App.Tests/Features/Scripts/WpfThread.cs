using LocalMcp.App.Tests.Shell;

namespace LocalMcp.App.Tests.Features.Scripts;

/// <summary>
/// Runs a WPF test action on STA through <see cref="ShellTestSupport.RunOnSta"/>, which shuts the
/// thread's dispatcher down afterwards (WP 10C, moved there at integration).
/// </summary>
internal static class WpfThread
{
    /// <summary><see cref="ShellTestSupport.RunOnSta"/>, which now shuts the dispatcher down itself.</summary>
    public static void Run(Action action) => ShellTestSupport.RunOnSta(action);
}
