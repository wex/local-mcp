using System.Windows;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.App.Composition;

/// <summary>
/// A page of the main window (PLAN 1, "no shared registration files"). Each UI work package
/// adds one non-abstract class implementing this interface under
/// <c>Features/&lt;Feature&gt;/</c>; <see cref="FeatureCatalog"/> finds it by reflection.
/// The class needs a public or internal parameterless constructor and must not take
/// dependencies in it: services go through <see cref="ConfigureServices"/> and
/// <see cref="CreateView"/>.
/// </summary>
public interface IFeatureModule
{
    /// <summary>
    /// Navigation label in the UI language, from the key <c>&lt;Area&gt;.Title</c> (PLAN 7d). The
    /// shell remembers the last page by type, so the label may differ between starts.
    /// </summary>
    string Title { get; }

    /// <summary>Position in the navigation list; lower comes first. Gaps of 100 leave room.</summary>
    int Order { get; }

    /// <summary>Registers the feature's view models and services. Called once at start-up.</summary>
    void ConfigureServices(IServiceCollection services);

    /// <summary>Creates the page. Called on the UI thread each time the page is shown.</summary>
    FrameworkElement CreateView(IServiceProvider services);
}
