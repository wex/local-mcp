using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LocalMcp.App.Tests.Features.Clients;

/// <summary>
/// Lays a view out off-screen and reads its text; with <c>LOCALMCP_SCREENSHOTS</c> set to a
/// folder, also writes PNGs there (nothing is shown on screen).
/// </summary>
internal static class PageRendering
{
    /// <summary>Sets the UI and regional culture of the (STA test) thread.</summary>
    public static void UseCulture(string name)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(name);
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
    }

    /// <summary>Puts <paramref name="view"/> on a white page of <paramref name="width"/> and lays it out at its full height.</summary>
    public static Border Layout(FrameworkElement view, double width = 800)
    {
        var page = new Border { Background = Brushes.White, Padding = new Thickness(16), Width = width, Child = view };
        page.Measure(new Size(width, double.PositiveInfinity));
        page.Arrange(new Rect(page.DesiredSize));
        page.UpdateLayout();
        return page;
    }

    /// <summary>The text of every visible TextBlock, button and header under <paramref name="root"/>.</summary>
    public static IEnumerable<string> Texts(DependencyObject root)
    {
        // Collapsed parts (another provider's settings) are not read. IsVisible is false
        // off-screen, so Visibility is checked instead.
        if (root is UIElement element && element.Visibility != Visibility.Visible)
        {
            yield break;
        }

        switch (root)
        {
            case TextBlock block:
                yield return block.Text;
                break;
            case ContentControl { Content: string text }:
                yield return text;
                break;
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            foreach (var text in Texts(VisualTreeHelper.GetChild(root, i)))
            {
                yield return text;
            }
        }
    }

    /// <summary>Elements under <paramref name="root"/> whose text is cut off: a TextBlock or button narrower than its text needs.</summary>
    public static IEnumerable<string> Clipped(DependencyObject root)
    {
        if (root is UIElement element && element.Visibility != Visibility.Visible)
        {
            yield break;
        }

        if (root is TextBlock { TextWrapping: TextWrapping.NoWrap, Text.Length: > 0 } block && block.ActualWidth > 0)
        {
            var needed = new FormattedText(
                block.Text,
                CultureInfo.CurrentUICulture,
                block.FlowDirection,
                new Typeface(block.FontFamily, block.FontStyle, block.FontWeight, block.FontStretch),
                block.FontSize,
                Brushes.Black,
                VisualTreeHelper.GetDpi(block).PixelsPerDip).WidthIncludingTrailingWhitespace;
            if (needed > block.ActualWidth + 1 && block.TextTrimming == TextTrimming.None)
            {
                yield return $"{block.Text} ({needed:0} > {block.ActualWidth:0})";
            }
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            foreach (var clipped in Clipped(VisualTreeHelper.GetChild(root, i)))
            {
                yield return clipped;
            }
        }
    }

    /// <summary>Writes <paramref name="element"/> (laid out) as <c>name.png</c> when screenshots are asked for.</summary>
    public static void Screenshot(FrameworkElement element, string name)
    {
        if (Environment.GetEnvironmentVariable("LOCALMCP_SCREENSHOTS") is not { Length: > 0 } folder)
        {
            return;
        }

        Directory.CreateDirectory(folder);
        var width = Math.Max(1, (int)Math.Ceiling(element.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(element.ActualHeight));

        // Through a VisualBrush, so an element inside a page is drawn without its offset.
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            var area = new Rect(0, 0, width, height);
            context.DrawRectangle(Brushes.White, null, area);
            context.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, area);
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name + ".png"));
        encoder.Save(file);
    }
}
