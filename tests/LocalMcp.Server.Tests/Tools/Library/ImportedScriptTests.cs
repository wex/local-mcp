using LocalMcp.Core.Contracts;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Library;

/// <summary>
/// WP 6B and 7C: a script imported from a project package arrives unreviewed, disabled for agents
/// and without pre-approval, so agents can neither see nor run it until the user reviews and enables it.
/// </summary>
public sealed class ImportedScriptTests
{
    [Fact]
    public async Task An_imported_script_is_unknown_to_agents_until_the_user_enables_it()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();

        // As ProjectPackageService.ImportAsync saves it.
        var imported = new SavedScript { Name = "from_package", Source = "output(1)", EnabledForAgents = false, AllowWritesWithoutAsking = false, NeedsReview = true };
        await server.Library.SaveAsync(imported, ct);
        var client = await server.ConnectAsync("x", ct);

        var listed = Success(await client.CallToolAsync("list_saved_scripts", cancellationToken: ct));
        Assert.Equal(0, listed.GetProperty("scripts").GetArrayLength());
        var refused = Error(await client.CallToolAsync("run_saved_script", Args(("name", "from_package")), cancellationToken: ct), "USAGE");
        var missing = Error(await client.CallToolAsync("run_saved_script", Args(("name", "nosuch")), cancellationToken: ct), "USAGE");
        Assert.Equal(missing.Replace("nosuch", "from_package", StringComparison.Ordinal), refused);
        Assert.Empty(server.Scripts.Requests);

        // The user approves and enables it on the Scripts page.
        await server.Library.SaveAsync(imported with { EnabledForAgents = true, NeedsReview = false }, ct);
        listed = Success(await client.CallToolAsync("list_saved_scripts", cancellationToken: ct));
        Assert.Equal("from_package", listed.GetProperty("scripts")[0].GetProperty("name").GetString());
    }
}
