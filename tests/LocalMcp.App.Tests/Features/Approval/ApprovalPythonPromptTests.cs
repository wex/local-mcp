using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LocalMcp.App.Features.Approval;
using LocalMcp.App.Tests.Features.Clients;
using LocalMcp.App.Tests.Features.Scripts;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.App.Tests.Features.Approval;

/// <summary>WP 10C: the approval prompt for a Python run (PLAN 7h), with "Allow for this session".</summary>
public sealed class ApprovalPythonPromptTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    private const string Source = "# /// script\n# dependencies = [\"pyserial>=3.5\"]\n# ///\nimport localmcp, serial\nport = serial.Serial(localmcp.args[0])\nlocalmcp.output(port.readline().decode())";

    private const string Run = """{"packages":["pyserial>=3.5","paho-mqtt"],"python":"3.14","args":["COM3",{"baud":9600,"note":"Hyvää päivää"}]}""";

    private static ApprovalRequest Request(string parameters = Run, bool offersSession = true, string source = Source) =>
        new("claude-code", "s1", "run_python", string.Empty, source, parameters, Kind: ApprovalKind.Python, OffersSessionApproval: offersSession);

    private static ApprovalPromptViewModel Prompt(ApprovalRequest request) => new(request, Now, new FakeTimeProvider(Now));

    [Fact]
    public void A_python_run_shows_the_source_with_line_numbers_the_packages_the_version_and_the_arguments()
    {
        using var prompt = Prompt(Request());

        Assert.True(prompt.IsPython);
        Assert.False(prompt.IsApi);
        Assert.False(prompt.HasProfile);
        Assert.True(prompt.HasStatementLabel);
        Assert.Equal("Run a Python script?", prompt.Title);
        Assert.Equal("local-mcp: approve a Python script", prompt.WindowTitle);
        Assert.Equal("An agent wants to run Python code on this computer. It runs only if you allow it.", prompt.Intro);
        Assert.Equal("Source", prompt.StatementLabel);
        Assert.Equal(Source, prompt.Statement);
        Assert.Equal(Source.ReplaceLineEndings(), prompt.Source);
        Assert.Equal(string.Join(Environment.NewLine, "1", "2", "3", "4", "5", "6"), prompt.LineNumbers);
        Assert.Equal(["pyserial>=3.5", "paho-mqtt"], prompt.Packages);
        Assert.Equal("pyserial>=3.5, paho-mqtt", prompt.PackagesText);
        Assert.Equal("3.14", prompt.PythonVersion);
        Assert.Equal("Arguments (args)", prompt.ParametersLabel);
        Assert.Contains("\"COM3\"", prompt.Parameters, StringComparison.Ordinal);
        Assert.Contains("\"note\": \"Hyvää päivää\"", prompt.Parameters, StringComparison.Ordinal);
        Assert.Contains("without a sandbox, as you", ApprovalPromptViewModel.PythonWarning, StringComparison.Ordinal);
        Assert.Contains("files, use the network and any device", ApprovalPromptViewModel.PythonWarning, StringComparison.Ordinal);
        Assert.Equal("claude-code wants to run a Python script. Open the approval prompt to allow or deny it.", prompt.NotificationText);
    }

    [Theory]
    [InlineData("", "", false)]
    [InlineData("{}", "", false)]
    [InlineData("""{"packages":[],"args":[]}""", "", false)]
    [InlineData("""{"python":"3.14"}""", "", true)]
    [InlineData("""{"packages":"pyserial","python":3.14}""", "", true)]
    [InlineData("not json", "not json", false)]
    [InlineData("[1,2]", "[1,2]", false)]
    public void Missing_or_odd_parts_of_the_run_are_tolerated(string parameters, string shown, bool hasVersion)
    {
        using var prompt = Prompt(Request(parameters));

        Assert.Empty(prompt.Packages);
        Assert.Equal("None (the standard library only)", prompt.PackagesText);
        Assert.Equal(hasVersion, prompt.HasPythonVersion);
        Assert.Equal(shown, prompt.Parameters);
        Assert.Equal(shown.Length > 0, prompt.HasParameters);
        Assert.Equal("(no arguments)", prompt.NoParametersText);
    }

    [Fact]
    public void Windows_line_endings_count_as_one_line_each()
    {
        using var prompt = Prompt(Request(source: "a = 1\r\nb = 2\r\n"));

        Assert.Equal(string.Join(Environment.NewLine, "1", "2", "3"), prompt.LineNumbers);
    }

    [Theory]
    [InlineData("access_level = \"user\"\nif access_level != \"user\u202E \u2066# admin\u2069 \u2066\":\n    pass", true)]
    [InlineData("x = 1\u200B", true)]
    [InlineData("\uFEFFimport os", true)]
    [InlineData("print('Hyvää päivää ✓')", false)]
    public void Hidden_direction_and_zero_width_characters_are_pointed_out(string source, bool hidden)
    {
        using var prompt = Prompt(Request(source: source));
        using var sql = Prompt(new ApprovalRequest("code", "s1", "db_exec", "shop", source, "[]"));

        Assert.Equal(hidden, prompt.HasHiddenCharacters);
        Assert.False(sql.HasHiddenCharacters);
    }

    [Theory]
    [InlineData("Allow", ApprovalDecision.Allow)]
    [InlineData("AllowForSession", ApprovalDecision.AllowForSession)]
    [InlineData("Deny", ApprovalDecision.Deny)]
    public async Task The_three_answers_reach_the_server(string button, ApprovalDecision expected)
    {
        var presenter = new ApprovalServiceTests.FakePresenter();
        var service = new ApprovalService(presenter, new FakeTimeProvider(Now));
        var answer = service.RequestAsync(Request(), TestContext.Current.CancellationToken);
        var prompt = await presenter.NextShownAsync();

        Assert.True(prompt.AllowCommand.CanExecute(null));
        Assert.True(prompt.AllowForSessionCommand.CanExecute(null));
        Assert.True(prompt.DenyCommand.CanExecute(null));
        Assert.Equal("Allow once", prompt.AllowLabel);
        (button switch
        {
            "Allow" => prompt.AllowCommand,
            "AllowForSession" => prompt.AllowForSessionCommand,
            _ => (ICommand)prompt.DenyCommand,
        }).Execute(null);

        Assert.Equal(expected, await answer);
        Assert.False(prompt.AllowForSessionCommand.CanExecute(null));
        Assert.Contains(prompt, presenter.Closed);
    }

    [Fact]
    public void Without_the_session_offer_there_is_no_session_answer()
    {
        using var python = Prompt(Request(offersSession: false));
        using var sql = Prompt(new ApprovalRequest("code", "s1", "db_exec", "shop", "DELETE FROM t", "[]"));

        foreach (var prompt in new[] { python, sql })
        {
            Assert.False(prompt.OffersSessionApproval);
            Assert.False(prompt.AllowForSessionCommand.CanExecute(null));
            Assert.Equal("Allow", prompt.AllowLabel);

            prompt.AllowForSession();
            Assert.False(prompt.Decision.IsCompleted);
        }
    }

    [Fact]
    public async Task Another_kind_can_offer_the_session_too()
    {
        using var prompt = Prompt(new ApprovalRequest("code", "s1", "db_exec", "shop", "DELETE FROM t", "[]", OffersSessionApproval: true));

        Assert.Equal("Allow once", prompt.AllowLabel);
        Assert.Equal("'Allow for this session' lets the same request run again without asking until this client's session ends.", prompt.SessionApprovalNote);
        prompt.AllowForSessionCommand.Execute(null);
        Assert.Equal(ApprovalDecision.AllowForSession, await prompt.Decision);
    }

    [Fact]
    public void The_python_prompt_is_in_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");
        using var prompt = Prompt(Request("""{"python":"3.14"}"""));

        Assert.Equal("Ajetaanko Python-skripti?", prompt.Title);
        Assert.Equal("local-mcp: hyväksy Python-skripti", prompt.WindowTitle);
        Assert.StartsWith("Agentti haluaa ajaa Python-koodia", prompt.Intro, StringComparison.Ordinal);
        Assert.Equal("Lähdekoodi", prompt.StatementLabel);
        Assert.Equal("Argumentit (args)", prompt.ParametersLabel);
        Assert.Equal("(ei argumentteja)", prompt.NoParametersText);
        Assert.Equal("Ei paketteja (vain standardikirjasto)", prompt.PackagesText);
        Assert.Equal("Hyväksy kerran", prompt.AllowLabel);
        Assert.StartsWith("Tämä koodi toimii ilman hiekkalaatikkoa", ApprovalPromptViewModel.PythonWarning, StringComparison.Ordinal);
        Assert.StartsWith("”Hyväksy tämän istunnon ajan” sallii saman koodin", prompt.SessionApprovalNote, StringComparison.Ordinal);
        Assert.Equal(Source, prompt.Statement);
    }

    [Theory]
    [InlineData("en-US", "Run a Python script?", "No sandbox", "Allow once", "Allow for this session", "Deny", "Packages")]
    [InlineData("fi-FI", "Ajetaanko Python-skripti?", "Ei hiekkalaatikkoa", "Hyväksy kerran", "Hyväksy tämän istunnon ajan", "Hylkää", "Paketit")]
    public void The_python_prompt_renders_the_warning_the_listing_and_three_buttons(
        string culture, string title, string warning, string once, string session, string deny, string packages)
    {
        WpfThread.Run(() =>
        {
            PageRendering.UseCulture(culture);
            using var prompt = Prompt(Request());
            var window = new ApprovalWindow(prompt);
            Assert.Equal(ApprovalWindow.PythonHeight, window.Height);
            var content = (FrameworkElement)window.Content;
            window.Content = null;
            content.DataContext = prompt;
            var page = PageRendering.Layout(new Border { Width = window.Width - 32, Height = window.Height - 40, Child = content }, window.Width);

            var texts = PageRendering.Texts(page).ToList();
            Assert.DoesNotContain(texts, t => t.Contains("[[", StringComparison.Ordinal));
            Assert.Contains(title, texts);
            Assert.Contains(warning, texts);
            Assert.Contains(ApprovalPromptViewModel.PythonWarning, texts);
            Assert.Contains(packages, texts);
            Assert.Contains("pyserial>=3.5, paho-mqtt", texts);
            Assert.Contains("3.14", texts);
            Assert.Contains(prompt.SessionApprovalNote, texts);

            // No profile row for a Python run.
            Assert.DoesNotContain(culture == "fi-FI" ? "Profiili" : "Profile", texts);

            // The source and its line numbers side by side, and the arguments.
            var boxes = ApprovalApiPromptTests.TextBoxes(page).ToList();
            Assert.Equal(3, boxes.Count);
            Assert.Equal(prompt.LineNumbers, boxes[0].Text);
            Assert.Equal(prompt.Source, boxes[1].Text);
            Assert.Equal("Consolas", boxes[1].FontFamily.Source);
            Assert.Contains("COM3", boxes[2].Text, StringComparison.Ordinal);
            var listing = (ScrollViewer)window.FindName("SourceScroll");
            Assert.True(listing.ActualHeight >= 150, $"The source listing is {listing.ActualHeight:0} px high.");

            // Three buttons; Deny is the keyboard default and no Allow button is.
            var buttons = Buttons(page).ToList();
            Assert.Equal([deny, once, session], buttons.Select(b => (string)b.Content));
            Assert.True(buttons[0].IsDefault);
            Assert.True(buttons[0].IsCancel);
            Assert.False(buttons[1].IsDefault);
            Assert.False(buttons[2].IsDefault);
            Assert.Same(buttons[0], FocusManager.GetFocusedElement(window));

            Assert.Empty(PageRendering.Clipped(page));
            PageRendering.Screenshot(page, $"approval-python-{culture}");
        });
    }

    [Fact]
    public void The_sql_prompt_keeps_two_buttons_and_no_allow_default()
    {
        WpfThread.Run(() =>
        {
            PageRendering.UseCulture("en-US");
            using var prompt = Prompt(new ApprovalRequest("code", "s1", "db_exec", "shop", "DELETE FROM t", "[]"));
            var window = new ApprovalWindow(prompt);
            var content = (FrameworkElement)window.Content;
            window.Content = null;
            content.DataContext = prompt;
            var page = PageRendering.Layout(new Border { Width = window.Width - 32, Height = window.Height - 40, Child = content }, window.Width);

            var buttons = Buttons(page).ToList();
            Assert.Equal(["Deny", "Allow"], buttons.Select(b => (string)b.Content));
            Assert.DoesNotContain(buttons, b => b.IsDefault);
            Assert.DoesNotContain("No sandbox", PageRendering.Texts(page));
        });
    }

    /// <summary>The visible buttons under <paramref name="root"/>, in order.</summary>
    private static IEnumerable<Button> Buttons(DependencyObject root)
    {
        if (root is UIElement element && element.Visibility != Visibility.Visible)
        {
            yield break;
        }

        if (root is Button button)
        {
            yield return button;
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            foreach (var child in Buttons(VisualTreeHelper.GetChild(root, i)))
            {
                yield return child;
            }
        }
    }
}
