using LocalMcp.App.Features.Project;
using LocalMcp.App.Tests.Features.Clients;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Features.Project;

/// <summary>The first-use dialog laid out in English and Finnish (WP 12F); screenshots with <c>LOCALMCP_SCREENSHOTS</c>.</summary>
public sealed class FirstUseViewTests
{
    [Theory]
    [InlineData("en-US", "Set up to act without asking you", "Use as is", "Review first", "This question protects you against a project's settings, not against a changed program.")]
    [InlineData("fi-FI", "Asetettu toimimaan kysymättä sinulta", "Käytä sellaisenaan", "Tarkista ensin", "Tämä kysymys suojaa sinua projektin asetuksilta, ei muutetulta ohjelmalta.")]
    public void The_dialog_shows_the_warning_the_consequences_and_both_answers(string culture, string warning, string useAsIs, string reviewFirst, string trust) => ShellTestSupport.RunOnSta(() =>
    {
        PageRendering.UseCulture(culture);
        var rendered = Render(FirstUseSamples.Loud);

        var texts = PageRendering.Texts(rendered).ToList();
        Assert.DoesNotContain(texts, t => t.Contains("[[", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.Contains("Sales 2026", StringComparison.Ordinal));
        Assert.Contains(warning, texts);
        Assert.Contains(texts, t => t.EndsWith("warehouse, crm", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.EndsWith("runner, writer", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.EndsWith(": documents", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.EndsWith(": elsewhere", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.StartsWith(trust, StringComparison.Ordinal));
        Assert.Contains(useAsIs, texts);
        Assert.Contains(reviewFirst, texts);
        Assert.Empty(PageRendering.Clipped(rendered));
        PageRendering.Screenshot(rendered, $"first-use-{culture}");
    });

    [Theory]
    [InlineData("en-US", "Set up to act without asking you")]
    [InlineData("fi-FI", "Asetettu toimimaan kysymättä sinulta")]
    public void The_warning_block_is_left_out_when_nothing_acts_without_asking(string culture, string warning) => ShellTestSupport.RunOnSta(() =>
    {
        PageRendering.UseCulture(culture);
        var rendered = Render(FirstUseSamples.Quiet);

        var texts = PageRendering.Texts(rendered).ToList();
        Assert.DoesNotContain(warning, texts);
        Assert.DoesNotContain(texts, t => t.Contains("[[", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.Contains("Sales 2026", StringComparison.Ordinal));
        PageRendering.Screenshot(rendered, $"first-use-quiet-{culture}");
    });

    [Fact]
    public void Review_first_is_the_default_button() => ShellTestSupport.RunOnSta(() =>
    {
        PageRendering.UseCulture("en-US");
        var rendered = Render(FirstUseSamples.Loud);

        var buttons = Buttons(rendered).ToList();
        Assert.Equal(["Use as is", "Review first"], buttons.Select(b => b.Content as string));
        Assert.False(buttons[0].IsDefault);
        Assert.True(buttons[1].IsDefault);
        Assert.DoesNotContain(buttons, b => b.IsCancel);
    });

    [Theory]
    [InlineData("en-US", "local-mcp: first use of a project on this computer")]
    [InlineData("fi-FI", "local-mcp: projektin ensimmäinen käyttö tällä tietokoneella")]
    public void The_window_holds_the_dialog(string culture, string title) => ShellTestSupport.RunOnSta(() =>
    {
        PageRendering.UseCulture(culture);
        var viewModel = new FirstUseViewModel(FirstUseSamples.Loud, new FakeFirstUse { Pending = FirstUseSamples.Loud });

        var window = new FirstUseWindow(viewModel);

        Assert.Equal(title, window.Title);
        Assert.IsType<FirstUseView>(window.Content);
        Assert.Same(viewModel, window.DataContext);

        // No owner at start-up: the user finds the dialog on the taskbar.
        Assert.True(window.ShowInTaskbar);
        Assert.Null(window.Owner);
    });

    private static System.Windows.Controls.Border Render(FirstUseSummary summary) =>
        PageRendering.Layout(new FirstUseView { DataContext = new FirstUseViewModel(summary, new FakeFirstUse { Pending = summary }) }, 640);

    private static IEnumerable<System.Windows.Controls.Button> Buttons(System.Windows.DependencyObject root)
    {
        if (root is System.Windows.Controls.Button button)
        {
            yield return button;
        }

        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            foreach (var found in Buttons(System.Windows.Media.VisualTreeHelper.GetChild(root, i)))
            {
                yield return found;
            }
        }
    }
}
