using System.IO;
using System.Security;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Localization;
using Microsoft.Extensions.Logging;

namespace LocalMcp.App.Shell;

/// <summary>The "Start with Windows" switch, shown in the main window and the tray menu.</summary>
public sealed partial class StartWithWindowsViewModel : ObservableObject
{
    private readonly StartupRegistration _registration;
    private readonly ILogger<StartWithWindowsViewModel> _logger;
    private bool _isEnabled;

    public StartWithWindowsViewModel(StartupRegistration registration, ILogger<StartWithWindowsViewModel> logger)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(logger);
        _registration = registration;
        _logger = logger;
        Refresh();
    }

    /// <summary>False in a portable copy, where the switch is not shown and never touches the Run key (PLAN 7j).</summary>
    public bool IsOffered => _registration.IsOffered;

    /// <summary>On when the app is registered to start at sign-in. Setting it writes the Run key.</summary>
    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (value == _isEnabled || !IsOffered)
            {
                return;
            }

            if (TryChange(() =>
            {
                if (value)
                {
                    _registration.Enable();
                }
                else
                {
                    _registration.Disable();
                }
            }))
            {
                _isEnabled = value;
                Error = null;
            }

            // Raised also on failure, so a bound check box snaps back to the real state.
            OnPropertyChanged();
        }
    }

    /// <summary>Message for the user when the registry could not be changed; null otherwise.</summary>
    [ObservableProperty]
    public partial string? Error { get; private set; }

    [RelayCommand]
    private void Toggle() => IsEnabled = !IsEnabled;

    /// <summary>Reads the registry again (it may have been changed outside the app).</summary>
    public void Refresh()
    {
        if (!IsOffered)
        {
            return;
        }

        var enabled = _isEnabled;
        if (TryChange(() => enabled = _registration.IsEnabled))
        {
            SetProperty(ref _isEnabled, enabled, nameof(IsEnabled));
        }
    }

    private bool TryChange(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
        {
            LogRegistryFailed(ex);
            Error = T.Format("Shell.StartWithWindowsFailed", ex.Message);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read or change the Run key.")]
    private partial void LogRegistryFailed(Exception exception);
}
