using System.Text.Json;
using LocalMcp.Core.Contracts;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Workspace;

public sealed class ListSharedFilesToolTests
{
    [Fact]
    public async Task Lists_entries_with_type_size_and_time_but_no_absolute_paths()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await WorkspaceHarness.StartAsync();
        Directory.CreateDirectory(Path.Combine(harness.Folder.Path, "2026"));
        var client = await harness.ConnectAsync(ct);

        var result = await client.CallToolAsync("list_shared_files", Args(("path", "data")), cancellationToken: ct);
        var json = Success(result);

        Assert.Equal("data", json.GetProperty("path").GetString());
        var entries = json.GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal(["2026", "in.csv"], entries.Select(e => e.GetProperty("name").GetString()));
        Assert.Equal("folder", entries[0].GetProperty("type").GetString());
        Assert.True(!entries[0].TryGetProperty("size", out var size) || size.ValueKind == JsonValueKind.Null);
        Assert.Equal("file", entries[1].GetProperty("type").GetString());
        Assert.True(entries[1].GetProperty("size").GetInt64() > 0);
        Assert.False(json.GetProperty("truncated").GetBoolean());
        Assert.DoesNotContain(harness.Folder.Path.Replace("\\", "\\\\", StringComparison.Ordinal), JsonSerializer.Serialize(result), StringComparison.OrdinalIgnoreCase);

        var entry = Assert.Single(harness.Server.Activity.Entries, e => e.Tool == "list_shared_files");
        Assert.Null(entry.Statement);
        Assert.Equal("""{"path":"data"}""", entry.ArgumentsJson);
        Assert.Equal(2, entry.RowCount);
    }

    [Fact]
    public async Task Max_entries_truncates()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await WorkspaceHarness.StartAsync();
        harness.Folder.File("z.csv");
        var client = await harness.ConnectAsync(ct);

        var json = Success(await client.CallToolAsync("list_shared_files", Args(("path", "data"), ("max_entries", 1)), cancellationToken: ct));

        Assert.Single(json.GetProperty("entries").EnumerateArray());
        Assert.True(json.GetProperty("truncated").GetBoolean());
        var entry = Assert.Single(harness.Server.Activity.Entries, e => e.Tool == "list_shared_files");
        Assert.Equal("""{"path":"data","max_entries":1}""", entry.ArgumentsJson);
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("data/missing")]
    public async Task Unknown_folders_are_USAGE(string path)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await WorkspaceHarness.StartAsync();
        var client = await harness.ConnectAsync(ct);

        Error(await client.CallToolAsync("list_shared_files", Args(("path", path)), cancellationToken: ct), "USAGE");
    }

    [Fact]
    public async Task Non_positive_max_entries_is_USAGE()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await WorkspaceHarness.StartAsync();
        var client = await harness.ConnectAsync(ct);

        Error(await client.CallToolAsync("list_shared_files", Args(("path", "data"), ("max_entries", 0)), cancellationToken: ct), "USAGE");
    }
}
