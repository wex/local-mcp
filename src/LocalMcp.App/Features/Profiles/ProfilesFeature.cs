using System.Windows;
using System.Windows.Controls;
using LocalMcp.App.Composition;
using LocalMcp.App.Localization;
using LocalMcp.Core.Localization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.App.Features.Profiles;

/// <summary>The Profiles page (WP 1J, SPEC 8.1, 8.2).</summary>
internal sealed class ProfilesFeature : IFeatureModule
{
    public string Title => T.Get("Profiles.Title");

    public int Order => 100;

    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddTransient<ProfilesViewModel>();
        services.TryAddSingleton<IConnectionInputSplitter, CoreConnectionInputSplitter>();
        services.TryAddSingleton<IConfirmationPrompt, MessageBoxConfirmationPrompt>();
        services.TryAddSingleton<IDatabaseFilePicker, WpfDatabaseFilePicker>();
    }

    public FrameworkElement CreateView(IServiceProvider services)
    {
        ProfilesViewModel viewModel;
        try
        {
            viewModel = services.GetRequiredService<ProfilesViewModel>();
        }
        catch (InvalidOperationException ex)
        {
            // A store is not registered (e.g. a branch without WP 1E). Show why instead of
            // taking the whole window down.
            return new TextBlock { Text = T.Format("Profiles.Unavailable", CoreText.ForUser(ex)), TextWrapping = TextWrapping.Wrap };
        }

        var view = new ProfilesView(viewModel);
        _ = viewModel.LoadAsync();
        return view;
    }
}
