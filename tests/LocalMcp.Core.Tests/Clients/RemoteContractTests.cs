using LocalMcp.Core.Clients;
using LocalMcp.Core.Contracts;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.Core.Tests.Clients;

public sealed class RemoteContractTests
{
    [Fact]
    public void Remote_access_is_off_by_default_on_its_own_port()
    {
        var options = new RemoteAccessOptions();

        Assert.False(options.Enabled);
        Assert.Equal(47822, options.Port);
        Assert.NotEqual(HttpTransportOptions.DefaultPort, options.Port);
        Assert.Empty(options.Check());
    }

    [Theory]
    [InlineData("http://tunnel.example.com")]
    [InlineData("https://tunnel.example.com/mcp")]
    [InlineData("https://tunnel.example.com/?a=1")]
    [InlineData("https://user:pw@tunnel.example.com")]
    [InlineData("tunnel.example.com")]
    public void The_public_url_must_be_a_bare_https_origin(string url)
    {
        Assert.NotEmpty(new RemoteAccessOptions { PublicBaseUrl = url }.Check());
    }

    [Fact]
    public void Remote_access_cannot_be_enabled_without_a_public_url()
    {
        Assert.NotEmpty(new RemoteAccessOptions { Enabled = true }.Check());
        Assert.Empty(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = "https://abc-47822.euw.devtunnels.ms" }.Check());
    }

    [Fact]
    public void The_default_remote_policy_allows_nothing()
    {
        var policy = ClientPolicy.RemoteDefault;

        Assert.Empty(policy.AllowedProfiles);
        Assert.False(policy.AllowWrites);
        Assert.False(policy.ReadSharedFolders);
        Assert.Equal(TimeSpan.FromSeconds(25), policy.Timeout);
        Assert.False(policy.AllowsProfile("local"));
        Assert.True((policy with { AllowedProfiles = ["Sales"] }).AllowsProfile("sales"));
    }

    [Fact]
    public void Tokens_written_before_wave_5_are_local()
    {
        Assert.Equal(ClientTokenKind.Local, new ClientToken(Guid.NewGuid(), "x", DateTimeOffset.UnixEpoch, null).Kind);
    }

    [Fact]
    public void The_new_error_code_has_a_wire_name()
    {
        Assert.Equal("NOT_ALLOWED_FOR_CLIENT", ErrorCode.NotAllowedForClient.ToWire());
    }

    [Fact]
    public void The_pairing_window_closes_by_itself_and_is_capped()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-10T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        using var window = new PairingWindow(time);
        var changes = 0;
        window.Changed += (_, _) => changes++;

        Assert.False(window.IsOpen);
        window.Open(TimeSpan.FromHours(1));
        Assert.True(window.IsOpen);
        Assert.Equal(time.GetUtcNow() + IPairingWindow.DefaultDuration, window.ClosesAt);

        time.Advance(IPairingWindow.DefaultDuration);
        Assert.False(window.IsOpen);
        Assert.Null(window.ClosesAt);
        Assert.Equal(2, changes);

        window.Open(TimeSpan.FromMinutes(1));
        window.Close();
        window.Close();
        Assert.False(window.IsOpen);
        Assert.Equal(4, changes);
        Assert.Throws<ArgumentOutOfRangeException>(() => window.Open(TimeSpan.Zero));
    }
}
