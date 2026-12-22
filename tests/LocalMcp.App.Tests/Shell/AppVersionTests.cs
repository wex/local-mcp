using LocalMcp.App.Shell;

namespace LocalMcp.App.Tests.Shell;

public sealed class AppVersionTests
{
    [Theory]
    [InlineData("0.10.0", "0.9.0")]
    [InlineData("0.10.1", "0.10.0")]
    [InlineData("1.0.0", "0.99.99")]
    [InlineData("0.10.0", "0.10.0-beta.1")]
    [InlineData("0.10.0-beta.2", "0.10.0-beta.1")]
    [InlineData("0.10.0-beta.10", "0.10.0-beta.9")]
    [InlineData("0.10.0-rc.1", "0.10.0-beta.9")]
    [InlineData("0.10.0-beta.1", "0.10.0-beta")]
    [InlineData("0.10.0-beta", "0.10.0-1")]
    [InlineData("v0.11.0", "0.10.0")]
    [InlineData("0.11.0+abc123", "0.10.0+def456")]
    [InlineData("0.10.1", "0.10")]
    public void A_newer_version_is_newer(string candidate, string current)
    {
        Assert.True(AppVersion.IsNewer(candidate, current));
        Assert.False(AppVersion.IsNewer(current, candidate));
    }

    [Theory]
    [InlineData("0.10.0", "0.10.0")]
    [InlineData("0.10.0+abc", "0.10.0+def")]
    [InlineData("0.10", "0.10.0")]
    [InlineData(null, "0.10.0")]
    [InlineData("", "0.10.0")]
    [InlineData("not a version", "0.10.0")]
    [InlineData("1.x.0", "0.10.0")]
    [InlineData("99.0.0", "development")]
    [InlineData("99.0.0", null)]
    [InlineData("-1.0.0", "0.10.0")]
    [InlineData("1.0.0-", "0.10.0")]
    public void The_same_version_or_one_that_cannot_be_read_is_not_newer(string? candidate, string? current)
    {
        Assert.False(AppVersion.IsNewer(candidate, current));
    }

    [Fact]
    public void This_build_has_a_version_without_the_commit_hash()
    {
        Assert.False(string.IsNullOrWhiteSpace(AppVersion.Current));
        Assert.DoesNotContain('+', AppVersion.Current);
        Assert.False(AppVersion.IsNewer(AppVersion.Current, AppVersion.Current));
    }
}
