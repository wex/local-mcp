using System.Windows;
using System.Windows.Controls;
using LocalMcp.App.Composition;
using LocalMcp.App.Localization;
using LocalMcp.Core.Localization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.App.Features.Sharing;

/// <summary>
/// The Sharing page (WP 6B): export a project package (a saved workspace, saved scripts,
/// profile templates), import one from someone else, and make a portable copy of the program
/// with a project (WP 12E). After Scripts (280), before Clients (300).
/// </summary>
internal sealed class SharingFeature : IFeatureModule
{
    public string Title => T.Get("Sharing.Title");

    public int Order => 290;

    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddTransient<ExportPackageViewModel>();
        services.TryAddTransient<ImportPackageViewModel>();
        services.TryAddTransient<PortableCopyViewModel>();
        services.TryAddTransient<Func<PortableCopyViewModel>>(sp => sp.GetRequiredService<PortableCopyViewModel>);
        services.TryAddTransient<PortableCopyLauncher>();
        services.TryAddTransient<SharingViewModel>();
        services.TryAddSingleton<ISharingDialogs, WpfSharingDialogs>();
    }

    public FrameworkElement CreateView(IServiceProvider services)
    {
        SharingViewModel viewModel;
        try
        {
            viewModel = services.GetRequiredService<SharingViewModel>();
        }
        catch (InvalidOperationException ex)
        {
            return new TextBlock { Text = T.Format("Sharing.PageUnavailable", CoreText.ForUser(ex)), TextWrapping = TextWrapping.Wrap };
        }

        var view = new SharingView(viewModel);
        _ = viewModel.Export.LoadAsync();
        return view;
    }
}

/// <summary>The parts of the Sharing page: package export and import, and the portable copy (PLAN 7j).</summary>
internal sealed class SharingViewModel
{
    /// <param name="portable">The portable copy part; without it the page does not offer one.</param>
    public SharingViewModel(ExportPackageViewModel export, ImportPackageViewModel import, PortableCopyLauncher? portable = null)
    {
        Export = export;
        Import = import;
        Portable = portable;

        // What was imported can be exported again: refresh the lists.
        import.Imported += (_, _) => _ = export.LoadAsync();
    }

    public ExportPackageViewModel Export { get; }

    public ImportPackageViewModel Import { get; }

    public PortableCopyLauncher? Portable { get; }
}
