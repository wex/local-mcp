using System.Windows;
using System.Windows.Controls;
using LocalMcp.App.Composition;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.App.Features.About;

/// <summary>
/// Sample feature showing the <see cref="IFeatureModule"/> convention. Kept as the
/// "About" page; real features follow the same shape under Features/&lt;Name&gt;/.
/// </summary>
internal sealed class AboutFeature : IFeatureModule
{
    public string Title => "About";

    public int Order => 10_000;

    public void ConfigureServices(IServiceCollection services)
    {
    }

    public FrameworkElement CreateView(IServiceProvider services)
    {
        var version = typeof(AboutFeature).Assembly.GetName().Version?.ToString() ?? "unknown";
        return new StackPanel
        {
            Children =
            {
                new TextBlock { Text = "local-mcp", FontSize = 20, FontWeight = FontWeights.SemiBold },
                new TextBlock { Text = $"Version {version}", Margin = new Thickness(0, 4, 0, 0) },
                new TextBlock
                {
                    Text = "A local MCP server that gives AI agents guarded access to your databases.",
                    Margin = new Thickness(0, 12, 0, 0),
                    TextWrapping = TextWrapping.Wrap,
                },
            },
        };
    }
}
