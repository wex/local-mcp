using System.Windows;
using System.Windows.Controls;
using LocalMcp.App.Composition;
using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Localization;
using LocalMcp.Core.Localization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.App.Features.Apis;

/// <summary>The APIs page (WP 9B, PLAN 7g): HTTP and GraphQL APIs as data sources. Right after Profiles.</summary>
internal sealed class ApisFeature : IFeatureModule
{
    public string Title => T.Get("Apis.Title");

    public int Order => 150;

    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddTransient<ApisViewModel>();
        services.TryAddSingleton<IConfirmationPrompt, MessageBoxConfirmationPrompt>();
    }

    public FrameworkElement CreateView(IServiceProvider services)
    {
        ApisViewModel viewModel;
        try
        {
            viewModel = services.GetRequiredService<ApisViewModel>();
        }
        catch (InvalidOperationException ex)
        {
            // The API source store or client is not registered (a build without WP 9A's Core
            // module). Show why instead of taking the whole window down.
            return new TextBlock { Text = T.Format("Apis.Unavailable", CoreText.ForUser(ex)), TextWrapping = TextWrapping.Wrap };
        }

        var view = new ApisView(viewModel);
        _ = viewModel.LoadAsync();
        return view;
    }
}
