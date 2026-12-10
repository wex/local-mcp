using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using LocalMcp.App.Features.About;
using LocalMcp.App.Tests.Shell;

namespace LocalMcp.App.Tests.Features.About;

/// <summary>The About page's links and Contributors section (WP 8B).</summary>
public sealed class AboutPageLinksTests : IDisposable
{
    private readonly UpdateService _updates =
        UpdateTestSupport.NewService(new FakeUpdateClient { IsInstalled = false }, UpdateTestSupport.NewTime());

    public void Dispose() => _updates.Dispose();

    [Fact]
    public void The_repository_and_releases_links_open_their_github_pages()
    {
        var opener = new RecordingOpener();
        var vm = NewViewModel(opener);

        vm.OpenRepositoryCommand.Execute(null);
        vm.OpenReleasesCommand.Execute(null);

        Assert.Equal(
            [new Uri("https://github.com/wex/local-mcp"), new Uri("https://github.com/wex/local-mcp/releases")],
            opener.Opened);
    }

    [Theory]
    [InlineData("https://evil.example/")]
    [InlineData("https://github.com/wex/local-mcp/settings")]
    [InlineData("http://github.com/wex")]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    public void Only_allowed_urls_reach_the_opener(string url)
    {
        var opener = new RecordingOpener();
        var vm = NewViewModel(opener);

        Assert.False(vm.TryOpen(new Uri(url)));
        Assert.False(vm.TryOpen(null));
        Assert.Empty(opener.Opened);

        Assert.True(vm.TryOpen(new Uri("https://github.com/wex")));
        Assert.Equal([new Uri("https://github.com/wex")], opener.Opened);
    }

    [Fact]
    public void Without_an_opener_the_links_do_nothing()
    {
        var vm = NewViewModel(opener: null);

        vm.OpenRepositoryCommand.Execute(null);

        Assert.False(vm.TryOpen(new Uri("https://github.com/wex")));
    }

    [Fact]
    public void Contributors_are_listed_with_their_counts_and_open_their_profiles()
    {
        var opener = new RecordingOpener();
        var catalog = ContributorCatalogTests.Catalog(
            ("solo", "https://github.com/solo", 1),
            ("wex", "https://github.com/wex", 123),
            ("evil", "https://evil.example/evil", 500));
        var vm = NewViewModel(opener, catalog);

        Assert.True(vm.HasContributors);
        Assert.Equal(["wex", "solo"], vm.Contributors.Select(c => c.Login));
        Assert.Equal("123 contributions", vm.Contributors[0].ContributionsText);
        Assert.Equal("1 contribution", vm.Contributors[1].ContributionsText);
        Assert.Equal("GitHub profile of wex", vm.Contributors[0].LinkName);

        vm.Contributors[1].OpenCommand.Execute(null);

        Assert.Equal([new Uri("https://github.com/solo")], opener.Opened);
    }

    [Fact]
    public void Without_contributors_the_section_is_hidden()
    {
        Assert.False(NewViewModel(new RecordingOpener()).HasContributors);
        Assert.False(NewViewModel(new RecordingOpener(), ContributorCatalogTests.Catalog()).HasContributors);
    }

    [Fact]
    public void The_page_renders_its_links_and_contributors()
    {
        var opener = new RecordingOpener();
        var catalog = ContributorCatalogTests.Catalog(("wex", "https://github.com/wex", 7));
        string[] texts = [];
        ShellTestSupport.RunOnSta(() =>
        {
            var view = new AboutView(NewViewModel(opener, catalog));
            view.Measure(new Size(800, 2000));
            view.Arrange(new Rect(0, 0, 800, 2000));
            view.UpdateLayout();
            texts = [.. Descendants(view).OfType<TextBlock>().Select(t => new TextRange(t.ContentStart, t.ContentEnd).Text)];
        });

        Assert.Contains("Source code on GitHub", texts);
        Assert.Contains("Releases and release notes", texts);
        Assert.Contains("Contributors", texts);
        Assert.Contains("wex", texts);
        Assert.Contains("7 contributions", texts);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var grandchild in Descendants(child))
            {
                yield return grandchild;
            }
        }
    }

    private AboutViewModel NewViewModel(ILinkOpener? opener, ContributorCatalog? contributors = null) =>
        new(_updates, new FakeShellCommands(), UpdateTestSupport.NewTime(), null, opener, contributors);

    private sealed class RecordingOpener : ILinkOpener
    {
        public List<Uri> Opened { get; } = [];

        public void Open(Uri url) => Opened.Add(url);
    }
}
