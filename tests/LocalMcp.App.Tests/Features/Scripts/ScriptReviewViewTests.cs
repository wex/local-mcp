using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LocalMcp.App.Features.Scripts;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Features.Scripts;

/// <summary>WP 7C: the Scripts page lays out with the review open, in English and Finnish.</summary>
public sealed class ScriptReviewViewTests
{
    [Theory]
    [InlineData("en-US", "Needs review", "Review script", "Approve and enable", "1 script needs review.")]
    [InlineData("fi-FI", "Tarkistettava", "Tarkista skripti", "Hyväksy ja ota käyttöön", "1 skripti odottaa tarkistusta.")]
    public void The_page_shows_the_mark_the_count_and_the_review(string culture, string mark, string heading, string approve, string count)
    {
        ShellTestSupport.RunOnSta(() =>
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var imported = new SavedScript
            {
                Name = "from_package",
                Description = "Cleans the temp table.",
                Source = "open('crm').exec('delete from tmp');",
                Parameters = [new ScriptParameter("days", "How old.")],
                EnabledForAgents = false,
                NeedsReview = true,
            };
            var page = new ScriptsViewModel(new InMemoryScriptLibrary(imported), new RecordingConfirmation());
            page.LoadAsync().GetAwaiter().GetResult();
            page.SelectedScript = page.Scripts.Single();

            var view = new ScriptsView(page);
            var root = new Border { Background = Brushes.White, Width = 1100, Child = view };
            root.Measure(new Size(1100, 2000));
            root.Arrange(new Rect(root.DesiredSize));
            root.UpdateLayout();

            var texts = Texts(root).ToList();
            Assert.DoesNotContain(texts, t => t.Contains("[[", StringComparison.Ordinal));
            Assert.Contains(mark, texts);
            Assert.Contains(count, texts);
            Assert.Contains(heading, texts);
            Assert.Contains(approve, texts);
            Assert.Contains("crm", texts);
        });
    }

    /// <summary>The text of every visible TextBlock and button under <paramref name="root"/>.</summary>
    private static IEnumerable<string> Texts(DependencyObject root)
    {
        if (root is UIElement element && element.Visibility != Visibility.Visible)
        {
            yield break;
        }

        switch (root)
        {
            case TextBlock block:
                yield return block.Text;
                break;
            case ContentControl { Content: string text }:
                yield return text;
                break;
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            foreach (var text in Texts(VisualTreeHelper.GetChild(root, i)))
            {
                yield return text;
            }
        }
    }
}
