using LocalMcp.Core.Clients;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Tests.Profiles;

namespace LocalMcp.Core.Tests.Clients;

public sealed class HttpTransportSettingsTests : IDisposable
{
    private readonly TempSettings _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Defaults_are_off_on_port_47821()
    {
        using var settings = new JsonHttpTransportSettings(_temp.Paths);

        Assert.False(settings.Current.Enabled);
        Assert.Equal(HttpTransportOptions.DefaultPort, settings.Current.Port);
        Assert.Equal(47821, settings.Current.Port);
        Assert.Equal(TimeSpan.FromMinutes(30), settings.Current.IdleTimeout);
        Assert.Equal("http://127.0.0.1:47821/mcp", settings.Current.EndpointUrl);
        Assert.Null(settings.Problem);
        Assert.False(File.Exists(settings.FilePath));
    }

    [Fact]
    public async Task Saved_settings_round_trip_under_the_settings_directory()
    {
        var wanted = new HttpTransportOptions { Enabled = true, Port = 50123, IdleTimeout = TimeSpan.FromMinutes(5) };
        using (var settings = new JsonHttpTransportSettings(_temp.Paths))
        {
            var changed = 0;
            settings.Changed += (_, _) => changed++;
            await settings.SaveAsync(wanted, Ct);
            Assert.Equal(1, changed);
            Assert.StartsWith(_temp.Paths.SettingsDirectory, settings.FilePath, StringComparison.Ordinal);
        }

        using var reopened = new JsonHttpTransportSettings(_temp.Paths);
        Assert.Equal(wanted, reopened.Current);
    }

    [Theory]
    [InlineData(80)]
    [InlineData(0)]
    [InlineData(70000)]
    public async Task Invalid_ports_are_USAGE(int port)
    {
        using var settings = new JsonHttpTransportSettings(_temp.Paths);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => settings.SaveAsync(new HttpTransportOptions { Enabled = true, Port = port }, Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.False(File.Exists(settings.FilePath));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"schemaVersion": 99, "enabled": true}""")]
    [InlineData("""{"schemaVersion": 1, "enabled": true, "port": 5}""")]
    public async Task An_unusable_file_means_off_and_is_never_overwritten(string content)
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        var path = Path.Combine(_temp.Paths.SettingsDirectory, JsonHttpTransportSettings.FileName);
        await File.WriteAllTextAsync(path, content, Ct);
        using var settings = new JsonHttpTransportSettings(_temp.Paths);

        Assert.False(settings.Current.Enabled);
        Assert.Contains(path, settings.Problem, StringComparison.Ordinal);
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => settings.SaveAsync(new HttpTransportOptions { Enabled = true }, Ct));
        Assert.Equal(ErrorCode.Internal, ex.Code);
        Assert.Equal(content, await File.ReadAllTextAsync(path, Ct));
    }

    [Theory]
    [InlineData("vscode", null)]
    [InlineData("my-agent_2.0", null)]
    [InlineData("", "Enter")]
    [InlineData("VS Code", "letters")]
    [InlineData("unknown", "letters")]
    public void Token_labels_follow_the_client_label_rules(string label, string? problem)
    {
        var result = ClientTokenLabels.Check(label);
        if (problem is null)
        {
            Assert.Null(result);
        }
        else
        {
            Assert.Contains(problem, result, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_label_longer_than_64_characters_is_refused() =>
        Assert.NotNull(ClientTokenLabels.Check(new string('a', 65)));
}
