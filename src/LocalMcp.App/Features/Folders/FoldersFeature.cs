using System.Windows;
using System.Windows.Controls;
using LocalMcp.App.Composition;
using LocalMcp.App.Localization;
using LocalMcp.Core.Localization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.App.Features.Folders;

/// <summary>The Shared folders page (WP 2B, SPEC 8.3). Between Activity (200) and Clients (300).</summary>
internal sealed class FoldersFeature : IFeatureModule
{
    public string Title => T.Get("Folders.Title");

    public int Order => 250;

    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddTransient<FoldersViewModel>();
        services.TryAddSingleton<IFolderDialogs, WpfFolderDialogs>();
    }

    public FrameworkElement CreateView(IServiceProvider services)
    {
        FoldersViewModel viewModel;
        try
        {
            viewModel = services.GetRequiredService<FoldersViewModel>();
        }
        catch (InvalidOperationException ex)
        {
            return new TextBlock { Text = T.Format("Folders.Unavailable", CoreText.ForUser(ex)), TextWrapping = TextWrapping.Wrap };
        }

        var view = new FoldersView(viewModel);
        _ = viewModel.LoadAsync();
        return view;
    }
}
