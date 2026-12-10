using LocalMcp.App.Features.Approval;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Tests.Features.Approval;

/// <summary>The approval prompt in Finnish (PLAN 7d). The statement and names stay as they are.</summary>
public sealed class ApprovalFinnishTests
{
    private static ApprovalPromptViewModel Prompt(ClientOrigin origin) =>
        new(new ApprovalRequest("claude-ai", "s1", "db_exec", "shop", "DELETE FROM t", "[]", origin), DateTimeOffset.UnixEpoch);

    [Fact]
    public void A_local_request_is_asked_in_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");
        var prompt = Prompt(ClientOrigin.Pipe);

        Assert.Equal("Hyväksytäänkö kirjoitus profiiliin ”shop”?", prompt.Title);
        Assert.Equal("local-mcp: hyväksy kirjoitus", prompt.WindowTitle);
        Assert.Equal("Silta (tämä tietokone)", prompt.OriginText);
        Assert.Equal("DELETE FROM t", prompt.Statement);
        Assert.Equal("db_exec", prompt.Tool);
    }

    [Fact]
    public void A_remote_request_is_marked_in_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");
        var prompt = Prompt(ClientOrigin.Remote);

        Assert.Equal("Hyväksytäänkö etäasiakkaan kirjoitus profiiliin ”shop”?", prompt.Title);
        Assert.Equal("local-mcp: hyväksy etäasiakkaan kirjoitus", prompt.WindowTitle);
        Assert.StartsWith("Etäasiakas", prompt.OriginText, StringComparison.Ordinal);
        Assert.StartsWith("Tämä pyyntö tulee etäasiakkaalta", ApprovalPromptViewModel.RemoteNotice, StringComparison.Ordinal);
    }
}
