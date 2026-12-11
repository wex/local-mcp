using LocalMcp.App.Features.Scripts;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Features.Scripts;

/// <summary>WP 10C: Python scripts in the editor, the list and the review (PLAN 7h).</summary>
public sealed class ScriptsPythonTests
{
    private const string Sensor = """
        # /// script
        # dependencies = ["pyserial>=3.5", "paho-mqtt"]
        # ///
        import localmcp, serial
        localmcp.output(serial.Serial("COM3").readline().decode())
        """;

    private readonly InMemoryScriptLibrary _library = new();
    private readonly RecordingConfirmation _confirm = new();
    private readonly ScriptablePythonRuntime _runtime = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ScriptEditorViewModel Editor(SavedScript? existing = null) => new(existing, _library, _confirm, python: _runtime);

    private static SavedScript PythonScript(bool runWithoutAsking = false) => new()
    {
        Name = "read_sensor",
        Language = ScriptLanguage.Python,
        Source = Sensor,
        RunWithoutAsking = runWithoutAsking,
    };

    [Fact]
    public void A_new_script_chooses_its_language_and_starts_as_javascript()
    {
        var editor = Editor();

        Assert.True(editor.CanChooseLanguage);
        Assert.Equal(ScriptLanguage.JavaScript, editor.Language);
        Assert.False(editor.IsPython);
        Assert.Equal(["JavaScript", "Python"], ScriptEditorViewModel.LanguageOptions.Select(o => o.Label));
        Assert.StartsWith("Runs exactly like run_js", editor.SourceHint, StringComparison.Ordinal);

        editor.Language = ScriptLanguage.Python;

        Assert.True(editor.IsPython);
        Assert.StartsWith("Runs like run_python", editor.SourceHint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_saved_script_keeps_its_language()
    {
        var editor = Editor();
        editor.Name = "read_sensor";
        editor.Language = ScriptLanguage.Python;
        editor.Source = Sensor;

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.False(editor.CanChooseLanguage);
        var saved = Assert.Single(await _library.ListAsync(Ct));
        Assert.Equal(ScriptLanguage.Python, saved.Language);
        Assert.False(saved.RunWithoutAsking);

        var reopened = Editor(saved);
        Assert.False(reopened.CanChooseLanguage);
        Assert.Equal(ScriptLanguage.Python, reopened.Language);
        Assert.False(Editor(new SavedScript { Name = "js", Source = "output(1);" }).CanChooseLanguage);
    }

    [Fact]
    public void The_editor_shows_the_packages_the_block_declares()
    {
        var editor = Editor(PythonScript());

        Assert.Equal("pyserial>=3.5, paho-mqtt", editor.Packages.Text);
        Assert.Null(editor.Packages.Error);

        editor.Source = "import localmcp\nlocalmcp.output(1)";
        Assert.Equal("None: the standard library only.", editor.Packages.Text);

        _runtime.InspectFailure = new LocalMcpException(ErrorCode.Usage, "The package 'requests' is not on the allowed list.");
        editor.Source = "# dependencies = [\"requests\"]";
        Assert.Null(editor.Packages.Text);
        Assert.Equal("The package 'requests' is not on the allowed list.", editor.Packages.Error);
    }

    [Fact]
    public void Without_the_runtime_the_packages_cannot_be_read()
    {
        var editor = new ScriptEditorViewModel(PythonScript(), _library, _confirm);

        Assert.Null(editor.Packages.Text);
        Assert.Equal("The packages cannot be read: Python is not part of this build.", editor.Packages.Error);

        // A JavaScript script has none to read.
        Assert.Same(PythonPackages.None, new ScriptEditorViewModel(null, _library, _confirm).Packages);
    }

    [Fact]
    public async Task Run_without_asking_is_saved_for_python_only()
    {
        var python = Editor();
        python.Name = "py";
        python.Language = ScriptLanguage.Python;
        python.Source = Sensor;
        python.RunWithoutAsking = true;
        await python.SaveCommand.ExecuteAsync(null);

        var js = Editor();
        js.Name = "js";
        js.Language = ScriptLanguage.Python;
        js.RunWithoutAsking = true;
        js.Language = ScriptLanguage.JavaScript;
        js.Source = "output(1);";
        await js.SaveCommand.ExecuteAsync(null);

        Assert.Empty(_confirm.Questions);
        Assert.True((await _library.FindAsync("py", Ct))!.RunWithoutAsking);
        Assert.False((await _library.FindAsync("js", Ct))!.RunWithoutAsking);
        Assert.Equal(ScriptLanguage.JavaScript, (await _library.FindAsync("js", Ct))!.Language);
    }

    [Fact]
    public async Task Changing_the_source_clears_run_without_asking_unless_the_user_confirms_again()
    {
        var stored = PythonScript(runWithoutAsking: true);
        await _library.SaveAsync(stored, Ct);
        var editor = Editor(stored);
        Assert.True(editor.RunWithoutAsking);
        Assert.False(editor.SourceChangedSinceRunApproval);

        editor.Source = Sensor.Replace("COM3", "COM4", StringComparison.Ordinal);
        Assert.True(editor.SourceChangedSinceRunApproval);
        _confirm.Answer = false;

        await editor.SaveCommand.ExecuteAsync(null);

        var (title, question) = Assert.Single(_confirm.Questions);
        Assert.Equal("Run without asking", title);
        Assert.Contains("Keep letting agents run this Python script without the approval prompt", question, StringComparison.Ordinal);
        Assert.False(editor.RunWithoutAsking);
        Assert.False((await _library.FindAsync("read_sensor", Ct))!.RunWithoutAsking);
        Assert.Equal("Saved. 'Run without asking' was turned off because the source changed: each run asks you first again.", editor.InfoMessage);
    }

    [Fact]
    public async Task Confirming_again_keeps_run_without_asking_for_the_new_source()
    {
        var stored = PythonScript(runWithoutAsking: true);
        await _library.SaveAsync(stored, Ct);
        var editor = Editor(stored);
        editor.Source = Sensor + "\n# changed";
        _confirm.Answer = true;

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Single(_confirm.Questions);
        Assert.True(editor.RunWithoutAsking);
        Assert.False(editor.SourceChangedSinceRunApproval);
        var saved = (await _library.FindAsync("read_sensor", Ct))!;
        Assert.True(saved.RunWithoutAsking);
        Assert.EndsWith("# changed", saved.Source, StringComparison.Ordinal);
        Assert.Equal("Saved.", editor.InfoMessage);

        // Saving again without a change asks nothing.
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Single(_confirm.Questions);
    }

    [Fact]
    public async Task Ticking_run_without_asking_after_editing_approves_the_current_source()
    {
        await _library.SaveAsync(PythonScript(), Ct);
        var editor = Editor((await _library.FindAsync("read_sensor", Ct))!);
        editor.Source = Sensor + "\n# new";
        editor.RunWithoutAsking = true;

        Assert.False(editor.SourceChangedSinceRunApproval);
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Empty(_confirm.Questions);
        Assert.True((await _library.FindAsync("read_sensor", Ct))!.RunWithoutAsking);
    }

    [Fact]
    public async Task Both_pre_approvals_are_asked_about_and_both_can_be_turned_off()
    {
        var stored = PythonScript(runWithoutAsking: true) with { AllowWritesWithoutAsking = true };
        await _library.SaveAsync(stored, Ct);
        var editor = Editor(stored);
        editor.Source = Sensor + "\n# changed";
        _confirm.Answer = false;

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal(["Allow writes without asking", "Run without asking"], _confirm.Questions.Select(q => q.Title));
        var saved = (await _library.FindAsync("read_sensor", Ct))!;
        Assert.False(saved.AllowWritesWithoutAsking);
        Assert.False(saved.RunWithoutAsking);
        Assert.Contains("'Allow writes without asking' was turned off", editor.InfoMessage, StringComparison.Ordinal);
        Assert.Contains("'Run without asking' was turned off", editor.InfoMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_save_says_run_without_asking_was_turned_off()
    {
        var stored = PythonScript(runWithoutAsking: true);
        var editor = new ScriptEditorViewModel(stored, new FailingScriptLibrary(new LocalMcpException(ErrorCode.Usage, "The name is taken.")), _confirm, python: _runtime);
        editor.Source = "# changed";
        _confirm.Answer = false;

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal("The name is taken." + Environment.NewLine + "'Run without asking' was turned off because the source changed.", editor.ErrorMessage);
    }

    [Fact]
    public async Task The_list_shows_the_language_and_run_without_asking()
    {
        await _library.SaveAsync(PythonScript(runWithoutAsking: true), Ct);
        await _library.SaveAsync(new SavedScript { Name = "totals", Source = "output(1);", RunWithoutAsking = true }, Ct);
        var page = new ScriptsViewModel(_library, _confirm, new InMemoryPythonSettings(), _runtime);
        await page.LoadAsync();

        var python = page.Scripts.Single(s => s.Name == "read_sensor");
        var js = page.Scripts.Single(s => s.Name == "totals");
        Assert.Equal("Python", python.LanguageText);
        Assert.True(python.IsPython);
        Assert.True(python.RunWithoutAsking);
        Assert.Equal("JavaScript", js.LanguageText);

        // The flag means nothing for JavaScript and is not shown.
        Assert.False(js.RunWithoutAsking);

        page.SelectedScript = python;
        Assert.Equal("pyserial>=3.5, paho-mqtt", page.Editor!.Packages.Text);
    }

    [Fact]
    public async Task The_review_shows_the_language_and_the_packages_and_never_runs_without_asking()
    {
        var imported = PythonScript(runWithoutAsking: true) with
        {
            Source = Sensor + "\nconn = localmcp.open('plant')\nconn.exec('insert into readings values (?)', [1])\nlocalmcp.open(name)\nopen('local.txt')",
            NeedsReview = true,
            EnabledForAgents = false,
        };
        await _library.SaveAsync(imported, Ct);
        var page = new ScriptsViewModel(_library, _confirm, new InMemoryPythonSettings(), _runtime);
        await page.LoadAsync();
        page.SelectedScript = page.Scripts.Single();
        var review = page.Review!;

        Assert.True(review.IsPython);
        Assert.Equal("Python", review.LanguageText);
        Assert.Equal("pyserial>=3.5, paho-mqtt", review.Packages.Text);
        Assert.StartsWith("This is a Python script.", ScriptReviewViewModel.PythonWarning, StringComparison.Ordinal);

        // localmcp.open(...) is a connection; the built-in open(...) opens a file and is not listed.
        Assert.Equal("plant", review.OpenedProfilesText);
        Assert.True(review.OpensComputedName);
        Assert.True(review.CallsExec);
        Assert.Contains("localmcp.open(...)", review.ProfilesHint, StringComparison.Ordinal);
        Assert.Contains("localmcp.open(...)", review.ComputedProfileText, StringComparison.Ordinal);

        await review.ApproveCommand.ExecuteAsync(null);

        var approved = (await _library.FindAsync("read_sensor", Ct))!;
        Assert.False(approved.NeedsReview);
        Assert.True(approved.EnabledForAgents);
        Assert.False(approved.RunWithoutAsking);
        Assert.Equal(ScriptLanguage.Python, approved.Language);
        Assert.False(page.Editor!.RunWithoutAsking);
    }

    [Fact]
    public void The_review_of_a_javascript_script_is_unchanged()
    {
        var review = new ScriptReviewViewModel(new SavedScript { Name = "js", Source = "open('crm').query('select 1');", NeedsReview = true }, _library, _runtime);

        Assert.False(review.IsPython);
        Assert.Equal("JavaScript", review.LanguageText);
        Assert.Same(PythonPackages.None, review.Packages);
        Assert.Equal("crm", review.OpenedProfilesText);
        Assert.DoesNotContain("localmcp", review.ProfilesHint, StringComparison.Ordinal);
    }

    [Fact]
    public void A_python_review_without_the_runtime_says_the_packages_cannot_be_read()
    {
        var review = new ScriptReviewViewModel(PythonScript() with { NeedsReview = true }, _library);

        Assert.Equal("The packages cannot be read: Python is not part of this build.", review.Packages.Error);
    }

    [Fact]
    public void A_python_draft_opens_as_a_new_python_script()
    {
        var page = new ScriptsViewModel(_library, _confirm, null, _runtime);

        page.StartDraft(new ScriptDraft(Sensor, ScriptLanguage.Python));

        var editor = page.Editor!;
        Assert.True(editor.IsNew);
        Assert.True(editor.IsPython);
        Assert.False(editor.RunWithoutAsking);
        Assert.Equal(Sensor, editor.Source);
        Assert.StartsWith("Pre-filled from a run_python call", editor.Notice, StringComparison.Ordinal);
        Assert.Equal("pyserial>=3.5, paho-mqtt", editor.Packages.Text);
    }

    [Fact]
    public void The_python_parts_of_the_editor_are_in_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");
        var editor = Editor(PythonScript());

        Assert.StartsWith("Ajetaan kuten run_python", editor.SourceHint, StringComparison.Ordinal);
        editor.Source = "print(1)";
        Assert.Equal("Ei paketteja: vain standardikirjasto.", editor.Packages.Text);
        Assert.Equal("Paketteja ei voi lukea: Python ei kuulu tähän versioon.", new ScriptEditorViewModel(PythonScript(), _library, _confirm).Packages.Error);
    }
}
