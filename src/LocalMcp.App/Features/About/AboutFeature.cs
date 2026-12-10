using System.Windows;
using System.Windows.Controls;
using LocalMcp.App.Composition;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.App.Features.About;

/// <summary>
/// The About page: version and updates (WP 3B). Also registers the updater, which checks the
/// GitHub releases at start-up and daily when the app is installed (docs/release.md).
/// </summary>
internal sealed class AboutFeature : IFeatureModule
{
    public string Title => "About";

    public int Order => 10_000;

    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddSingleton<IUpdateClient, VelopackUpdateClient>();
        services.TryAddSingleton<UpdateService>();
        services.AddHostedService(sp => sp.GetRequiredService<UpdateService>());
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
            return new TextBlock { Text = $"The About page is not available: {ex.Message}", TextWrapping = TextWrapping.Wrap };
        }

        return new AboutView(viewModel);
    }
}
