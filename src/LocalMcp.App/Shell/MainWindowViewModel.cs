using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using LocalMcp.App.Composition;

namespace LocalMcp.App.Shell;

/// <summary>Navigation between discovered features.</summary>
public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly IServiceProvider _services;

    public MainWindowViewModel(IReadOnlyList<IFeatureModule> features, IServiceProvider services)
    {
        Features = features;
        _services = services;
        SelectedFeature = features.Count > 0 ? features[0] : null;
    }

    public IReadOnlyList<IFeatureModule> Features { get; }

    [ObservableProperty]
    public partial IFeatureModule? SelectedFeature { get; set; }

    [ObservableProperty]
    public partial FrameworkElement? CurrentView { get; private set; }

    partial void OnSelectedFeatureChanged(IFeatureModule? value) =>
        CurrentView = value?.CreateView(_services);
}
