using System.Windows;

namespace LocalMcp.App.Features.Clients;

internal interface IClipboardService
{
    void SetText(string text);
}

internal sealed class WpfClipboardService : IClipboardService
{
    public void SetText(string text) => Clipboard.SetText(text);
}
