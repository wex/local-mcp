using System.Windows;
using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.App.Shell.Tray;

/// <summary>
/// Windows notifications from the tray icon, for features that must reach the user while the
/// main window is hidden (a remote client's approval prompt, PLAN 7e). Safe to call from any
/// thread; does nothing while there is no tray icon.
/// </summary>
internal interface ITrayNotifications
{
    /// <param name="title">At most 63 characters are shown.</param>
    /// <param name="text">At most 255 characters are shown.</param>
    /// <param name="onClick">Run on the UI thread when the user clicks the notification; null for none.</param>
    void Show(string title, string text, Action? onClick);
}

/// <summary>
/// <see cref="ITrayNotifications"/> through the shell's <see cref="NotifyIcon"/>. The icon is
/// created by the shell host without the container, so it registers itself here while it
/// exists (<see cref="Attach"/>); only the UI thread touches it.
/// </summary>
internal sealed class TrayNotifications : ITrayNotifications
{
    // Set and read on the UI thread only.
    private static NotifyIcon? _icon;

    public void Show(string title, string text, Action? onClick)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(text);
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return;
        }

        dispatcher.BeginInvoke(() => _icon?.ShowNotification(title, text, onClick, warning: true));
    }

    /// <summary>The icon that shows notifications from now on (the newest one wins).</summary>
    internal static void Attach(NotifyIcon icon) => _icon = icon;

    /// <summary>The icon is going away.</summary>
    internal static void Detach(NotifyIcon icon)
    {
        if (ReferenceEquals(_icon, icon))
        {
            _icon = null;
        }
    }
}

/// <summary>Registers <see cref="ITrayNotifications"/>.</summary>
internal sealed class TrayModule : IServiceModule
{
    public void Register(IServiceCollection services) => services.TryAddSingleton<ITrayNotifications, TrayNotifications>();
}
