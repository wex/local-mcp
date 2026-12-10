using System.ComponentModel;
using System.Diagnostics;

namespace LocalMcp.App.Features.About;

/// <summary>Opens one of the About page's links in the default browser. Behind an interface so the view model stays testable.</summary>
internal interface ILinkOpener
{
    /// <summary>Opens <paramref name="url"/>, which <see cref="AboutLinks.IsAllowed"/> accepts.</summary>
    void Open(Uri url);
}

/// <summary>Opens a link with the shell (the user's default browser).</summary>
internal sealed class ShellLinkOpener : ILinkOpener
{
    public void Open(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!AboutLinks.IsAllowed(url))
        {
            throw new ArgumentException("Only the repository, its releases and GitHub profiles are opened.", nameof(url));
        }

        try
        {
            using var _ = Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
            // No browser registered: the address is shown as the link's tooltip.
        }
    }
}
