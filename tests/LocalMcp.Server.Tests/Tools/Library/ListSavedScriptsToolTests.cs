using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Library;

public sealed class ListSavedScriptsToolTests
{
    [Fact]
    public async Task Lists_list_saved_scripts_as_read_only_without_arguments()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var client = await server.ConnectAsync("x", ct);

        var tool = (await client.ListToolsAsync(cancellationToken: ct)).Single(t => t.Name == "list_saved_scripts");

        var schema = tool.ProtocolTool.InputSchema;
        if (schema.TryGetProperty("properties", out var properties))
        {
            Assert.Empty(properties.EnumerateObject());
        }

        var annotations = tool.ProtocolTool.Annotations!;
        Assert.True(annotations.ReadOnlyHint);
        Assert.False(annotations.DestructiveHint);
        Assert.True(annotations.IdempotentHint);
        Assert.False(annotations.OpenWorldHint);
        foreach (var phrase in new[] { "run_saved_script", "args", "allow_writes_without_asking", "source", "only the user" })
        {
            Assert.Contains(phrase, tool.Description, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Shows_only_enabled_scripts_with_parameters_flag_and_source()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        await server.Library.SaveAsync(
            new SavedScript
            {
                Name = "monthly-sales",
                Description = "Sales per month. Returns [{month, total}].",
                Source = "output(db.query(args[0]))",
                Parameters = [new ScriptParameter("from", "First day."), new ScriptParameter("limit", "Most rows.", Required: false)],
                AllowWritesWithoutAsking = true,
            },
            ct);
        await server.Library.SaveAsync(new SavedScript { Name = "hidden", Source = "output(1)", EnabledForAgents = false }, ct);
        await server.Library.SaveAsync(new SavedScript { Name = "Archive", Source = "output(2)" }, ct);
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("list_saved_scripts", cancellationToken: ct));

        Assert.Equal(
            """
            {"scripts":[{"name":"Archive","language":"javascript","description":"","parameters":[],"allow_writes_without_asking":false,"run_without_asking":false,"source":"output(2)"},{"name":"monthly-sales","language":"javascript","description":"Sales per month. Returns [{month, total}].","parameters":[{"name":"from","description":"First day.","required":true},{"name":"limit","description":"Most rows.","required":false}],"allow_writes_without_asking":true,"run_without_asking":false,"source":"output(db.query(args[0]))"}]}
            """,
            json.GetRawText());
        var entry = server.Activity.Entries.Single();
        Assert.Equal("list_saved_scripts", entry.Tool);
        Assert.Null(entry.Error);
    }

    [Fact]
    public async Task An_empty_library_is_an_empty_list()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("list_saved_scripts", cancellationToken: ct));

        Assert.Equal("""{"scripts":[]}""", json.GetRawText());
    }

    [Fact]
    public async Task A_library_that_cannot_be_read_is_an_error_result()
    {
        var ct = TestContext.Current.CancellationToken;
        var broken = new BrokenScriptLibrary();
        await using var server = await TestServer.StartAsync(configure: s => s.AddSingleton<IScriptLibrary>(broken));
        var client = await server.ConnectAsync("x", ct);

        var message = Error(await client.CallToolAsync("list_saved_scripts", cancellationToken: ct), "INTERNAL");

        Assert.Equal(BrokenScriptLibrary.Message, message);
        Assert.Equal(ErrorCode.Internal, server.Activity.Entries.Single().Error);
    }

    [Fact]
    public async Task While_paused_it_fails_with_PAUSED()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var client = await server.ConnectAsync("x", ct);
        server.Pause.Pause();

        Error(await client.CallToolAsync("list_saved_scripts", cancellationToken: ct), "PAUSED");
    }
}
