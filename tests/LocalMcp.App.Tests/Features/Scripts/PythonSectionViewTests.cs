using System.Windows.Controls;
using LocalMcp.App.Features.Scripts;
using LocalMcp.App.Tests.Features.Clients;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Features.Scripts;

/// <summary>WP 10C: the Python section and the Python parts of the Scripts page lay out in English and Finnish.</summary>
public sealed class PythonSectionViewTests
{
    [Theory]
    [InlineData("en-US", "Allow Python scripts", "No sandbox", "Not installed", "Install", "Allowed packages", "Restore defaults")]
    [InlineData("fi-FI", "Salli Python-skriptit", "Ei hiekkalaatikkoa", "Ei asennettu", "Asenna", "Sallitut paketit", "Palauta oletukset")]
    public void The_section_shows_the_switch_the_warning_the_runtime_and_the_limits(
        string culture, string switchText, string warning, string state, string install, string packages, string defaults)
    {
        WpfThread.Run(() =>
        {
            PageRendering.UseCulture(culture);
            var runtime = new FakePythonRuntime { Status = new PythonRuntimeStatus(PythonRuntimeState.NotInstalled, "0.13.14", "3.14", null) };
            using var section = new PythonSectionViewModel(new InMemoryPythonSettings(), runtime, new RecordingConfirmation());
            var page = PageRendering.Layout(new PythonSectionView { DataContext = section }, 800);
            var texts = PageRendering.Texts(page).ToList();

            Assert.DoesNotContain(texts, t => t.Contains("[[", StringComparison.Ordinal));
            Assert.Contains("Python", texts);
            Assert.Contains(switchText, texts);
            Assert.Contains(warning, texts);
            Assert.Contains(PythonSectionViewModel.Warning, texts);
            Assert.Contains(state, texts);
            Assert.Contains("uv 0.13.14 · Python 3.14", texts);
            Assert.Contains(install, texts);
            Assert.Contains(packages, texts);
            Assert.Contains(defaults, texts);
            Assert.Contains(PythonSectionViewModel.TimeoutHint, texts);
            Assert.Contains("= 1 GiB", texts);
            Assert.DoesNotContain(PythonSectionViewModel.UnavailableMessage, texts);
            Assert.Empty(PageRendering.Clipped(page));
            PageRendering.Screenshot(page, $"python-section-{culture}");

            var check = Find<CheckBox>(page).Single();
            Assert.False(check.IsChecked);
        });
    }

    [Theory]
    [InlineData("en-US", "Failed")]
    [InlineData("fi-FI", "Epäonnistui")]
    public void A_failed_runtime_shows_the_problem(string culture, string state)
    {
        WpfThread.Run(() =>
        {
            PageRendering.UseCulture(culture);
            var runtime = new FakePythonRuntime { Status = new PythonRuntimeStatus(PythonRuntimeState.Failed, "0.13.14", "3.14", 0, "The SHA-256 of uv does not match.") };
            using var section = new PythonSectionViewModel(new InMemoryPythonSettings(new PythonSettings { Enabled = true }), runtime, new RecordingConfirmation());
            var page = PageRendering.Layout(new PythonSectionView { DataContext = section }, 800);
            var texts = PageRendering.Texts(page).ToList();

            Assert.Contains(state, texts);
            Assert.Contains("The SHA-256 of uv does not match.", texts);
            Assert.True(Find<CheckBox>(page).Single().IsChecked);
        });
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("fi-FI")]
    public void Without_the_python_services_the_section_says_so(string culture)
    {
        WpfThread.Run(() =>
        {
            PageRendering.UseCulture(culture);
            using var section = new PythonSectionViewModel(null, null, new RecordingConfirmation());
            var page = PageRendering.Layout(new PythonSectionView { DataContext = section }, 800);
            var texts = PageRendering.Texts(page).ToList();

            Assert.Contains(PythonSectionViewModel.UnavailableMessage, texts);
            Assert.DoesNotContain(PythonSectionViewModel.Warning, texts);
            Assert.DoesNotContain(Find<CheckBox>(page), IsShown);
        });
    }

    [Theory]
    [InlineData("en-US", "On · Ready", "Language", "Packages", "Run without asking", "Runs without asking")]
    [InlineData("fi-FI", "Päällä · Valmis", "Kieli", "Paketit", "Aja kysymättä", "Ajetaan kysymättä")]
    public void The_scripts_page_shows_the_python_entry_and_a_python_script_in_the_editor(
        string culture, string summary, string language, string packages, string runWithoutAsking, string listMark)
    {
        WpfThread.Run(() =>
        {
            PageRendering.UseCulture(culture);
            var script = new SavedScript
            {
                Name = "read_sensor",
                Language = ScriptLanguage.Python,
                Source = "# dependencies = [\"pyserial\"]\nimport localmcp",
                RunWithoutAsking = true,
            };
            var page = new ScriptsViewModel(
                new InMemoryScriptLibrary(script),
                new RecordingConfirmation(),
                new InMemoryPythonSettings(new PythonSettings { Enabled = true }),
                new FakePythonRuntime());
            page.LoadAsync().GetAwaiter().GetResult();
            page.SelectedScript = page.Scripts.Single();

            var root = PageRendering.Layout(new Border { Height = 1600, Child = new ScriptsView(page) }, 1200);
            var texts = PageRendering.Texts(root).ToList();

            Assert.DoesNotContain(texts, t => t.Contains("[[", StringComparison.Ordinal));
            Assert.Contains(summary, texts);
            Assert.Contains("Python", texts);
            Assert.Contains(listMark, texts);
            Assert.Contains(language, texts);
            Assert.Contains(packages, texts);
            Assert.Contains("pyserial", texts);
            Assert.Contains(runWithoutAsking, texts);
            Assert.Contains(page.Editor!.SourceHint, texts);
            PageRendering.Screenshot(root, $"scripts-python-editor-{culture}");

            // The section opens on the right.
            page.ShowPythonCommand.Execute(null);
            root.UpdateLayout();
            texts = PageRendering.Texts(root).ToList();
            Assert.Contains(PythonSectionViewModel.Warning, texts);
            Assert.DoesNotContain(runWithoutAsking, texts);
            PageRendering.Screenshot(root, $"scripts-python-section-{culture}");
        });
    }

    [Theory]
    [InlineData("en-US", "Review script", "Packages")]
    [InlineData("fi-FI", "Tarkista skripti", "Paketit")]
    public void The_review_of_a_python_script_shows_the_language_and_packages(string culture, string heading, string packages)
    {
        WpfThread.Run(() =>
        {
            PageRendering.UseCulture(culture);
            var imported = new SavedScript
            {
                Name = "from_package",
                Language = ScriptLanguage.Python,
                Source = "# dependencies = [\"bleak\"]\nimport localmcp\nlocalmcp.open('plant')",
                NeedsReview = true,
                EnabledForAgents = false,
            };
            var page = new ScriptsViewModel(new InMemoryScriptLibrary(imported), new RecordingConfirmation(), null, new FakePythonRuntime());
            page.LoadAsync().GetAwaiter().GetResult();
            page.SelectedScript = page.Scripts.Single();

            var root = PageRendering.Layout(new Border { Height = 1600, Child = new ScriptsView(page) }, 1200);
            var texts = PageRendering.Texts(root).ToList();

            Assert.DoesNotContain(texts, t => t.Contains("[[", StringComparison.Ordinal));
            Assert.Contains(heading, texts);
            Assert.Contains(ScriptReviewViewModel.PythonWarning, texts);
            Assert.Contains(packages, texts);
            Assert.Contains("bleak", texts);
            Assert.Contains("plant", texts);
        });
    }

    private static bool IsShown(System.Windows.UIElement element)
    {
        for (System.Windows.DependencyObject? node = element; node is not null; node = System.Windows.Media.VisualTreeHelper.GetParent(node))
        {
            if (node is System.Windows.UIElement { Visibility: not System.Windows.Visibility.Visible })
            {
                return false;
            }
        }

        return true;
    }

    private static IEnumerable<T> Find<T>(System.Windows.DependencyObject root)
        where T : System.Windows.DependencyObject
    {
        if (root is T match)
        {
            yield return match;
        }

        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            foreach (var child in Find<T>(System.Windows.Media.VisualTreeHelper.GetChild(root, i)))
            {
                yield return child;
            }
        }
    }
}
