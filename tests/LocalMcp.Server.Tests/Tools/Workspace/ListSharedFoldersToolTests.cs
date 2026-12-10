using System.Text.Json;
using LocalMcp.Core.Contracts;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Workspace;

public sealed class ListSharedFoldersToolTests
{
    private static readonly SharedFolder Reports = new()
    {
        Name = "reports",
        Path = @"C:\Users\someone\Documents\Secret Quarterly Reports",
        Access = FolderAccess.ReadOnly,
    };

    private static readonly SharedFolder Exports = new()
    {
        Name = "Exports",
        Path = @"\\fileserver\share\agent-exports",
        Access = FolderAccess.ReadWrite,
    };

    [Fact]
    public async Task Lists_name_and_access_of_each_folder_and_how_to_write_paths()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        await server.Folders.SaveAsync(Reports, ct);
        await server.Folders.SaveAsync(Exports, ct);
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("list_shared_folders", cancellationToken: ct));

        Assert.Equal(
            """[{"name":"Exports","access":"read_write"},{"name":"reports","access":"read_only"}]""",
            json.GetProperty("folders").GetRawText());
        Assert.Equal("<folder name>/<relative path>", json.GetProperty("path_format").GetString());
        var note = json.GetProperty("note").GetString();
        Assert.Contains("Exports/data.csv", note, StringComparison.Ordinal);
        Assert.Contains("read_write", note, StringComparison.Ordinal);
        Assert.Equal(["folders", "note", "path_format"], json.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Never_returns_absolute_paths_or_ids()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        await server.Folders.SaveAsync(Reports, ct);
        await server.Folders.SaveAsync(Exports, ct);
        var client = await server.ConnectAsync("x", ct);

        var result = await client.CallToolAsync("list_shared_folders", cancellationToken: ct);
        var everything = JsonSerializer.Serialize(result);

        string[] forbidden =
        [
            "someone", "Documents", "Secret Quarterly", @"C:\\", "C:/", "fileserver", "agent-exports", @"\\\\",
            Reports.Id.ToString(), Exports.Id.ToString(),
        ];
        foreach (var text in forbidden)
        {
            Assert.DoesNotContain(text, everything, StringComparison.OrdinalIgnoreCase);
        }

        foreach (var folder in Success(result).GetProperty("folders").EnumerateArray())
        {
            Assert.Equal(["access", "name"], folder.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public async Task No_folders_gives_an_empty_list_and_says_how_to_add_one()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("list_shared_folders", cancellationToken: ct));

        Assert.Empty(json.GetProperty("folders").EnumerateArray());
        Assert.Contains("local-mcp app", json.GetProperty("note").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Activity_entry_records_the_folder_count()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        await server.Folders.SaveAsync(Reports, ct);
        await server.Folders.SaveAsync(Exports, ct);
        var client = await server.ConnectAsync("claude-code", ct);

        Success(await client.CallToolAsync("list_shared_folders", cancellationToken: ct));

        var entry = Assert.Single(server.Activity.Entries);
        Assert.Equal("list_shared_folders", entry.Tool);
        Assert.Equal("claude-code", entry.Client);
        Assert.Equal(2, entry.RowCount);
        Assert.Null(entry.Profile);
        Assert.Null(entry.Statement);
        Assert.Null(entry.ParametersJson);
        Assert.Null(entry.ArgumentsJson);
        Assert.Null(entry.Error);
    }
}
