using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalMcp.App.Localization;
using Microsoft.Win32.SafeHandles;

namespace LocalMcp.App.Shell.Tray;

/// <summary>
/// The app icon, drawn in code so no image file is needed: a database cylinder on blue while
/// running, pause bars on amber while paused.
/// </summary>
internal static class AppIcon
{
    private static readonly Color RunningColor = Color.FromRgb(0x2B, 0x6C, 0xB0);
    private static readonly Color PausedColor = Color.FromRgb(0xC7, 0x77, 0x00);

    /// <summary>Draws the icon at <paramref name="size"/> pixels. Must run on a UI (STA) thread.</summary>
    public static BitmapSource Render(int size, bool paused)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var s = (double)size;
            var background = new SolidColorBrush(paused ? PausedColor : RunningColor);
            background.Freeze();
            dc.DrawRoundedRectangle(background, null, new Rect(0, 0, s, s), s * 0.2, s * 0.2);

            if (paused)
            {
                var barWidth = s * 0.16;
                var top = s * 0.24;
                var height = s * 0.52;
                dc.DrawRectangle(Brushes.White, null, new Rect(s * 0.3, top, barWidth, height));
                dc.DrawRectangle(Brushes.White, null, new Rect(s * 0.54, top, barWidth, height));
            }
            else
            {
                // A database cylinder: body, bottom curve, and a top ellipse outlined in the background colour.
                var left = s * 0.24;
                var width = s * 0.52;
                var rim = s * 0.11;
                var top = s * 0.24;
                var bottom = s * 0.76;
                dc.DrawRectangle(Brushes.White, null, new Rect(left, top, width, bottom - top));
                dc.DrawEllipse(Brushes.White, null, new Point(s / 2, bottom), width / 2, rim);
                var outline = new Pen(background, Math.Max(1, s / 16));
                outline.Freeze();
                dc.DrawEllipse(Brushes.White, outline, new Point(s / 2, top), width / 2, rim);
            }
        }

        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>Creates a Win32 icon handle for the tray, at the system's small-icon size.</summary>
    public static IconHandle CreateTrayIcon(bool paused)
    {
        var size = NativeMethods.GetSystemMetrics(NativeMethods.SmCxSmIcon);
        if (size <= 0)
        {
            size = 16;
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(Render(size, paused)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        var png = stream.ToArray();

        // Icon resources may hold PNG data since Windows Vista.
        var handle = NativeMethods.CreateIconFromResourceEx(png, (uint)png.Length, true, 0x00030000, size, size, 0);
        if (handle == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), T.Get("Tray.IconFailed"));
        }

        return new IconHandle(handle);
    }
}

/// <summary>An owned HICON, destroyed on dispose.</summary>
internal sealed class IconHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public IconHandle(IntPtr handle)
        : base(ownsHandle: true) => SetHandle(handle);

    protected override bool ReleaseHandle() => NativeMethods.DestroyIcon(handle);
}
