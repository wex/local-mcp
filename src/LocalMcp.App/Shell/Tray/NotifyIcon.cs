using System.Windows.Interop;

namespace LocalMcp.App.Shell.Tray;

/// <summary>
/// A notification-area icon over <c>Shell_NotifyIcon</c>, with a native pop-up menu. Owns a
/// hidden top-level window that receives the icon's mouse messages and the shell's
/// "TaskbarCreated" broadcast (sent after Explorer restarts), on which the icon is added again.
/// Create and use it on the UI thread.
/// </summary>
internal sealed class NotifyIcon : IDisposable
{
    private const int IconId = 1;
    private const int CallbackMessage = NativeMethods.WmApp + 1;

    private readonly HwndSource _window;
    private readonly uint _taskbarCreatedMessage;
    private IntPtr _icon;
    private string _toolTip = string.Empty;
    private bool _added;
    private bool _disposed;
    private Action? _notificationClick;

    public NotifyIcon()
    {
        _taskbarCreatedMessage = NativeMethods.RegisterWindowMessage("TaskbarCreated");

        // Not a message-only window: those do not receive the TaskbarCreated broadcast.
        _window = new HwndSource(new HwndSourceParameters("local-mcp tray")
        {
            WindowStyle = 0,
            Width = 0,
            Height = 0,
        });
        _window.AddHook(WndProc);
        TrayNotifications.Attach(this);
    }

    /// <summary>Left click on the icon.</summary>
    public event EventHandler? Click;

    /// <summary>Supplies the menu shown on right click.</summary>
    public Func<IReadOnlyList<TrayMenuItem>>? MenuProvider { get; set; }

    /// <summary>Sets the icon and tooltip, adding the icon to the notification area on the first call.</summary>
    /// <param name="icon">HICON; the caller keeps it alive while it is shown.</param>
    /// <param name="toolTip">Tooltip text, at most 127 characters.</param>
    public void Update(IntPtr icon, string toolTip)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _icon = icon;
        _toolTip = toolTip.Length > 127 ? toolTip[..127] : toolTip;

        var data = NewData(NativeMethods.NifMessage | NativeMethods.NifIcon | NativeMethods.NifTip);
        data.CallbackMessage = CallbackMessage;
        data.Icon = _icon;
        data.Tip = _toolTip;
        if (_added)
        {
            NativeMethods.ShellNotifyIcon(NativeMethods.NimModify, ref data);
        }
        else
        {
            _added = NativeMethods.ShellNotifyIcon(NativeMethods.NimAdd, ref data);
        }
    }

    /// <summary>Shows a notification (a toast on Windows 10 and 11) from the icon.</summary>
    /// <param name="title">At most 63 characters are shown.</param>
    /// <param name="text">At most 255 characters are shown.</param>
    /// <param name="onClick">Run when the user clicks this notification; replaced by the next notification.</param>
    /// <param name="warning">Show the warning icon instead of the information icon.</param>
    public void ShowNotification(string title, string text, Action? onClick = null, bool warning = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_added)
        {
            return;
        }

        var data = NewData(NativeMethods.NifInfo);
        data.InfoTitle = title.Length > 63 ? title[..63] : title;
        data.Info = text.Length > 255 ? text[..255] : text;
        data.InfoFlags = warning ? NativeMethods.NiifWarning : NativeMethods.NiifInfo;
        _notificationClick = onClick;
        NativeMethods.ShellNotifyIcon(NativeMethods.NimModify, ref data);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        TrayNotifications.Detach(this);
        _notificationClick = null;
        if (_added)
        {
            var data = NewData(0);
            NativeMethods.ShellNotifyIcon(NativeMethods.NimDelete, ref data);
            _added = false;
        }

        _window.RemoveHook(WndProc);
        _window.Dispose();
    }

    private NativeMethods.NotifyIconData NewData(int flags) => new()
    {
        Size = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.NotifyIconData>(),
        Window = _window.Handle,
        Id = IconId,
        Flags = flags,
        Tip = string.Empty,
        Info = string.Empty,
        InfoTitle = string.Empty,
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == CallbackMessage)
        {
            switch ((int)(lParam.ToInt64() & 0xFFFF))
            {
                case NativeMethods.WmLButtonUp:
                    Click?.Invoke(this, EventArgs.Empty);
                    break;
                case NativeMethods.WmRButtonUp:
                case NativeMethods.WmContextMenu:
                    ShowMenu();
                    break;
                case NativeMethods.NinBalloonUserClick:
                    // Also sent for a click in the notification centre after the toast timed out,
                    // so the action stays until the next notification replaces it.
                    _notificationClick?.Invoke();
                    break;
            }

            handled = true;
        }
        else if (_taskbarCreatedMessage != 0 && msg == (int)_taskbarCreatedMessage && !_disposed)
        {
            _added = false;
            Update(_icon, _toolTip);
        }

        return IntPtr.Zero;
    }

    private void ShowMenu()
    {
        var items = MenuProvider?.Invoke();
        if (items is null || items.Count == 0)
        {
            return;
        }

        var menu = NativeMethods.CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return;
        }

        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item.IsSeparator)
                {
                    NativeMethods.AppendMenu(menu, NativeMethods.MfSeparator, UIntPtr.Zero, null);
                    continue;
                }

                // Command ids are 1-based; TrackPopupMenuEx returns 0 when nothing was chosen.
                var flags = NativeMethods.MfString | (item.IsChecked ? NativeMethods.MfChecked : 0) | (item.IsInfo ? NativeMethods.MfGrayed : 0);
                NativeMethods.AppendMenu(menu, flags, (UIntPtr)(uint)(i + 1), item.Text);
                if (item.IsDefault)
                {
                    NativeMethods.SetMenuDefaultItem(menu, (uint)(i + 1), 0);
                }
            }

            NativeMethods.GetCursorPos(out var point);

            // Without this the menu does not close when the user clicks elsewhere.
            NativeMethods.SetForegroundWindow(_window.Handle);
            var chosen = NativeMethods.TrackPopupMenuEx(
                menu,
                NativeMethods.TpmReturnCmd | NativeMethods.TpmRightButton | NativeMethods.TpmNoNotify,
                point.X,
                point.Y,
                _window.Handle,
                IntPtr.Zero);
            NativeMethods.PostMessage(_window.Handle, NativeMethods.WmNull, IntPtr.Zero, IntPtr.Zero);

            if (chosen > 0 && chosen <= items.Count)
            {
                var command = items[chosen - 1].Command;
                if (command?.CanExecute(null) == true)
                {
                    command.Execute(null);
                }
            }
        }
        finally
        {
            NativeMethods.DestroyMenu(menu);
        }
    }
}
