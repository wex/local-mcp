using System.ComponentModel;
using System.Diagnostics;

namespace LocalMcp.App.Features.Tunnel;

/// <summary>Opens a web page in the user's browser. Behind an interface so view models stay testable.</summary>
internal interface IExternalLauncher
{
    /// <summary>Opens <paramref name="url"/> (an https address the app chose, never one from the agent or a page).</summary>
    void OpenUrl(Uri url);
}

internal sealed class ShellExternalLauncher : IExternalLauncher
{
    public void OpenUrl(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (url.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("Only https pages are opened.", nameof(url));
        }

        try
        {
            using var _ = Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
            // No browser registered: the link is also shown as text.
        }
    }
}
