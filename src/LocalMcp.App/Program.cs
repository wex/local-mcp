using LocalMcp.App.Features.About;
using LocalMcp.App.Localization;
using LocalMcp.App.Shell;
using LocalMcp.Core.Runtime;
using Velopack;

namespace LocalMcp.App;

/// <summary>
/// Process entry point. Velopack runs first: when the installer or the updater starts the app
/// with one of its hook arguments, <see cref="VelopackApp.Run"/> handles it and ends the process
/// before any WPF code runs (WP 3B). Otherwise the WPF application starts as before.
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main()
    {
        VelopackApp.Build()
            // A downloaded update is installed only when the user clicks "Restart to update"
            // on the About page, never silently at the next start.
            .SetAutoApplyOnStartup(false)
            .OnBeforeUninstallFastCallback(_ => InstallHooks.BeforeUninstall())
            .Run();

        // The UI language is fixed for the process and must be set before the first window
        // (or message box) exists (PLAN 7d). A portable copy reads it from its project folder.
        UiLanguage.Apply(ShellSettingsStore.ReadLanguage(AppPaths.Resolve()));

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
