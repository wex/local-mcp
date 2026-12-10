using LocalMcp.Core.Clients.OAuth;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.Core.Tests.Clients.OAuth;

public sealed class OAuthHelpersTests
{
    [Theory]
    [InlineData("https://chatgpt.com/connector_platform_oauth_redirect", "chatgpt.com")]
    [InlineData("https://chatgpt.com/connector/oauth/abc123", "chatgpt.com")]
    [InlineData("https://claude.ai/api/mcp/auth_callback", "claude.ai")]
    [InlineData("https://CLAUDE.AI/api/mcp/auth_callback", "claude.ai")]
    [InlineData("https://claude.com/api/mcp/auth_callback", "claude.com")]
    [InlineData("https://claude.ai:443/api/mcp/auth_callback?x=1", "claude.ai")]
    [InlineData("http://claude.ai/api/mcp/auth_callback", null)]
    [InlineData("https://claude.ai:8443/cb", null)]
    [InlineData("https://evil.claude.ai/cb", null)]
    [InlineData("https://claude.ai.evil.example/cb", null)]
    [InlineData("https://user@claude.ai/cb", null)]
    [InlineData("https://claude.ai/cb#frag", null)]
    [InlineData("https://claude.ai/cb#", null)]
    [InlineData("http://localhost:3118/callback", null)]
    [InlineData("https://127.0.0.1/cb", null)]
    [InlineData("https://claude.ai/cb\r\nSet-Cookie: x=1", null)]
    [InlineData("https://claude.ai/c b", null)]
    [InlineData("https://claude.ai/café", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("/relative", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Only_https_redirects_to_the_built_in_hosts_are_allowed(string? redirect, string? host)
    {
        Assert.Equal(host, OAuthRedirectHosts.Host(redirect));
        Assert.Equal(host is not null, OAuthRedirectHosts.IsAllowed(redirect));
    }

    [Fact]
    public void The_built_in_list_is_what_the_ui_shows() =>
        Assert.Equal(["chatgpt.com", "claude.ai", "claude.com"], OAuthRedirectHosts.BuiltIn);

    [Theory]
    [InlineData("https://teams.microsoft.com/api/platform/v1.0/oAuthRedirect", "teams.microsoft.com")]
    [InlineData("https://global.consent.azure-apim.net/redirect/my-connector-5f98284236d845b802", "global.consent.azure-apim.net")]
    [InlineData("https://LOGIN.example.com/cb", "login.example.com")]
    [InlineData("https://claude.ai/api/mcp/auth_callback", "claude.ai")]
    [InlineData("https://sub.login.example.com/cb", null)] // no subdomains
    [InlineData("http://login.example.com/cb", null)]
    [InlineData("https://login.example.com:8443/cb", null)]
    [InlineData("https://other.example.com/cb", null)]
    public void Extra_hosts_are_allowed_exactly_and_only_while_listed(string redirect, string? host)
    {
        string[] extra = ["teams.microsoft.com", "global.consent.azure-apim.net", "login.example.com"];
        Assert.Equal(host, OAuthRedirectHosts.Host(redirect, extra));
        Assert.Equal(host is not null, OAuthRedirectHosts.IsAllowed(redirect, extra));

        // Without the list only the built-in hosts count.
        Assert.Equal(host is not null && OAuthRedirectHosts.IsBuiltIn(host), OAuthRedirectHosts.IsAllowed(redirect));
    }

    [Theory]
    [InlineData("*.example.com", "https://a.example.com/cb")]
    [InlineData("localhost", "https://localhost/cb")]
    [InlineData("127.0.0.1", "https://127.0.0.1/cb")]
    [InlineData("LOGIN.EXAMPLE.COM", "https://login.example.com/cb")]
    public void A_malformed_extra_host_never_allows_anything(string extra, string redirect) =>
        Assert.False(OAuthRedirectHosts.IsAllowed(redirect, [extra]));

    [Fact]
    public void Describe_lists_the_built_in_hosts_then_the_extra_ones()
    {
        Assert.Equal("chatgpt.com, claude.ai, claude.com", OAuthRedirectHosts.Describe([]));
        Assert.Equal("chatgpt.com, claude.ai, claude.com, teams.microsoft.com, login.example.com", OAuthRedirectHosts.Describe(["teams.microsoft.com", "login.example.com"]));
    }

    [Fact]
    public void The_microsoft_choices_are_documented_valid_hosts_that_are_not_built_in()
    {
        Assert.Equal(["global.consent.azure-apim.net", "teams.microsoft.com"], OAuthRedirectHosts.MicrosoftChoices.Select(c => c.Host));
        foreach (var choice in OAuthRedirectHosts.MicrosoftChoices)
        {
            Assert.True(RemoteAccessOptions.IsRedirectHostName(choice.Host));
            Assert.False(OAuthRedirectHosts.IsBuiltIn(choice.Host));
            Assert.Equal("learn.microsoft.com", choice.Documentation.Host);
            Assert.StartsWith("https://" + choice.Host + "/", choice.RedirectUri, StringComparison.Ordinal);
            Assert.True(OAuthRedirectHosts.IsAllowed(choice.RedirectUri.Replace("<connector-id>", "c-1", StringComparison.Ordinal), [choice.Host]));
        }

        // Off by default: nothing in the defaults turns them on.
        Assert.Empty(new RemoteAccessOptions().ExtraRedirectHosts);
    }

    [Theory]
    [InlineData("https://mcp.example.test/mcp", "https://mcp.example.test/mcp")]
    [InlineData("https://MCP.Example.Test/mcp/", "https://mcp.example.test/mcp")]
    [InlineData("https://mcp.example.test:443/mcp", "https://mcp.example.test/mcp")]
    [InlineData("https://mcp.example.test:8443/mcp", "https://mcp.example.test:8443/mcp")]
    [InlineData("https://mcp.example.test", "https://mcp.example.test")]
    [InlineData("https://mcp.example.test/", "https://mcp.example.test")]
    [InlineData("https://mcp.example.test/mcp?x=1", null)]
    [InlineData("https://mcp.example.test/mcp#f", null)]
    [InlineData("https://u:p@mcp.example.test/mcp", null)]
    [InlineData("ftp://mcp.example.test/mcp", null)]
    [InlineData("mcp", null)]
    [InlineData("", null)]
    public void Resources_compare_in_canonical_form(string resource, string? canonical) =>
        Assert.Equal(canonical, OAuthResource.Canonical(resource));

    [Theory]
    [InlineData("ChatGPT", "ChatGPT")]
    [InlineData("  Claude \t  Desktop \n", "Claude Desktop")]
    [InlineData("Evil‮gnp.exe", "Evilgnp.exe")]
    [InlineData("zero​width", "zerowidth")]
    [InlineData("bell\u0007", "bell")]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void Client_names_are_cleaned(string? name, string? cleaned) =>
        Assert.Equal(cleaned, OAuthText.CleanName(name));

    [Fact]
    public void Client_names_are_cut_to_the_limit() =>
        Assert.Equal(OAuthText.MaxNameLength, OAuthText.CleanName(new string('a', 500))!.Length);

    [Fact]
    public void The_module_registers_the_grant_store_as_the_client_store()
    {
        var services = new ServiceCollection()
            .AddSingleton(AppPaths.ForTemp())
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IClientPolicyStore>(new InMemoryClientPolicyStore());
        new OAuthStoreModule().Register(services);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
        Assert.Same(provider.GetRequiredService<OAuthGrantStore>(), provider.GetRequiredService<IOAuthClientStore>());
    }
}
