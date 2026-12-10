namespace LocalMcp.App.Shell.Tray;

/// <summary>
/// Shows the page where remote access is turned on (the Clients page). The tray turns remote
/// access off by itself, but turning it on goes through that page, which asks for the
/// data notice the first time.
/// </summary>
public interface IRemoteAccessPage
{
    void Show();
}
