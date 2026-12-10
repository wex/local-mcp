using System.Windows;
using System.Windows.Controls;
using LocalMcp.App.Composition;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.App.Features.Workspace;

/// <summary>The Workspace settings page (SPEC 9.2). After Shared folders (250), before Scripts (280).</summary>
internal sealed class WorkspaceFeature : IFeatureModule
{
    public string Title => "Workspace";

    public int Order => 260;

    public void ConfigureServices(IServiceCollection services) =>
        services.TryAddTransient<WorkspaceSettingsViewModel>();

    public FrameworkElement CreateView(IServiceProvider services)
    {
        WorkspaceSettingsViewModel viewModel;
        try
        {
            viewModel = services.GetRequiredService<WorkspaceSettingsViewModel>();
        }
        catch (InvalidOperationException ex)
        {
            return new TextBlock { Text = $"The Workspace page is not available: {ex.Message}", TextWrapping = TextWrapping.Wrap };
        }

        var view = new WorkspaceView(viewModel);
        _ = viewModel.LoadAsync();
        return view;
    }
}
