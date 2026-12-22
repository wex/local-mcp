using System.IO;
using LocalMcp.App.Features.Clients;
using LocalMcp.Core.Runtime;

namespace LocalMcp.App.Tests.Features.Clients;

/// <summary>
/// Where the "data leaves the machine" confirmation is kept (PLAN 7j): it is an answer given by one
/// Windows account on one computer, so it is in <see cref="AppPaths.MachineDirectory"/>.
/// </summary>
public sealed class RemoteAccessNoticeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "local-mcp-tests", "notice-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void An_installed_copy_keeps_it_in_the_settings_folder_as_before()
    {
        var paths = new AppPaths(Path.Combine(_dir, "Roaming", "local-mcp"), Path.Combine(_dir, "Local", "local-mcp"));

        new FileRemoteAccessNotice(paths).Acknowledge();

        var file = Path.Combine(_dir, "Roaming", "local-mcp", "remote-access-ui.json");
        Assert.Equal("remote-access-ui.json", FileRemoteAccessNotice.FileName);
        Assert.Equal("""{"DataNoticeConfirmed":true}""", File.ReadAllText(file));
        Assert.Equal([file], Directory.GetFiles(_dir, "*", SearchOption.AllDirectories));
        Assert.True(new FileRemoteAccessNotice(paths).IsAcknowledged);
    }

    [Fact]
    public void An_installed_copy_reads_the_file_an_earlier_version_wrote()
    {
        var paths = new AppPaths(Path.Combine(_dir, "Roaming", "local-mcp"), Path.Combine(_dir, "Local", "local-mcp"));
        Directory.CreateDirectory(paths.SettingsDirectory);
        File.WriteAllText(Path.Combine(paths.SettingsDirectory, "remote-access-ui.json"), """{"DataNoticeConfirmed":true}""");

        Assert.True(new FileRemoteAccessNotice(paths).IsAcknowledged);
    }

    [Fact]
    public void A_portable_copy_keeps_it_in_the_machine_folder()
    {
        var root = Path.Combine(_dir, "Sales demo");
        var paths = AppPaths.ForPortable(root, "machine-a");

        new FileRemoteAccessNotice(paths).Acknowledge();

        var file = Path.Combine(root, "project", "machine", "machine-a", "remote-access-ui.json");
        Assert.Equal([file], Directory.GetFiles(_dir, "*", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(paths.SettingsDirectory)); // nothing in project\settings, which travels
        Assert.True(new FileRemoteAccessNotice(paths).IsAcknowledged);
    }

    [Fact]
    public void Another_account_or_computer_is_asked_again()
    {
        var root = Path.Combine(_dir, "Sales demo");
        new FileRemoteAccessNotice(AppPaths.ForPortable(root, "machine-a")).Acknowledge();

        Assert.False(new FileRemoteAccessNotice(AppPaths.ForPortable(root, "machine-b")).IsAcknowledged);
        Assert.True(new FileRemoteAccessNotice(AppPaths.ForPortable(root, "machine-a")).IsAcknowledged);
    }

    [Fact]
    public void A_confirmation_left_in_a_portable_copys_settings_folder_does_not_count()
    {
        // Someone copied an installed copy's file into the part of the project that travels.
        var paths = AppPaths.ForPortable(Path.Combine(_dir, "Sales demo"), "machine-a");
        Directory.CreateDirectory(paths.SettingsDirectory);
        File.WriteAllText(Path.Combine(paths.SettingsDirectory, "remote-access-ui.json"), """{"DataNoticeConfirmed":true}""");

        Assert.False(new FileRemoteAccessNotice(paths).IsAcknowledged);
    }

    [Fact]
    public void An_unreadable_file_means_not_yet()
    {
        var paths = AppPaths.ForPortable(Path.Combine(_dir, "Sales demo"), "machine-a");
        Directory.CreateDirectory(paths.MachineDirectory);
        File.WriteAllText(Path.Combine(paths.MachineDirectory, "remote-access-ui.json"), "{ nope");

        Assert.False(new FileRemoteAccessNotice(paths).IsAcknowledged);
    }
}
