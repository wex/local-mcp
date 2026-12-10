using LocalMcp.Core.Contracts;
using LocalMcp.Core.Files;

namespace LocalMcp.Core.Tests.Files;

/// <summary>ISharedFolders.ListFilesAsync: what an agent may see inside a shared folder.</summary>
public sealed class ListFilesTests : IDisposable
{
    private readonly FilesSandbox _box = new();
    private readonly JsonSharedFolders _store;
    private readonly string _data;

    public ListFilesTests()
    {
        _store = _box.NewStore();
        _data = _box.MakeShare("data");
        FilesSandbox.WriteFile(_data, "orders.csv");
        FilesSandbox.WriteFile(_data, "B.parquet", "x");
        FilesSandbox.WriteFile(_data, Path.Combine("2026", "december.csv"));
        FilesSandbox.WriteFile(_box.Outside, "secret.csv");
        FilesSandbox.ShareAsync(_store, "data", _data).GetAwaiter().GetResult();
    }

    private static CancellationToken Ct => FilesSandbox.Ct;

    public void Dispose()
    {
        _store.Dispose();
        _box.Dispose();
    }

    [Theory]
    [InlineData("data")]
    [InlineData("data/")]
    [InlineData("DATA")]
    [InlineData("data/2026/..")]
    public async Task Lists_folders_first_then_files_by_name(string path)
    {
        var listing = await _store.ListFilesAsync(path, 100, Ct);

        Assert.Equal(["2026", "B.parquet", "orders.csv"], listing.Entries.Select(e => e.Name));
        Assert.Equal([SharedEntryKind.Folder, SharedEntryKind.File, SharedEntryKind.File], listing.Entries.Select(e => e.Kind));
        Assert.Null(listing.Entries[0].Size);
        Assert.Equal(1, listing.Entries[1].Size);
        Assert.False(listing.Truncated);
        Assert.Equal("data", listing.Path);
    }

    [Fact]
    public async Task Lists_a_subfolder()
    {
        var listing = await _store.ListFilesAsync("data/2026", 100, Ct);

        Assert.Equal("data/2026", listing.Path);
        Assert.Equal("december.csv", Assert.Single(listing.Entries).Name);
    }

    [Fact]
    public async Task Stops_at_max_entries_and_says_so()
    {
        var listing = await _store.ListFilesAsync("data", 2, Ct);

        Assert.Equal(2, listing.Entries.Count);
        Assert.True(listing.Truncated);
    }

    [Fact]
    public async Task Junctions_leading_outside_are_left_out_and_inside_ones_shown()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Junctions are Windows only.");
        FilesSandbox.CreateJunction(Path.Combine(_data, "escape"), _box.Outside);
        FilesSandbox.CreateJunction(Path.Combine(_data, "alias"), Path.Combine(_data, "2026"));

        var names = (await _store.ListFilesAsync("data", 100, Ct)).Entries.Select(e => e.Name).ToList();

        Assert.DoesNotContain("escape", names);
        Assert.Contains("alias", names);
    }

    [Fact]
    public async Task A_junction_leading_outside_cannot_be_listed_either()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Junctions are Windows only.");
        FilesSandbox.CreateJunction(Path.Combine(_data, "escape"), _box.Outside);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => _store.ListFilesAsync("data/escape", 100, Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.DoesNotContain(_box.Outside, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Hard_linked_and_hidden_files_are_left_out()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Hard links and the hidden attribute are tested on Windows.");
        FilesSandbox.CreateHardLink(Path.Combine(_data, "linked.csv"), Path.Combine(_box.Outside, "secret.csv"));
        var hidden = FilesSandbox.WriteFile(_data, "hidden.csv");
        File.SetAttributes(hidden, FileAttributes.Hidden);

        var names = (await _store.ListFilesAsync("data", 100, Ct)).Entries.Select(e => e.Name).ToList();

        Assert.DoesNotContain("linked.csv", names);
        Assert.DoesNotContain("hidden.csv", names);
    }

    [Theory]
    [InlineData("data/..")]
    [InlineData("data/../..")]
    [InlineData("C:/Windows")]
    [InlineData("/data")]
    [InlineData("data/missing")]
    [InlineData("data/orders.csv")]
    [InlineData("nope")]
    public async Task Refuses_what_resolving_refuses(string path)
    {
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => _store.ListFilesAsync(path, 100, Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
    }
}
