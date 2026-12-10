using System.Net;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using Microsoft.Extensions.DependencyInjection;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Transport.Http;

/// <summary>
/// The local HTTP port refuses what belongs on the remote listener (decision 0001, 4.3): remote
/// client tokens, and any request that came through a tunnel or reverse proxy.
/// </summary>
public sealed class LocalPortHardeningTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_remote_token_is_refused_on_the_local_port()
    {
        await using var http = await HttpTestServer.StartAsync();
        var remote = await http.Tokens.CreateAsync("claude-ai", ClientTokenKind.Remote, Ct);
        using var raw = new HttpClient();

        using var response = await raw.SendAsync(HttpTestServer.InitializeRequest(http.Endpoint, remote.Value), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync(Ct));
        await Assert.ThrowsAnyAsync<Exception>(() => http.ConnectAsync(remote.Value, Ct));
        Assert.Empty(http.Server.Services.GetRequiredService<SessionRegistry>().Current);
    }

    [Theory]
    [InlineData("X-Forwarded-For", "203.0.113.7")]
    [InlineData("X-Forwarded-Host", "abc-47821.euw.devtunnels.ms")]
    [InlineData("X-Forwarded-Proto", "https")]
    [InlineData("x-forwarded-for", "203.0.113.7")]
    [InlineData("Forwarded", "for=203.0.113.7;proto=https")]
    [InlineData("CF-Connecting-IP", "203.0.113.7")]
    [InlineData("X-Tunnel-Authorization", "tunnel abc")]
    [InlineData("Tailscale-Funnel-Request", "?1")]
    [InlineData("ngrok-skip-browser-warning", "1")]
    [InlineData("X-Real-IP", "203.0.113.7")]
    public async Task A_request_with_a_tunnel_or_forwarding_header_is_403_even_with_a_valid_token(string header, string value)
    {
        await using var http = await HttpTestServer.StartAsync();
        var token = await http.CreateTokenAsync("vscode");
        using var raw = new HttpClient();
        var request = HttpTestServer.InitializeRequest(http.Endpoint, token);
        request.Headers.TryAddWithoutValidation(header, value);

        using var response = await raw.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal(0, http.Tokens.VerifyCalls);
    }

    [Fact]
    public async Task A_local_token_without_forwarding_headers_still_works()
    {
        await using var http = await HttpTestServer.StartAsync();
        var token = await http.CreateTokenAsync("vscode");

        var client = await http.ConnectAsync(token, Ct);

        Success(await client.CallToolAsync("list_profiles", cancellationToken: Ct));
        var session = Assert.Single(http.Server.Services.GetRequiredService<SessionRegistry>().Current);
        Assert.Equal(ClientOrigin.Http, session.Origin);
    }
}
