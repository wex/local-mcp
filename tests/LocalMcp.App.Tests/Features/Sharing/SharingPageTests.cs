using LocalMcp.App.Features.Sharing;
using LocalMcp.App.Tests.Features.Clients;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Features.Sharing;

/// <summary>The Sharing page with API templates (WP 11D), laid out in English and Finnish; screenshots with <c>LOCALMCP_SCREENSHOTS</c>.</summary>
public sealed class SharingPageTests
{
    [Theory]
    [InlineData("en-US", "APIs", "Include default headers", "Default headers: X-Tenant: acme-4711", "Imported APIs are turned off for agents")]
    [InlineData("fi-FI", "Rajapinnat", "Ota mukaan jokaisen pyynnön otsakkeet", "Jokaisen pyynnön otsakkeet: X-Tenant: acme-4711", "Tuodut rajapinnat ovat pois päältä agenteilta")]
    public void The_page_shows_apis_for_export_and_in_a_preview(string culture, string apis, string includeHeaders, string headers, string importHint) => ShellTestSupport.RunOnSta(() =>
    {
        PageRendering.UseCulture(culture);
        var saved = new InMemorySavedWorkspaces();
        var scripts = new InMemoryScriptLibrary();
        var profiles = new InMemoryProfileStore(TestProfiles.Sqlite("crm"));
        var store = new InMemoryApiSourceStore(new ApiSource { Name = "crm-api", Kind = ApiKind.Rest, BaseUrl = "https://api.example.test/v1" });
        var preview = SharingViewModelTests.Preview(
            withWorkspace: false,
            apis: [new PackageApiPreview(SharingApis.Rest("crm-api", ("X-Tenant", "acme-4711")), true)]);
        var packages = new FakePackages(preview);
        var dialogs = new FakeSharingDialogs { OpenPath = @"C:\in\apis.lmcp" };
        var export = new ExportPackageViewModel(packages, saved, scripts, profiles, dialogs, store);
        var import = new ImportPackageViewModel(packages, saved, scripts, profiles, dialogs, store);
        export.LoadAsync().GetAwaiter().GetResult();
        import.OpenCommand.ExecuteAsync(null).GetAwaiter().GetResult();

        var rendered = PageRendering.Layout(new SharingView(new SharingViewModel(export, import)), 900);

        var texts = PageRendering.Texts(rendered).ToList();
        Assert.DoesNotContain(texts, t => t.Contains("[[", StringComparison.Ordinal));
        Assert.True(texts.Count(t => t == apis) >= 2, "The APIs heading is in both halves.");
        Assert.Contains(texts, t => t.Contains("https://api.example.test/v1", StringComparison.Ordinal));
        Assert.Contains(includeHeaders, texts);
        Assert.Contains(texts, t => t.EndsWith(headers, StringComparison.Ordinal));
        Assert.Contains(texts, t => t.StartsWith(importHint, StringComparison.Ordinal));
        Assert.Contains("crm-api_2", import.Apis.Select(a => a.NewName));
        Assert.Empty(PageRendering.Clipped(rendered));
        PageRendering.Screenshot(rendered, $"sharing-apis-{culture}");
    });

    [Fact]
    public void Without_an_api_store_the_export_has_no_api_section() => ShellTestSupport.RunOnSta(() =>
    {
        PageRendering.UseCulture("en-US");
        var packages = new FakePackages(SharingViewModelTests.Preview());
        var dialogs = new FakeSharingDialogs();
        var export = new ExportPackageViewModel(packages, new InMemorySavedWorkspaces(), new InMemoryScriptLibrary(), new InMemoryProfileStore(), dialogs);
        var import = new ImportPackageViewModel(packages, new InMemorySavedWorkspaces(), new InMemoryScriptLibrary(), new InMemoryProfileStore(), dialogs);
        export.LoadAsync().GetAwaiter().GetResult();

        var rendered = PageRendering.Layout(new SharingView(new SharingViewModel(export, import)), 900);

        Assert.DoesNotContain("Include default headers", PageRendering.Texts(rendered));
    });
}
