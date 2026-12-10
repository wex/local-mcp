using LocalMcp.App.Features.Approval;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Tests.Features.Approval;

public sealed class ApprovalOriginTests
{
    private static ApprovalPromptViewModel Prompt(ClientOrigin origin) =>
        new(new ApprovalRequest("claude-ai", "s1", "db_exec", "shop", "DELETE FROM t", "[]", origin), DateTimeOffset.UnixEpoch);

    [Fact]
    public void A_remote_request_is_marked_as_a_remote_client()
    {
        var prompt = Prompt(ClientOrigin.Remote);

        Assert.True(prompt.IsRemote);
        Assert.Contains("remote client", prompt.Title, StringComparison.Ordinal);
        Assert.Contains("remote client", prompt.WindowTitle, StringComparison.Ordinal);
        Assert.StartsWith("Remote client", prompt.OriginText, StringComparison.Ordinal);
        Assert.Contains("vendor's cloud", ApprovalPromptViewModel.RemoteNotice, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ClientOrigin.Pipe, "Bridge (this computer)")]
    [InlineData(ClientOrigin.Http, "Local HTTP")]
    public void A_local_request_is_not(ClientOrigin origin, string expected)
    {
        var prompt = Prompt(origin);

        Assert.False(prompt.IsRemote);
        Assert.Equal("Allow a write to 'shop'?", prompt.Title);
        Assert.Equal("local-mcp: approve a write", prompt.WindowTitle);
        Assert.Equal(expected, prompt.OriginText);
    }
}
