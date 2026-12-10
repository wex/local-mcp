using System.Windows;
using System.Windows.Controls;
using LocalMcp.App.Composition;
using LocalMcp.App.Localization;
using LocalMcp.Core.Localization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.App.Features.Activity;

/// <summary>The Activity page (WP 1K, SPEC 7.3).</summary>
internal sealed class ActivityFeature : IFeatureModule
{
    public string Title => T.Get("Activity.Title");

    public int Order => 200;

    public void ConfigureServices(IServiceCollection services) =>
        services.TryAddTransient<ActivityViewModel>();

    public FrameworkElement CreateView(IServiceProvider services)
    {
        ActivityViewModel viewModel;
        try
        {
            viewModel = services.GetRequiredService<ActivityViewModel>();
        }
        catch (InvalidOperationException ex)
        {
            // The activity log is not registered (e.g. a branch without WP 1F).
            return new TextBlock { Text = T.Format("Activity.Unavailable", CoreText.ForUser(ex)), TextWrapping = TextWrapping.Wrap };
        }

        var view = new ActivityView(viewModel);
        _ = viewModel.LoadAsync();
        return view;
    }
}
