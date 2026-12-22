using System.IO;
using LocalMcp.App.Composition;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.App.Shell;

/// <summary>Registers the shell's services (WP 1I). Main window and its view model are registered by the composition root.</summary>
internal sealed class ShellModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<IRunKey, CurrentUserRunKey>();
        services.TryAddSingleton(sp => new StartupRegistration(
            sp.GetRequiredService<IRunKey>(),
            Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, WellKnownNames.AppExecutable))
        {
            // Not in a portable copy: the folder may move (PLAN 7j).
            IsOffered = !sp.GetRequiredService<AppPaths>().IsPortable,
        });
        services.TryAddSingleton<ShellSettingsStore>();
        services.TryAddSingleton<ShellController>();
        services.TryAddSingleton<IShellCommands>(sp => sp.GetRequiredService<ShellController>());
        services.TryAddSingleton<PauseSwitchViewModel>();
        services.TryAddSingleton<StartWithWindowsViewModel>();
        services.TryAddSingleton<TrayMenuViewModel>();
        services.TryAddSingleton<ShellHost>();

        // Portable projects (PLAN 7j): the caption of the running copy and the checks of the
        // project folder, which run before the host starts and do nothing in an installed copy.
        services.TryAddSingleton<ProjectCaption>();
        services.TryAddSingleton<IProjectFolder, ProjectFolder>();
        services.TryAddSingleton<IStartupPrompt, MessageBoxStartupPrompt>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStartupStep, ProjectStartupStep>());
    }
}
