using LocalMcp.Core.Contracts;
using LocalMcp.Core.Packages;
using LocalMcp.Core.Scripts;
using LocalMcp.Core.Tests.Workspace;
using LocalMcp.Testing;

namespace LocalMcp.Core.Tests.Packages;

/// <summary>WP 7C: scripts imported from a project package need review before agents can use them.</summary>
public sealed class ImportedScriptReviewTests
{
    private static CancellationToken Ct => PackageFixture.Ct;

    private static PackageImportRequest Hello(string name = "hello") => new()
    {
        Scripts = new Dictionary<string, string> { ["hello"] = name },
    };

    [Fact]
    public async Task Import_marks_scripts_as_needing_review_disabled_and_without_pre_approval()
    {
        await using var fx = new PackageFixture();
        var mine = new SavedScript { Name = "mine", Source = "output(2)" };
        await fx.Scripts.SaveAsync(mine, Ct);
        var path = fx.File("crafted.lmcp");
        CraftedPackages.Write(path);
        var preview = await fx.Service.OpenAsync(path, Ct);

        var result = await fx.Service.ImportAsync(preview.Id, Hello(), Ct);

        Assert.Equal(["hello"], result.Scripts);
        var imported = (await fx.Scripts.FindAsync("hello", Ct))!;
        Assert.True(imported.NeedsReview);
        Assert.False(imported.EnabledForAgents);
        Assert.False(imported.AllowWritesWithoutAsking);

        // A script that was already here is untouched.
        var existing = (await fx.Scripts.FindAsync("mine", Ct))!;
        Assert.False(existing.NeedsReview);
        Assert.True(existing.EnabledForAgents);
    }

    [Fact]
    public async Task Imported_scripts_keep_the_flag_in_the_scripts_file()
    {
        await using var workspace = new WorkspaceFixture();
        using var library = new JsonScriptLibrary(workspace.Paths, TimeProvider.System);
        var service = new ProjectPackageService(workspace.Manager, new InMemoryProfileStore(), library, new InMemoryApiSourceStore(), workspace.Paths, TimeProvider.System, new ProjectPackageLimits());
        var files = Path.Combine(Path.GetDirectoryName(workspace.Paths.DataDirectory)!, "files");
        Directory.CreateDirectory(files);
        var path = Path.Combine(files, "crafted.lmcp");
        CraftedPackages.Write(path);
        var preview = await service.OpenAsync(path, Ct);

        await service.ImportAsync(preview.Id, Hello("hello_2"), Ct);
        service.Close(preview.Id);

        using var reopened = new JsonScriptLibrary(workspace.Paths, TimeProvider.System);
        var script = Assert.Single(await reopened.ListAsync(Ct));
        Assert.Equal("hello_2", script.Name);
        Assert.True(script.NeedsReview);
        Assert.False(script.EnabledForAgents);
        Assert.False(script.AllowWritesWithoutAsking);

        // Enabling it without the review is refused by the store.
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => reopened.SaveAsync(script with { EnabledForAgents = true }, Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
    }
}
