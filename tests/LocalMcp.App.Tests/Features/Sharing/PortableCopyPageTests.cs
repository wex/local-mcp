using LocalMcp.App.Features.Sharing;
using LocalMcp.App.Tests.Features.Clients;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Features.Sharing;

/// <summary>
/// The portable copy part of the Sharing page and its dialog (WP 12E), laid out in English and
/// Finnish; screenshots with <c>LOCALMCP_SCREENSHOTS</c>.
/// </summary>
public sealed class PortableCopyPageTests
{
    private static readonly DateTimeOffset Saved = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    /// <summary>What the dialog of these tests has to tick.</summary>
    private static readonly string[] Names = ["crm", "crm-api", "monthly_report", "sales_2026", "docs"];

    private static PortableCopyViewModel Dialog(IPortableCopyExporter exporter, FakeSharingDialogs dialogs) => new(
        exporter,
        new InMemorySavedWorkspaces(new SavedWorkspaceInfo("sales_2026", 2 * 1024 * 1024, ["orders", "customers"], Saved)),
        new InMemoryScriptLibrary(new SavedScript { Name = "monthly_report", Source = "output(1)", Description = "Totals per month." }),
        new InMemoryProfileStore(TestProfiles.Sqlite("crm")),
        dialogs,
        new InMemoryApiSourceStore(new ApiSource { Name = "crm-api", Kind = ApiKind.Rest, BaseUrl = "https://api.example.test/v1" }),
        new InMemorySharedFolders(new SharedFolder { Name = "docs", Path = @"C:\Users\me\Documents\A rather long folder name\docs", Access = FolderAccess.ReadWrite }),
        new FakePythonRuntime { Status = new PythonRuntimeStatus(PythonRuntimeState.Ready, "0.13.14", "3.14.10", 300 * 1024 * 1024) });

    private static SharingViewModel Page(IPortableCopyExporter exporter, FakeSharingDialogs dialogs, bool withPortable = true)
    {
        var packages = new FakePackages(SharingViewModelTests.Preview());
        var export = new ExportPackageViewModel(packages, new InMemorySavedWorkspaces(), new InMemoryScriptLibrary(), new InMemoryProfileStore(), dialogs);
        var import = new ImportPackageViewModel(packages, new InMemorySavedWorkspaces(), new InMemoryScriptLibrary(), new InMemoryProfileStore(), dialogs);
        export.LoadAsync().GetAwaiter().GetResult();
        return new SharingViewModel(export, import, withPortable ? new PortableCopyLauncher(exporter, () => Dialog(exporter, dialogs), dialogs) : null);
    }

    [Theory]
    [InlineData("en-US", "Portable copy", "Create a portable copy...")]
    [InlineData("fi-FI", "Siirrettävä kopio", "Luo siirrettävä kopio...")]
    public void The_page_offers_a_portable_copy(string culture, string heading, string button) => ShellTestSupport.RunOnSta(() =>
    {
        PageRendering.UseCulture(culture);

        var rendered = PageRendering.Layout(new SharingView(Page(new FakePortableCopyExporter(), new FakeSharingDialogs())), 900);

        var texts = PageRendering.Texts(rendered).ToList();
        Assert.DoesNotContain(texts, t => t.Contains("[[", StringComparison.Ordinal));
        Assert.Contains(heading, texts);
        Assert.Contains(button, texts);
        Assert.Empty(PageRendering.Clipped(rendered));
        PageRendering.Screenshot(rendered, $"sharing-portable-{culture}");
    });

    [Theory]
    [InlineData("en-US", "Create a portable copy...", "A portable copy")]
    [InlineData("fi-FI", "Luo siirrettävä kopio...", "Siirrettävän kopion")]
    public void A_copy_that_cannot_make_one_shows_the_reason_instead_of_the_button(string culture, string button, string reason) => ShellTestSupport.RunOnSta(() =>
    {
        PageRendering.UseCulture(culture);
        var exporter = new FakePortableCopyExporter { UnavailableReason = CoreText.Message("Portable.DevelopmentBuild") };

        var rendered = PageRendering.Layout(new SharingView(Page(exporter, new FakeSharingDialogs())), 900);

        var texts = PageRendering.Texts(rendered).ToList();
        Assert.DoesNotContain(button, texts);
        Assert.Contains(texts, t => t.StartsWith(reason, StringComparison.Ordinal));
    });

    [Fact]
    public void Without_the_portable_part_the_page_has_no_such_section() => ShellTestSupport.RunOnSta(() =>
    {
        PageRendering.UseCulture("en-US");

        var rendered = PageRendering.Layout(new SharingView(Page(new FakePortableCopyExporter(), new FakeSharingDialogs(), withPortable: false)), 900);

        Assert.DoesNotContain("Portable copy", PageRendering.Texts(rendered));
    });

    [Theory]
    [InlineData("en-US", "What you choose leaves this computer with the file.", "The copy holds the program itself.", "Needs review", "Ready to use", "Include downloaded packages", "About 110 bytes")]
    [InlineData("fi-FI", "Valitsemasi tiedot lähtevät tältä tietokoneelta tiedoston mukana.", "Kopiossa on itse ohjelma.", "Tarkistettava", "Käyttövalmis", "Ota ladatut paketit mukaan", "Noin 110 tavua")]
    public void The_dialog_shows_the_choices_and_both_notices(string culture, string leaves, string program, string needsReview, string ready, string packages, string size) => ShellTestSupport.RunOnSta(() =>
    {
        PageRendering.UseCulture(culture);
        var dialog = Dialog(new FakePortableCopyExporter(), new FakeSharingDialogs());
        dialog.LoadAsync().GetAwaiter().GetResult();

        var rendered = PageRendering.Layout(new PortableCopyView(dialog), 680);

        var texts = PageRendering.Texts(rendered).ToList();
        Assert.DoesNotContain(texts, t => t.Contains("[[", StringComparison.Ordinal));
        Assert.Contains(leaves, texts);
        Assert.Contains(program, texts);
        Assert.Contains(texts, t => t.Contains("GitHub", StringComparison.Ordinal) && t.Contains(".lmcp", StringComparison.Ordinal));
        Assert.Contains(needsReview, texts);
        Assert.Contains(ready, texts);
        Assert.Contains(packages, texts);
        Assert.Empty(Names.Except(texts));

        Assert.Contains(texts, t => t.StartsWith(size, StringComparison.Ordinal));
        Assert.Empty(PageRendering.Clipped(rendered));
        PageRendering.Screenshot(rendered, $"portable-copy-dialog-{culture}");
    });
}
