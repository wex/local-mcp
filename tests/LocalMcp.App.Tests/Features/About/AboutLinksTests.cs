using LocalMcp.App.Features.About;

namespace LocalMcp.App.Tests.Features.About;

public sealed class AboutLinksTests
{
    [Theory]
    [InlineData("https://github.com/wex/local-mcp")]
    [InlineData("https://github.com/wex/local-mcp/releases")]
    [InlineData("https://github.com/wex")]
    [InlineData("https://github.com/Some-User42")]
    public void The_repository_releases_and_profiles_are_allowed(string url)
    {
        Assert.True(AboutLinks.IsAllowed(new Uri(url)));
    }

    [Theory]
    [InlineData("http://github.com/wex/local-mcp")]
    [InlineData("https://github.com/wex/local-mcp/issues")]
    [InlineData("https://github.com/wex/local-mcp/releases?q=1")]
    [InlineData("https://github.com/other/repo")]
    [InlineData("https://github.com.evil.example/wex")]
    [InlineData("https://evil.example/github.com/wex")]
    [InlineData("https://gist.github.com/wex")]
    [InlineData("https://github.com/wex/")]
    [InlineData("https://github.com/wex#readme")]
    [InlineData("https://github.com/wex?tab=stars")]
    [InlineData("https://github.com:444/wex")]
    [InlineData("https://github.com:443/wex")]
    [InlineData("https://me:pw@github.com/wex")]
    [InlineData("https://github.com/x/../wex")]
    [InlineData("https://github.com/%77ex")]
    [InlineData("https://github.com/")]
    [InlineData("https://github.com/-wex")]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("ms-settings:privacy")]
    [InlineData("javascript:alert(1)")]
    public void Anything_else_is_refused(string url)
    {
        Assert.False(AboutLinks.IsAllowed(new Uri(url, UriKind.RelativeOrAbsolute)));
    }

    [Fact]
    public void Null_and_relative_addresses_are_refused()
    {
        Assert.False(AboutLinks.IsAllowed(null));
        Assert.False(AboutLinks.IsAllowed(new Uri("/wex", UriKind.Relative)));
    }

    [Fact]
    public void The_shell_opener_refuses_other_sites_before_starting_anything()
    {
        Assert.Throws<ArgumentException>(() => new ShellLinkOpener().Open(new Uri("https://evil.example/")));
        Assert.Throws<ArgumentException>(() => new ShellLinkOpener().Open(new Uri("file:///C:/Windows/System32/calc.exe")));
    }
}
