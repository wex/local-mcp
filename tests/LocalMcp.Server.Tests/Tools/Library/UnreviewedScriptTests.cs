using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Tests.Policy;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Library;

/// <summary>
/// WP 7C: a saved script that needs review is never listed or run for any agent, whatever
/// <see cref="SavedScript.EnabledForAgents"/> says. The test library does not enforce the
/// store's rule, so it can hold both flags, as a hand-edited <c>scripts.json</c> can.
/// </summary>
public sealed class UnreviewedScriptTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SavedScript Unreviewed(string name, bool enabled) => new()
    {
        Name = name,
        Description = "From a package.",
        Source = "output(1)",
        EnabledForAgents = enabled,
        NeedsReview = true,
    };

    private static List<string> Names(JsonElement list) =>
        list.GetProperty("scripts").EnumerateArray().Select(s => s.GetProperty("name").GetString()!).ToList();

    [Fact]
    public async Task An_unreviewed_script_is_unknown_to_agents_even_when_enabled()
    {
        await using var server = await TestServer.StartAsync();
        server.Scripts.OnRun = (_, _, _) => Task.FromResult(new ScriptResult(null, string.Empty, false, 1));
        await server.Library.SaveAsync(Unreviewed("hand_edited", enabled: true), Ct);
        await server.Library.SaveAsync(Unreviewed("imported", enabled: false), Ct);
        await server.Library.SaveAsync(new SavedScript { Name = "reviewed", Source = "output(2)" }, Ct);
        var client = await server.ConnectAsync("x", Ct);

        Assert.Equal(["reviewed"], Names(Success(await client.CallToolAsync("list_saved_scripts", cancellationToken: Ct))));

        var missing = Error(await client.CallToolAsync("run_saved_script", Args(("name", "nosuch")), cancellationToken: Ct), "USAGE");
        foreach (var name in new[] { "hand_edited", "imported", "HAND_EDITED" })
        {
            var refused = Error(await client.CallToolAsync("run_saved_script", Args(("name", name)), cancellationToken: Ct), "USAGE");
            Assert.Equal(missing.Replace("nosuch", name, StringComparison.Ordinal), refused);
        }

        Assert.Empty(server.Scripts.Requests);

        // Like a missing script, the entry records only the name asked for, never the source.
        var entries = server.Activity.Entries.Where(e => e.Tool == "run_saved_script").ToList();
        Assert.Equal(4, entries.Count);
        Assert.All(entries, e => Assert.Null(e.Statement));
        Assert.Equal("""{"name":"hand_edited"}""", entries[1].ArgumentsJson);
    }

    [Fact]
    public async Task After_review_the_script_is_listed_and_runs()
    {
        await using var server = await TestServer.StartAsync();
        server.Scripts.OnRun = (_, _, _) => Task.FromResult(new ScriptResult(null, string.Empty, false, 1));
        var imported = Unreviewed("imported", enabled: false);
        await server.Library.SaveAsync(imported, Ct);
        var client = await server.ConnectAsync("x", Ct);
        Assert.Empty(Names(Success(await client.CallToolAsync("list_saved_scripts", cancellationToken: Ct))));

        // "Approve and enable" on the Scripts page.
        await server.Library.SaveAsync(imported with { NeedsReview = false, EnabledForAgents = true }, Ct);

        Assert.Equal(["imported"], Names(Success(await client.CallToolAsync("list_saved_scripts", cancellationToken: Ct))));
        Success(await client.CallToolAsync("run_saved_script", Args(("name", "imported")), cancellationToken: Ct));
        Assert.Single(server.Scripts.Requests);
    }

    [Fact]
    public async Task A_remote_session_does_not_see_or_run_an_unreviewed_script_either()
    {
        await using var harness = await PolicyHarness.StartAsync();
        harness.Server.Scripts.OnRun = (_, _, _) => Task.FromResult(new ScriptResult(null, string.Empty, false, 1));
        await harness.Server.Library.SaveAsync(Unreviewed("hand_edited", enabled: true), Ct);
        await harness.Server.Library.SaveAsync(new SavedScript { Name = "generic", Source = "output(1)" }, Ct);
        await harness.SetPolicyAsync(new ClientPolicy());
        var remote = await harness.RemoteAsync(Ct);

        Assert.Equal(["generic"], Names(Success(await remote.Client.CallToolAsync("list_saved_scripts", cancellationToken: Ct))));
        var refused = Error(await remote.Client.CallToolAsync("run_saved_script", Args(("name", "hand_edited")), cancellationToken: Ct), "USAGE");
        var missing = Error(await remote.Client.CallToolAsync("run_saved_script", Args(("name", "nosuch")), cancellationToken: Ct), "USAGE");
        Assert.Equal(missing.Replace("nosuch", "hand_edited", StringComparison.Ordinal), refused);
        Assert.Empty(harness.Server.Scripts.Requests);
    }
}
