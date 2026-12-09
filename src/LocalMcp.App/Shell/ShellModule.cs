using System.IO;
using LocalMcp.Core.Contracts;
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
            Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, WellKnownNames.AppExecutable)));
        services.TryAddSingleton<ShellSettingsStore>();
        services.TryAddSingleton<ShellController>();
        services.TryAddSingleton<IShellCommands>(sp => sp.GetRequiredService<ShellController>());
        services.TryAddSingleton<PauseSwitchViewModel>();
        services.TryAddSingleton<StartWithWindowsViewModel>();
        services.TryAddSingleton<TrayMenuViewModel>();
        services.TryAddSingleton<ShellHost>();
    }
}
