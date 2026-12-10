using System.Windows;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Features.Approval;

/// <summary>
/// Shows each prompt in its own modeless, topmost <see cref="ApprovalWindow"/>. A remote
/// client's prompt also flashes on the taskbar until the user comes to it (PLAN 7e).
/// </summary>
internal sealed class WindowApprovalPresenter : IApprovalPresenter
{
    private const double CascadeStep = 28;

    // Touched only on the UI thread.
    private readonly Dictionary<ApprovalPromptViewModel, ApprovalWindow> _windows = [];

    public Task ShowAsync(ApprovalPromptViewModel prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            throw new LocalMcpException(ErrorCode.Internal, "The approval window cannot be shown because the app is shutting down.");
        }

        return dispatcher.InvokeAsync(() => Show(prompt)).Task;
    }

    public Task CloseAsync(ApprovalPromptViewModel prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return Task.CompletedTask;
        }

        return dispatcher.InvokeAsync(() =>
        {
            prompt.Expire();
            if (_windows.Remove(prompt, out var window))
            {
                window.Close();
            }
        }).Task;
    }

    public Task ActivateAsync(ApprovalPromptViewModel prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return Task.CompletedTask;
        }

        return dispatcher.InvokeAsync(() =>
        {
            if (prompt.IsClosed || !_windows.TryGetValue(prompt, out var window))
            {
                return;
            }

            if (window.WindowState == WindowState.Minimized)
            {
                window.WindowState = WindowState.Normal;
            }

            window.Activate();

            // Activate alone may only flash the taskbar button when another process had the focus.
            window.Topmost = false;
            window.Topmost = true;
            window.Focus();
        }).Task;
    }

    private void Show(ApprovalPromptViewModel prompt)
    {
        if (prompt.IsClosed)
        {
            return;
        }

        var window = new ApprovalWindow(prompt);
        var area = SystemParameters.WorkArea;
        var offset = CascadeStep * (_windows.Count % 8);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = area.Left + Math.Max(0, (area.Width - window.Width) / 2) + offset;
        window.Top = area.Top + Math.Max(0, (area.Height - window.Height) / 2) + offset;
        window.Closed += (_, _) =>
        {
            _windows.Remove(prompt);

            // Closing the window without answering counts as Deny; a no-op once answered.
            prompt.Deny();
        };

        _windows[prompt] = window;
        window.Show();
        window.Activate();
        if (prompt.IsRemote)
        {
            WindowFlash.UntilForeground(window);
        }
    }
}
