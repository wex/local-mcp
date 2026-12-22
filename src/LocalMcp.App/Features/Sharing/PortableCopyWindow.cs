using System.ComponentModel;
using System.Windows;
using LocalMcp.App.Localization;

namespace LocalMcp.App.Features.Sharing;

/// <summary>
/// The window of the "Create a portable copy" dialog. Its content is <see cref="PortableCopyView"/>;
/// closing the window cancels a copy that is being written.
/// </summary>
internal sealed class PortableCopyWindow : Window
{
    private readonly PortableCopyViewModel _dialog;

    public PortableCopyWindow(PortableCopyViewModel dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        _dialog = dialog;
        Title = T.Get("Sharing.PortableTitle");
        Width = 680;
        Height = 760;
        MinWidth = 480;
        MinHeight = 420;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Content = new PortableCopyView(dialog);
        dialog.CloseRequested += OnCloseRequested;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel && _dialog.CancelCommand.CanExecute(null))
        {
            _dialog.CancelCommand.Execute(null);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _dialog.CloseRequested -= OnCloseRequested;
        base.OnClosed(e);
    }

    private void OnCloseRequested(object? sender, EventArgs e) => Close();
}
