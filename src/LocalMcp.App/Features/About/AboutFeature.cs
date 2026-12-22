using System.Windows;
using System.Windows.Controls;
using LocalMcp.App.Composition;
using LocalMcp.App.Localization;
using LocalMcp.App.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.App.Features.About;

/// <summary>
/// The About page: version and updates (WP 3B), links and contributors (WP 8B). Also registers the updater, which checks the
/// GitHub releases at start-up and daily when the app is installed (docs/release.md). A portable
/// copy (PLAN 7j) never checks: the updater and the page take that from <c>AppPaths.IsPortable</c>,
/// and the page shows the project and how to update by hand instead.
/// </summary>
internal sealed class AboutFeature : IFeatureModule
{
    public string Title => T.Get("About.Title");

    public int Order => 10_000;

    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddSingleton<IUpdateClient, VelopackUpdateClient>();
        services.TryAddSingleton<UpdateService>();
        services.AddHostedService(sp => sp.GetRequiredService<UpdateService>());
        services.TryAddTransient(sp => new LanguageSelectorViewModel(sp.GetRequiredService<ShellSettingsStore>()));
        services.TryAddSingleton<ILinkOpener, ShellLinkOpener>();
        services.TryAddSingleton<ContributorCatalog>();
        services.TryAddTransient<AboutViewModel>();
    }

    public FrameworkElement CreateView(IServiceProvider services)
    {
        AboutViewModel viewModel;
        try
        {
            viewModel = services.GetRequiredService<AboutViewModel>();
        }
        catch (InvalidOperationException ex)
        {
            return new TextBlock { Text = T.Format("About.Unavailable", ex.Message), TextWrapping = TextWrapping.Wrap };
        }

        return new AboutView(viewModel);
    }
}
