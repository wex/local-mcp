using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace LocalMcp.App.Features.Approval;

/// <summary>Flashes a window's taskbar button (<c>FlashWindowEx</c>), so a prompt is noticed while the user works elsewhere.</summary>
internal static class WindowFlash
{
    private const uint FlashAll = 0x3;
    private const uint FlashTimerNoForeground = 0xC;

    /// <summary>Flashes the caption and taskbar button until the window comes to the foreground. Best effort.</summary>
    public static void UntilForeground(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var info = new FlashInfo
        {
            Size = (uint)Marshal.SizeOf<FlashInfo>(),
            Window = handle,
            Flags = FlashAll | FlashTimerNoForeground,
            Count = 0,
            Timeout = 0,
        };
        _ = FlashWindowEx(ref info);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public IntPtr Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashInfo info);
}
