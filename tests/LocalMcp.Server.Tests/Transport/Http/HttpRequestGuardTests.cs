using LocalMcp.Core.Contracts;
using LocalMcp.Server.Transport.Http;
using Microsoft.AspNetCore.Http;

namespace LocalMcp.Server.Tests.Transport.Http;

public sealed class HttpRequestGuardTests
{
    [Theory]
    [InlineData("127.0.0.1:47821", true)]
    [InlineData("[::1]:47821", true)]
    [InlineData("localhost:47821", true)]
    [InlineData("LOCALHOST:47821", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("127.0.0.1:47822", false)]
    [InlineData("127.0.0.2:47821", false)]
    [InlineData("localhost.evil.example:47821", false)]
    [InlineData("evil.example:47821", false)]
    [InlineData("0.0.0.0:47821", false)]
    [InlineData("", false)]
    public void Host_must_name_a_loopback_address_and_the_port(string host, bool allowed) =>
        Assert.Equal(allowed, HttpRequestGuard.IsAllowedHost(new HostString(host), 47821));

    [Theory]
    [InlineData(null, true)]
    [InlineData("http://localhost:6274", true)]
    [InlineData("http://127.0.0.1:3000", true)]
    [InlineData("https://127.0.0.1", true)]
    [InlineData("http://[::1]:3000", true)]
    [InlineData("http://127.5.6.7:3000", true)]
    [InlineData("null", false)]
    [InlineData("", false)]
    [InlineData("https://evil.example", false)]
    [InlineData("http://localhost.evil.example", false)]
    [InlineData("http://127.0.0.1.nip.io", false)]
    [InlineData("file://", false)]
    [InlineData("chrome-extension://abc", false)]
    [InlineData("http://user@localhost:3000", false)]
    public void Origin_must_be_absent_or_loopback(string? origin, bool allowed) =>
        Assert.Equal(allowed, HttpRequestGuard.IsAllowedOrigin(origin));

    [Theory]
    [InlineData("Bearer abc", "abc")]
    [InlineData("bearer abc", "abc")]
    [InlineData("Bearer  abc ", "abc")]
    [InlineData("Bearer ", null)]
    [InlineData("Basic YWJj", null)]
    [InlineData("abc", null)]
    [InlineData(null, null)]
    public void Reads_only_bearer_tokens(string? header, string? token) =>
        Assert.Equal(token, HttpRequestGuard.ReadBearer(header));

    [Fact]
    public void The_principal_carries_the_token_id_and_label_but_never_the_value()
    {
        var token = new ClientToken(Guid.NewGuid(), "vscode", DateTimeOffset.UnixEpoch, null);

        var user = HttpRequestGuard.Principal(token);

        Assert.True(user.Identity!.IsAuthenticated);
        Assert.Equal("vscode", HttpRequestGuard.Label(user));
        Assert.Equal(token.Id, HttpRequestGuard.TokenId(user));
        Assert.Null(HttpRequestGuard.Label(new System.Security.Claims.ClaimsPrincipal()));
    }
}
