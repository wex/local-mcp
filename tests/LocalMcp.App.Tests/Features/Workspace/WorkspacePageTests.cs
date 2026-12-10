using LocalMcp.App.Features.Workspace;
using LocalMcp.App.Localization;
using LocalMcp.App.Tests.Features.Clients;
using LocalMcp.App.Tests.Features.Tunnel;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Workspace;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Features.Workspace;

/// <summary>The Workspace page in English and Finnish (WP 6E); screenshots with <c>LOCALMCP_SCREENSHOTS</c>.</summary>
public sealed class WorkspacePageTests : IDisposable
{
    private const long MiB = 1024 * 1024;

    private readonly AppPaths _paths = AppPaths.ForTemp();

    public void Dispose() => ShellTestSupport.DeleteQuietly(_paths);

    [Theory]
    [InlineData("en-US", "Workspace", "Resources of one workspace", "Saved workspaces")]
    [InlineData("fi-FI", "Työtila", "Yhden työtilan resurssit", "Tallennetut työtilat")]
    public void The_page_renders_in_the_ui_language(string culture, string title, string section, string saved) => ShellTestSupport.RunOnSta(() =>
    {
        PageRendering.UseCulture(culture);
        var modified = new DateTimeOffset(2026, 12, 9, 14, 5, 0, TimeSpan.Zero);
        var store = new InMemorySavedWorkspaces(
            new SavedWorkspaceInfo("monthly", 3 * MiB / 2, ["orders", "customers", "products"], modified),
            new SavedWorkspaceInfo("q4-report", 2200 * MiB, ["sales"], modified));
        var vm = new WorkspaceSettingsViewModel(new InMemoryWorkspaceSettings(), new WorkspaceSettingsRules(16L * 1024 * MiB, 8), _paths)
        {
            Saved = new SavedWorkspacesViewModel(store, new ScriptedConfirm()),
        };
        vm.LoadAsync().GetAwaiter().GetResult();
        var view = new WorkspaceView(vm);
        var page = PageRendering.Layout(view, 720);

        var texts = PageRendering.Texts(page).ToList();
        Assert.DoesNotContain(texts, t => t.Contains("[[", StringComparison.Ordinal));
        Assert.Contains(title, texts);
        Assert.Contains(section, texts);
        Assert.Contains(saved, texts);
        Assert.Empty(PageRendering.Clipped(page));
        if (culture == "fi-FI")
        {
            Assert.Contains("Tallenna", texts);
            Assert.Contains("Palauta oletukset", texts);
            Assert.DoesNotContain(texts, t => t is "Save" or "Refresh" or "Delete" or "Rename" or "Threads");
            Assert.EndsWith(", 2 tallennettua työtilaa.", vm.Saved.Summary, StringComparison.Ordinal);
            Assert.StartsWith("2,1 GiB", vm.Saved.Summary, StringComparison.Ordinal);
            Assert.Equal("3 taulua: orders, customers, products", vm.Saved.Items[0].TablesText);
        }

        PageRendering.Screenshot(page, $"workspace-{culture}");
    });

    [Fact]
    public void Form_errors_and_messages_are_in_finnish()
    {
        using var finnish = UiCulture.Use("fi-FI");
        var vm = new WorkspaceSettingsViewModel(new InMemoryWorkspaceSettings(), new WorkspaceSettingsRules(16L * 1024 * MiB, 8), _paths)
        {
            ThreadsText = "x",
        };

        Assert.False(vm.TryBuild(out _, out var error));
        Assert.Equal("Säikeet: arvon on oltava nollaa suurempi kokonaisluku.", error);
        Assert.Equal("Tyhjä (ei työtiloja).", WorkspaceSettingsViewModel.MeasureFolder(_paths.WorkspacesDirectory));
        Assert.StartsWith("1–8 (tämän tietokoneen loogiset suorittimet)", vm.ThreadsHint, StringComparison.Ordinal);
        Assert.Contains("LIMIT_EXCEEDED", WorkspaceSettingsViewModel.SavedMaxSizeHint, StringComparison.Ordinal);
        Assert.Equal("Työtila", new WorkspaceFeature().Title);
    }

    [Fact]
    public async Task Saved_workspace_actions_are_in_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");
        var confirm = new ScriptedConfirm { Answer = true };
        var store = new InMemorySavedWorkspaces(new SavedWorkspaceInfo("monthly", MiB, ["a"], DateTimeOffset.UnixEpoch));
        var vm = new SavedWorkspacesViewModel(store, confirm);
        await vm.LoadAsync();
        Assert.Equal("1 MiB, 1 tallennettu työtila.", vm.Summary);

        vm.Selected = vm.Items[0];
        vm.NewName = "bad name";
        await vm.RenameCommand.ExecuteAsync(null);
        Assert.StartsWith("'bad name' ei ole kelvollinen nimi. Käytä 1–64 kirjainta", vm.ErrorMessage, StringComparison.Ordinal);

        await vm.DeleteCommand.ExecuteAsync(null);
        Assert.Equal("Poista tallennettu työtila", confirm.Asked.Single().Title);
        Assert.Equal("'monthly' poistettu.", vm.InfoMessage);
        Assert.Equal("Ei tallennettuja työtiloja.", vm.Summary);
        Assert.Equal(T.Get("Workspace.NoSaved"), vm.Summary);
    }
}
