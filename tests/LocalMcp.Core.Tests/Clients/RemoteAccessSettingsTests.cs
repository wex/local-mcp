using LocalMcp.Core.Clients;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Tests.Profiles;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.Core.Tests.Clients;

public sealed class RemoteAccessSettingsTests : IDisposable
{
    private readonly TempSettings _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Defaults_are_off_on_port_47822_without_a_public_URL()
    {
        using var settings = new JsonRemoteAccessSettings(_temp.Paths);

        Assert.False(settings.Current.Enabled);
        Assert.Equal(47822, settings.Current.Port);
        Assert.Null(settings.Current.PublicBaseUrl);
        Assert.Empty(settings.Current.AllowedHostRewrites);
        Assert.Equal(TimeSpan.FromMinutes(30), settings.Current.IdleTimeout);
        Assert.Null(settings.Problem);
        Assert.False(File.Exists(settings.FilePath));
    }

    [Fact]
    public async Task Saved_settings_round_trip_under_the_settings_directory()
    {
        var wanted = new RemoteAccessOptions
        {
            Enabled = true,
            Port = 50124,
            PublicBaseUrl = "https://abc-47822.euw.devtunnels.ms",
            AllowedHostRewrites = ["localhost:47822", "[::1]:47822"],
            IdleTimeout = TimeSpan.FromMinutes(10),
        };
        using (var settings = new JsonRemoteAccessSettings(_temp.Paths))
        {
            var changed = 0;
            settings.Changed += (_, _) => changed++;
            await settings.SaveAsync(wanted, Ct);
            Assert.Equal(1, changed);
            Assert.StartsWith(_temp.Paths.SettingsDirectory, settings.FilePath, StringComparison.Ordinal);
            Assert.Equal(JsonRemoteAccessSettings.FileName, Path.GetFileName(settings.FilePath));
        }

        using var reopened = new JsonRemoteAccessSettings(_temp.Paths);
        var current = reopened.Current;
        Assert.Equal(wanted.Enabled, current.Enabled);
        Assert.Equal(wanted.Port, current.Port);
        Assert.Equal(wanted.PublicBaseUrl, current.PublicBaseUrl);
        Assert.Equal(wanted.AllowedHostRewrites, current.AllowedHostRewrites);
        Assert.Equal(wanted.IdleTimeout, current.IdleTimeout);
    }

    [Fact]
    public async Task Turning_it_on_without_a_public_URL_is_USAGE()
    {
        using var settings = new JsonRemoteAccessSettings(_temp.Paths);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => settings.SaveAsync(new RemoteAccessOptions { Enabled = true }, Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.False(File.Exists(settings.FilePath));
    }

    [Theory]
    [InlineData("http://localhost:47822")]
    [InlineData("localhost:47822/mcp")]
    [InlineData("user@localhost")]
    [InlineData("")]
    [InlineData("local host")]
    public async Task A_Host_rewrite_must_be_a_bare_host_and_port(string rewrite)
    {
        using var settings = new JsonRemoteAccessSettings(_temp.Paths);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => settings.SaveAsync(
            new RemoteAccessOptions { PublicBaseUrl = "https://tunnel.example.com", AllowedHostRewrites = [rewrite] }, Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"schemaVersion": 99, "enabled": true}""")]
    [InlineData("""{"schemaVersion": 1, "enabled": true}""")]
    [InlineData("""{"schemaVersion": 1, "publicBaseUrl": "http://insecure.example.com"}""")]
    [InlineData("""{"schemaVersion": 1, "port": 80}""")]
    public async Task An_unusable_file_means_off_and_is_never_overwritten(string content)
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        var path = Path.Combine(_temp.Paths.SettingsDirectory, JsonRemoteAccessSettings.FileName);
        await File.WriteAllTextAsync(path, content, Ct);
        using var settings = new JsonRemoteAccessSettings(_temp.Paths);

        Assert.False(settings.Current.Enabled);
        Assert.Contains(path, settings.Problem, StringComparison.Ordinal);
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => settings.SaveAsync(new RemoteAccessOptions { PublicBaseUrl = "https://tunnel.example.com" }, Ct));
        Assert.Equal(ErrorCode.Internal, ex.Code);
        Assert.Equal(content, await File.ReadAllTextAsync(path, Ct));
    }

    [Fact]
    public async Task Lockout_values_and_extra_redirect_hosts_round_trip()
    {
        var wanted = new RemoteAccessOptions
        {
            PublicBaseUrl = "https://tunnel.example.com",
            MaxFailedAuth = 25,
            FailedAuthWindow = TimeSpan.FromSeconds(90),
            LockDuration = TimeSpan.FromMinutes(15),
            ExtraRedirectHosts = ["teams.microsoft.com", "login.example.com"],
        };
        using (var settings = new JsonRemoteAccessSettings(_temp.Paths))
        {
            await settings.SaveAsync(wanted, Ct);
            var json = await File.ReadAllTextAsync(settings.FilePath, Ct);
            Assert.Contains("\"maxFailedAuth\": 25", json, StringComparison.Ordinal);
            Assert.Contains("\"extraRedirectHosts\"", json, StringComparison.Ordinal);
        }

        using var reopened = new JsonRemoteAccessSettings(_temp.Paths);
        var current = reopened.Current;
        Assert.Null(reopened.Problem);
        Assert.Equal(25, current.MaxFailedAuth);
        Assert.Equal(TimeSpan.FromSeconds(90), current.FailedAuthWindow);
        Assert.Equal(TimeSpan.FromMinutes(15), current.LockDuration);
        Assert.Equal(["teams.microsoft.com", "login.example.com"], current.ExtraRedirectHosts);
    }

    [Fact]
    public async Task A_file_from_before_wave_7_reads_with_the_default_lockout_and_no_extra_hosts()
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        var path = Path.Combine(_temp.Paths.SettingsDirectory, JsonRemoteAccessSettings.FileName);
        await File.WriteAllTextAsync(path, """
            {
              "schemaVersion": 1,
              "enabled": true,
              "port": 47822,
              "publicBaseUrl": "https://tunnel.example.com",
              "allowedHostRewrites": [],
              "idleTimeout": "00:30:00"
            }
            """, Ct);
        using var settings = new JsonRemoteAccessSettings(_temp.Paths);

        var current = settings.Current;
        Assert.Null(settings.Problem);
        Assert.True(current.Enabled);
        Assert.Equal(10, current.MaxFailedAuth);
        Assert.Equal(TimeSpan.FromMinutes(1), current.FailedAuthWindow);
        Assert.Equal(TimeSpan.FromMinutes(5), current.LockDuration);
        Assert.Empty(current.ExtraRedirectHosts);
    }

    [Theory]
    [InlineData("""{"schemaVersion": 1, "maxFailedAuth": 2}""")]
    [InlineData("""{"schemaVersion": 1, "failedAuthWindow": "02:00:00"}""")]
    [InlineData("""{"schemaVersion": 1, "lockDuration": "00:00:30"}""")]
    [InlineData("""{"schemaVersion": 1, "extraRedirectHosts": ["*.example.com"]}""")]
    [InlineData("""{"schemaVersion": 1, "extraRedirectHosts": ["localhost"]}""")]
    public async Task Invalid_lockout_values_or_hosts_in_the_file_make_it_unusable(string content)
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        var path = Path.Combine(_temp.Paths.SettingsDirectory, JsonRemoteAccessSettings.FileName);
        await File.WriteAllTextAsync(path, content, Ct);
        using var settings = new JsonRemoteAccessSettings(_temp.Paths);

        Assert.NotNull(settings.Problem);
        Assert.Equal(new RemoteAccessOptions().MaxFailedAuth, settings.Current.MaxFailedAuth);
        Assert.Empty(settings.Current.ExtraRedirectHosts);
    }

    [Fact]
    public async Task A_saved_host_list_is_a_copy()
    {
        var hosts = new List<string> { "login.example.com" };
        using var settings = new JsonRemoteAccessSettings(_temp.Paths);
        await settings.SaveAsync(new RemoteAccessOptions { ExtraRedirectHosts = hosts }, Ct);

        hosts.Add("evil.example.com");

        Assert.Equal(["login.example.com"], settings.Current.ExtraRedirectHosts);
    }

    [Fact]
    public void The_clients_module_registers_the_remote_access_settings()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_temp.Paths);
        new ClientsModule().Register(services);
        using var provider = services.BuildServiceProvider();

        Assert.IsType<JsonRemoteAccessSettings>(provider.GetRequiredService<IRemoteAccessSettings>());
    }
}
