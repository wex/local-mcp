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

    [Fact]
    public void Lockout_defaults_are_the_old_fixed_values_and_valid()
    {
        var options = new RemoteAccessOptions();

        Assert.Equal(10, options.MaxFailedAuth);
        Assert.Equal(TimeSpan.FromMinutes(1), options.FailedAuthWindow);
        Assert.Equal(TimeSpan.FromMinutes(5), options.LockDuration);
        Assert.Empty(options.ExtraRedirectHosts);
        Assert.Empty(options.Check());
    }

    [Fact]
    public void Lockout_values_out_of_range_are_refused()
    {
        Assert.Single(new RemoteAccessOptions { MaxFailedAuth = 2 }.Check());
        Assert.Single(new RemoteAccessOptions { MaxFailedAuth = 1001 }.Check());
        Assert.Single(new RemoteAccessOptions { FailedAuthWindow = TimeSpan.FromSeconds(9) }.Check());
        Assert.Single(new RemoteAccessOptions { FailedAuthWindow = TimeSpan.FromHours(2) }.Check());
        Assert.Single(new RemoteAccessOptions { LockDuration = TimeSpan.FromSeconds(30) }.Check());
        Assert.Single(new RemoteAccessOptions { LockDuration = TimeSpan.FromHours(25) }.Check());
    }

    [Theory]
    [InlineData("global.consent.azure-apim.net")]
    [InlineData("teams.microsoft.com")]
    [InlineData("login.example-1.fi")]
    public void Extra_redirect_hosts_accept_plain_host_names(string host)
    {
        Assert.True(RemoteAccessOptions.IsRedirectHostName(host));
        Assert.Empty(new RemoteAccessOptions { ExtraRedirectHosts = [host] }.Check());
    }

    [Theory]
    [InlineData("")]
    [InlineData("localhost")]
    [InlineData("app.localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("[::1]")]
    [InlineData("*.example.com")]
    [InlineData("https://example.com")]
    [InlineData("example.com:443")]
    [InlineData("example.com/path")]
    [InlineData("Example.com")]
    [InlineData("example.com.")]
    [InlineData("-bad.example.com")]
    [InlineData("intranet")]
    public void Extra_redirect_hosts_refuse_anything_but_a_host_name(string host)
    {
        Assert.False(RemoteAccessOptions.IsRedirectHostName(host));
        Assert.NotEmpty(new RemoteAccessOptions { ExtraRedirectHosts = [host] }.Check());
    }

    [Fact]
    public void Extra_redirect_hosts_are_capped_and_unique()
    {
        Assert.NotEmpty(new RemoteAccessOptions { ExtraRedirectHosts = ["a.example.com", "a.example.com"] }.Check());
        var many = Enumerable.Range(0, 21).Select(i => $"h{i}.example.com").ToArray();
        Assert.NotEmpty(new RemoteAccessOptions { ExtraRedirectHosts = many }.Check());
    }

    [Fact]
    public void The_pending_approval_code_has_a_wire_name()
    {
        Assert.Equal("APPROVAL_PENDING", ErrorCode.ApprovalPending.ToWire());
    }
}
