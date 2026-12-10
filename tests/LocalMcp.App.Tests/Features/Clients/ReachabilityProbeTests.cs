using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using LocalMcp.App.Features.Clients;

namespace LocalMcp.App.Tests.Features.Clients;

public sealed class ReachabilityProbeTests
{
    private static readonly Uri PublicUrl = new("https://abc123-47822.euw.devtunnels.ms");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(ReachabilityResult Result, HttpRequestMessage? Request)> ProbeAsync(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer, TimeSpan? timeout = null)
    {
        var handler = new StubHandler(answer);
        using var probe = new HttpReachabilityProbe(handler, timeout ?? TimeSpan.FromSeconds(5));
        var result = await probe.CheckAsync(PublicUrl, Ct);
        return (result, handler.Request);
    }

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Answer(HttpStatusCode status, Action<HttpResponseMessage>? configure = null) =>
        (_, _) =>
        {
            var response = new HttpResponseMessage(status);
            configure?.Invoke(response);
            return Task.FromResult(response);
        };

    [Fact]
    public async Task The_probe_asks_ngrok_to_skip_its_browser_warning_page()
    {
        var (_, request) = await ProbeAsync(Answer(HttpStatusCode.Unauthorized, r => r.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Bearer"))));

        Assert.NotNull(request);
        Assert.True(request.Headers.TryGetValues("ngrok-skip-browser-warning", out var values));
        Assert.Equal(["1"], values);
    }

    [Fact]
    public async Task The_outcome_is_described_in_finnish_under_a_finnish_ui()
    {
        using var _ = LocalMcp.App.Tests.Shell.UiCulture.Use("fi-FI");
        var (reached, _) = await ProbeAsync(Answer(HttpStatusCode.Unauthorized, r => r.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Bearer"))));
        var (gateway, _) = await ProbeAsync(Answer(HttpStatusCode.BadGateway));

        Assert.Equal("local-mcp tavoitettiin tunnelin kautta. Se pyytää tunnusta, kuten pitääkin.", reached.Message);
        Assert.StartsWith("Tunneli vastasi HTTP 502", gateway.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_bearer_challenge_means_the_app_was_reached_and_no_token_is_sent()
    {
        var (result, request) = await ProbeAsync(Answer(HttpStatusCode.Unauthorized, r => r.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Bearer"))));

        Assert.Equal(ReachabilityOutcome.ReachedApp, result.Outcome);
        Assert.DoesNotContain("OAuth", result.Message, StringComparison.Ordinal);
        Assert.NotNull(request);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(new Uri("https://abc123-47822.euw.devtunnels.ms/mcp"), request.RequestUri);
        Assert.Null(request.Headers.Authorization);
        Assert.False(request.Headers.Contains("X-Api-Key"));
    }

    [Fact]
    public async Task A_challenge_with_resource_metadata_mentions_OAuth()
    {
        var (result, _) = await ProbeAsync(Answer(HttpStatusCode.Unauthorized, r => r.Headers.WwwAuthenticate.Add(
            new AuthenticationHeaderValue("Bearer", "resource_metadata=\"https://abc/.well-known/oauth-protected-resource/mcp\""))));

        Assert.Equal(ReachabilityOutcome.ReachedApp, result.Outcome);
        Assert.Contains("OAuth", result.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway, "could not reach the app")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "could not reach the app")]
    [InlineData((HttpStatusCode)530, "could not reach the app")]
    [InlineData(HttpStatusCode.Forbidden, "host rewrites")]
    [InlineData(HttpStatusCode.NotFound, "not local-mcp")]
    [InlineData(HttpStatusCode.OK, "not local-mcp")]
    [InlineData(HttpStatusCode.Unauthorized, "not local-mcp")]
    public async Task Other_answers_mean_something_else_was_reached(HttpStatusCode status, string expected)
    {
        var (result, _) = await ProbeAsync(Answer(status));

        Assert.Equal(ReachabilityOutcome.ReachedOther, result.Outcome);
        Assert.Contains(expected, result.Message, StringComparison.Ordinal);
        Assert.Contains(((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture), result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_redirect_is_not_followed_and_points_at_the_tunnel_sign_in()
    {
        var (result, _) = await ProbeAsync(Answer(HttpStatusCode.Redirect, r => r.Headers.Location = new Uri("https://login.microsoftonline.com/x")));

        Assert.Equal(ReachabilityOutcome.ReachedOther, result.Outcome);
        Assert.Contains("login.microsoftonline.com", result.Message, StringComparison.Ordinal);
        Assert.Contains("anonymous", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_name_that_does_not_resolve_is_not_reached()
    {
        var (result, _) = await ProbeAsync((_, _) => throw new HttpRequestException(HttpRequestError.NameResolutionError, "No such host is known."));

        Assert.Equal(ReachabilityOutcome.NotReached, result.Outcome);
        Assert.Contains("does not resolve", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_answer_within_the_timeout_is_not_reached()
    {
        var (result, _) = await ProbeAsync(
            async (_, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return new HttpResponseMessage(HttpStatusCode.OK);
            },
            TimeSpan.FromMilliseconds(100));

        Assert.Equal(ReachabilityOutcome.NotReached, result.Outcome);
        Assert.Contains("No answer", result.Message, StringComparison.Ordinal);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            return answer(request, cancellationToken);
        }
    }
}
