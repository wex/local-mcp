using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using LocalMcp.App.Composition;
using LocalMcp.App.Localization;
using LocalMcp.Core.Localization;
using Microsoft.Extensions.Logging;

namespace LocalMcp.App.Shell;

/// <summary>
/// The main window: navigation between discovered features (<see cref="IFeatureModule"/>), the
/// pause switch and the "Start with Windows" switch. Reopens the page shown last.
/// </summary>
public sealed partial class MainWindowViewModel : ObservableObject
{
    /// <summary>The product name, shown untranslated in the window title and header.</summary>
    public const string AppName = "local-mcp";

    private readonly IServiceProvider _services;
    private readonly ShellSettingsStore _settings;
    private readonly ILogger<MainWindowViewModel> _logger;
    private readonly ProjectCaption? _project;
    private readonly SynchronizationContext? _context;

    /// <param name="features">The pages, in order.</param>
    /// <param name="services">Creates the pages' views.</param>
    /// <param name="pause">The pause switch.</param>
    /// <param name="startWithWindows">The Run key switch.</param>
    /// <param name="settings">Remembers the page shown last.</param>
    /// <param name="logger">The app log.</param>
    /// <param name="project">Names a portable copy's project in the title (PLAN 7j); without it the title is the app's name.</param>
    public MainWindowViewModel(
        IReadOnlyList<IFeatureModule> features,
        IServiceProvider services,
        PauseSwitchViewModel pause,
        StartWithWindowsViewModel startWithWindows,
        ShellSettingsStore settings,
        ILogger<MainWindowViewModel> logger,
        ProjectCaption? project = null)
    {
        ArgumentNullException.ThrowIfNull(features);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(pause);
        ArgumentNullException.ThrowIfNull(startWithWindows);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);

        Features = features;
        _services = services;
        Pause = pause;
        StartWithWindows = startWithWindows;
        _settings = settings;
        _logger = logger;
        _project = project;

        // Created on the UI thread in the app; a rename from another thread is posted there.
        _context = SynchronizationContext.Current;
        if (_project is not null)
        {
            _project.Changed += OnProjectChanged;
        }

        SelectedFeature = LastShown(features, settings.Load()) ?? (features.Count > 0 ? features[0] : null);
    }

    public IReadOnlyList<IFeatureModule> Features { get; }

    public PauseSwitchViewModel Pause { get; }

    public StartWithWindowsViewModel StartWithWindows { get; }

    /// <summary>The window's title: the app's name, and in a portable copy the project's name and that the copy is portable.</summary>
    public string Title => _project?.WindowTitle ?? AppName;

    /// <summary>Shown next to the app's name in the header of a portable copy: "Sales (portable)"; otherwise null.</summary>
    public string? ProjectLabel => _project?.HeaderLabel;

    /// <summary>The app runs as administrator; the window says that it does not need to.</summary>
    public bool IsElevated { get; init; } = Core.Runtime.ProcessElevation.IsElevated;

    [ObservableProperty]
    public partial IFeatureModule? SelectedFeature { get; set; }

    [ObservableProperty]
    public partial FrameworkElement? CurrentView { get; private set; }

    /// <summary>Shows the first feature of type <typeparamref name="TFeature"/>.</summary>
    /// <returns>False if no such feature was discovered.</returns>
    public bool NavigateTo<TFeature>()
        where TFeature : IFeatureModule
    {
        var feature = Features.OfType<TFeature>().FirstOrDefault();
        if (feature is null)
        {
            return false;
        }

        SelectedFeature = feature;
        return true;
    }

    partial void OnSelectedFeatureChanged(IFeatureModule? value)
    {
        CurrentView = value is null ? null : CreateView(value);
        if (value is not null)
        {
            _settings.Update(s => s with { LastPage = value.Title, LastPageType = value.GetType().FullName });
        }
    }

    /// <summary>The page shown last: by its title, or by its type when the title changed with the language.</summary>
    private static IFeatureModule? LastShown(IReadOnlyList<IFeatureModule> features, ShellSettings settings)
    {
        var byTitle = features.FirstOrDefault(f => string.Equals(f.Title, settings.LastPage, StringComparison.Ordinal));
        if (byTitle is not null || settings.LastPageType is null)
        {
            return byTitle;
        }

        var byType = features.Where(f => string.Equals(f.GetType().FullName, settings.LastPageType, StringComparison.Ordinal)).ToList();
        return byType.Count == 1 ? byType[0] : null;
    }

    private void OnProjectChanged(object? sender, EventArgs e)
    {
        if (_context is null || SynchronizationContext.Current == _context)
        {
            RaiseProjectChanged();
        }
        else
        {
            _context.Post(_ => RaiseProjectChanged(), null);
        }
    }

    private void RaiseProjectChanged()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(ProjectLabel));
    }

    private FrameworkElement CreateView(IFeatureModule feature)
    {
        try
        {
            return feature.CreateView(_services);
        }
#pragma warning disable CA1031 // One broken page must not take the window down; the error is logged and shown.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogViewFailed(feature.Title, ex);
            return new TextBlock
            {
                Text = T.Format("Shell.PageFailed", feature.Title, CoreText.ForUser(ex)),
                TextWrapping = TextWrapping.Wrap,
            };
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Creating the view of feature {Feature} failed.")]
    private partial void LogViewFailed(string feature, Exception exception);
}
