using System.Windows;
using System.Windows.Controls;
using LocalMcp.App.Composition;
using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.App.Features.Workspace;

/// <summary>
/// The Workspace settings page (SPEC 9.2) with the saved workspaces (WP 4C). After Shared
/// folders (250), before Scripts (280).
/// </summary>
internal sealed class WorkspaceFeature : IFeatureModule
{
    public string Title => T.Get("Workspace.Title");

    public int Order => 260;

    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddTransient<WorkspaceSettingsViewModel>();
        services.TryAddTransient<SavedWorkspacesViewModel>();
        services.TryAddSingleton<IConfirmationPrompt, MessageBoxConfirmationPrompt>();
    }

    public FrameworkElement CreateView(IServiceProvider services)
    {
        WorkspaceSettingsViewModel viewModel;
        try
        {
            viewModel = CreateViewModel(services);
        }
        catch (InvalidOperationException ex)
        {
            return new TextBlock { Text = T.Format("Workspace.Unavailable", CoreText.ForUser(ex)), TextWrapping = TextWrapping.Wrap };
        }

        var view = new WorkspaceView(viewModel);
        _ = viewModel.LoadAsync();
        return view;
    }

    /// <summary>The settings form, with the saved workspaces list when the store is registered.</summary>
    internal static WorkspaceSettingsViewModel CreateViewModel(IServiceProvider services)
    {
        var viewModel = services.GetRequiredService<WorkspaceSettingsViewModel>();
        if (services.GetService<ISavedWorkspaces>() is not null)
        {
            viewModel.Saved = services.GetRequiredService<SavedWorkspacesViewModel>();
        }

        return viewModel;
    }
}
