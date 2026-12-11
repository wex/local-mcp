using LocalMcp.App.Features.Activity;
using LocalMcp.App.Features.Scripts;
using LocalMcp.App.Tests.Features.Scripts;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.App.Tests.Features.Activity;

/// <summary>WP 10C: Python runs on the Activity page (PLAN 7h): the source, packages, exit code and approval.</summary>
public sealed class ActivityPythonEntriesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    private const string Source = "# /// script\n# dependencies = [\"pyserial\"]\n# ///\nimport localmcp\nlocalmcp.output(1)";

    private static ActivityEntry Entry(string tool, string? statement = Source, string? arguments = null, string? parameters = null, ErrorCode? error = null) => new()
    {
        Timestamp = Now - TimeSpan.FromMinutes(1),
        Client = "claude-code",
        SessionId = "s1",
        Origin = ClientOrigin.Pipe,
        Tool = tool,
        Statement = statement,
        ParametersJson = parameters,
        ArgumentsJson = arguments,
        Error = error,
        ElapsedMs = 420,
    };

    [Fact]
    public void A_run_python_entry_shows_the_source_the_packages_the_exit_code_and_how_it_was_approved()
    {
        var row = new ActivityRow(Entry(
            "run_python",
            arguments: """{"packages":["pyserial>=3.5","paho-mqtt"],"python":"3.14","exit_code":0,"approval":"session","timeout_seconds":30}""",
            parameters: """["COM3"]"""));

        Assert.True(row.IsPythonRun);
        Assert.False(row.IsApi);
        Assert.Equal("Python source", row.StatementLabel);
        Assert.Equal(Source, row.Statement);
        Assert.Equal("Arguments (args)", row.ParametersLabel);
        Assert.Contains("\"COM3\"", row.Parameters, StringComparison.Ordinal);
        Assert.Equal(["pyserial>=3.5", "paho-mqtt"], row.PythonPackages);
        Assert.Equal("3.14", row.PythonVersion);
        Assert.Equal(0, row.ExitCode);
        Assert.Equal("session", row.Approval);
        Assert.Equal("Packages: pyserial>=3.5, paho-mqtt  ·  Python 3.14  ·  Exit code 0  ·  Allowed for the session", row.PythonSummary);
        Assert.True(row.HasPythonSummary);
        Assert.True(row.CanSaveAsScript);
        Assert.Equal(ScriptLanguage.Python, row.ScriptLanguage);
    }

    [Theory]
    [InlineData("""{"approval":"once"}""", "Allowed once")]
    [InlineData("""{"approval":"saved"}""", "Saved script, runs without asking")]
    [InlineData("""{"approval":"later"}""", "Approval: later")]
    [InlineData("""{"packages":[],"exit_code":1}""", "Packages: none  ·  Exit code 1")]
    [InlineData("""{"python":"3.14"}""", "Python 3.14")]
    [InlineData("""{"timeout_seconds":30}""", "")]
    [InlineData("""{"exit_code":"x","packages":"pyserial"}""", "")]
    [InlineData("not json", "")]
    [InlineData(null, "")]
    public void Missing_fields_are_left_out(string? arguments, string summary)
    {
        var row = new ActivityRow(Entry("run_python", arguments: arguments, error: ErrorCode.ScriptError));

        Assert.True(row.IsPythonRun);
        Assert.Equal(summary, row.PythonSummary);
        Assert.Equal(summary.Length > 0, row.HasPythonSummary);
        Assert.Equal("SCRIPT_ERROR", row.Outcome);
    }

    [Fact]
    public void Host_calls_of_a_python_run_are_sql_and_api_entries()
    {
        var query = new ActivityRow(Entry("run_python/query", statement: "SELECT 1", parameters: "[]") with { Profile = "plant" });
        var api = new ActivityRow(Entry("run_python/api_get", statement: "GET https://api.example.com/v1/x") with { HttpStatus = 200 });

        Assert.False(query.IsPythonRun);
        Assert.Equal("Statement", query.StatementLabel);
        Assert.Equal("Parameters", query.ParametersLabel);
        Assert.Equal(string.Empty, query.PythonSummary);
        Assert.False(query.CanSaveAsScript);

        Assert.False(api.IsPythonRun);
        Assert.True(api.IsApi);
        Assert.Equal("Request", api.StatementLabel);
    }

    [Fact]
    public void A_saved_python_script_run_shows_its_details_and_a_javascript_one_does_not()
    {
        var python = new ActivityRow(Entry("run_saved_script", statement: null, arguments: """{"name":"read_sensor","python":"3.14","exit_code":0,"approval":"saved"}"""));
        var js = new ActivityRow(Entry("run_saved_script", statement: null, arguments: """{"name":"totals"}"""));

        Assert.True(python.IsPythonRun);
        Assert.Equal("Python 3.14  ·  Exit code 0  ·  Saved script, runs without asking", python.PythonSummary);
        Assert.False(python.CanSaveAsScript);
        Assert.False(js.IsPythonRun);
        Assert.Equal(string.Empty, js.PythonSummary);
    }

    [Fact]
    public void The_python_details_are_in_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");
        var row = new ActivityRow(Entry("run_python", arguments: """{"packages":[],"python":"3.14","exit_code":2,"approval":"once"}"""));

        Assert.Equal("Python-lähdekoodi", row.StatementLabel);
        Assert.Equal("Argumentit (args)", row.ParametersLabel);
        Assert.Equal("Paketit: ei paketteja  ·  Python 3.14  ·  Paluukoodi 2  ·  Hyväksytty kerran", row.PythonSummary);
    }

    [Fact]
    public async Task Save_as_script_opens_a_new_python_script_with_the_run_python_source()
    {
        var log = new RecordingActivityLog();
        await log.AppendAsync(Entry("run_python", arguments: """{"packages":["pyserial"]}"""), TestContext.Current.CancellationToken);
        var library = new InMemoryScriptLibrary();
        var page = new FakeScriptsPage(library, new RecordingConfirmation());
        var handoff = new ScriptDraftHandoff(page);
        page.Handoff = handoff;
        using var vm = new ActivityViewModel(log, new FakeTimeProvider(Now), handoff);
        await vm.LoadAsync();

        vm.SelectedEntry = vm.Entries.Single();
        Assert.True(vm.CanSaveSelectedAsScript);
        vm.SaveAsScriptCommand.Execute(null);

        var editor = page.Page!.Editor!;
        Assert.True(editor.IsNew);
        Assert.True(editor.IsPython);
        Assert.False(editor.RunWithoutAsking);
        Assert.Equal(Source, editor.Source);
        Assert.StartsWith("Pre-filled from a run_python call", editor.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public void The_details_pane_shows_the_python_summary()
    {
        WpfThread.Run(() =>
        {
            Clients.PageRendering.UseCulture("en-US");
            var log = new RecordingActivityLog();
            log.AppendAsync(Entry("run_python", arguments: """{"packages":["pyserial"],"python":"3.14","exit_code":0,"approval":"once"}"""), TestContext.Current.CancellationToken).GetAwaiter().GetResult();
            using var vm = new ActivityViewModel(log, new FakeTimeProvider(Now));
            vm.LoadAsync().GetAwaiter().GetResult();
            vm.SelectedEntry = vm.Entries.Single();

            var page = Clients.PageRendering.Layout(new System.Windows.Controls.Border { Height = 700, Child = new ActivityView(vm) }, 1100);
            var texts = Clients.PageRendering.Texts(page).ToList();

            Assert.Contains("Packages: pyserial  ·  Python 3.14  ·  Exit code 0  ·  Allowed once", texts);
            Assert.Contains("Python source", texts);
            Assert.Contains("Arguments (args)", texts);
        });
    }
}
