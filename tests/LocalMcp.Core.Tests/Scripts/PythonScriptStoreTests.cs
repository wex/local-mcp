using System.Globalization;
using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Scripts;
using LocalMcp.Core.Tests.Profiles;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.Core.Tests.Scripts;

/// <summary>Python scripts in the library (PLAN 7h, WP 10D): language and "run without asking" stored and checked.</summary>
public sealed class PythonScriptStoreTests : IDisposable
{
    private const string Source = "# /// script\n# dependencies = [\"pyserial>=3.5\"]\n# ///\nimport localmcp\n";

    private readonly TempSettings _temp = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string FilePath => Path.Combine(_temp.Paths.SettingsDirectory, JsonScriptLibrary.FileName);

    public void Dispose() => _temp.Dispose();

    private JsonScriptLibrary NewLibrary() => new(_temp.Paths, _time);

    private static SavedScript Python(string name = "read-sensor", string source = Source, bool runWithoutAsking = true) => new()
    {
        Name = name,
        Language = ScriptLanguage.Python,
        Source = source,
        Parameters = [new ScriptParameter("port", "COM port.")],
        RunWithoutAsking = runWithoutAsking,
        AllowWritesWithoutAsking = true,
    };

    [Fact]
    public async Task A_Python_script_round_trips_with_its_language_and_mark()
    {
        using (var library = NewLibrary())
        {
            await library.SaveAsync(Python(), Ct);
            await library.SaveAsync(new SavedScript { Name = "js", Source = "output(1)" }, Ct);
        }

        using var reopened = NewLibrary();
        var python = (await reopened.FindAsync("read-sensor", Ct))!;
        Assert.Equal(ScriptLanguage.Python, python.Language);
        Assert.True(python.RunWithoutAsking);
        Assert.True(python.AllowWritesWithoutAsking);
        Assert.Equal(Source, python.Source);
        var js = (await reopened.FindAsync("js", Ct))!;
        Assert.Equal(ScriptLanguage.JavaScript, js.Language);
        Assert.False(js.RunWithoutAsking);

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(FilePath, Ct));
        Assert.Equal(2, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        var stored = doc.RootElement.GetProperty("scripts").EnumerateArray().ToDictionary(s => s.GetProperty("name").GetString()!);
        Assert.Equal("Python", stored["read-sensor"].GetProperty("language").GetString());
        Assert.True(stored["read-sensor"].GetProperty("runWithoutAsking").GetBoolean());
        Assert.Equal("JavaScript", stored["js"].GetProperty("language").GetString());
    }

    [Fact]
    public async Task A_file_without_Python_scripts_stays_at_schema_version_1()
    {
        using var library = NewLibrary();
        await library.SaveAsync(Python(), Ct);
        await library.SaveAsync(new SavedScript { Name = "js", Source = "output(1)" }, Ct);
        await library.RemoveAsync((await library.FindAsync("read-sensor", Ct))!.Id, Ct);

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(FilePath, Ct));
        Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
    }

    [Fact]
    public async Task An_older_file_reads_as_JavaScript_without_the_mark()
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        await File.WriteAllTextAsync(
            FilePath,
            """{"schemaVersion": 1, "scripts": [{"id": "7f0c6c3e-8a39-4a8c-9a59-0d6f8a1c2b11", "name": "old", "source": "output(1)", "allowWritesWithoutAsking": true}]}""",
            Ct);

        using var library = NewLibrary();
        var script = Assert.Single(await library.ListAsync(Ct));

        Assert.Equal(ScriptLanguage.JavaScript, script.Language);
        Assert.False(script.RunWithoutAsking);
        Assert.True(script.AllowWritesWithoutAsking);
    }

    [Fact]
    public async Task The_language_is_read_in_any_case()
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        await File.WriteAllTextAsync(
            FilePath,
            """{"schemaVersion": 2, "scripts": [{"id": "7f0c6c3e-8a39-4a8c-9a59-0d6f8a1c2b11", "name": "p", "language": "python", "source": "print(1)"}]}""",
            Ct);

        using var library = NewLibrary();
        Assert.Equal(ScriptLanguage.Python, Assert.Single(await library.ListAsync(Ct)).Language);
    }

    [Fact]
    public async Task Run_without_asking_is_for_reviewed_Python_scripts_only()
    {
        using var library = NewLibrary();

        var js = await Assert.ThrowsAsync<LocalMcpException>(() => library.SaveAsync(new SavedScript { Name = "js", Source = "output(1)", RunWithoutAsking = true }, Ct));
        Assert.Equal(ErrorCode.Usage, js.Code);
        Assert.Contains("only Python scripts", js.Message, StringComparison.Ordinal);

        var review = await Assert.ThrowsAsync<LocalMcpException>(() => library.SaveAsync(Python() with { NeedsReview = true, EnabledForAgents = false }, Ct));
        Assert.Equal(ErrorCode.Usage, review.Code);
        Assert.Contains("needs review", review.Message, StringComparison.Ordinal);

        Assert.Empty(await library.ListAsync(Ct));
    }

    [Theory]
    [InlineData("# /// script\n# dependencies = [\"a\"]\n", "not well-formed")]
    [InlineData("# /// script\n# [tool.uv]\n# index-url = \"https://example.com\"\n# ///\n", "[tool.uv]")]
    [InlineData("# /// script\n# dependencies = [\"git+https://example.com/x.git\"]\n# ///\n", "PyPI")]
    public async Task A_Python_script_with_a_bad_PEP_723_block_is_refused(string source, string expected)
    {
        using var library = NewLibrary();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => library.SaveAsync(Python(source: source, runWithoutAsking: false), Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.StartsWith("Script 'read-sensor': ", ex.Message, StringComparison.Ordinal);
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);

        // The same text is no problem for a JavaScript script.
        await library.SaveAsync(new SavedScript { Name = "js", Source = source }, Ct);
    }

    [Fact]
    public async Task The_refusal_reads_in_Finnish_for_the_user()
    {
        using var library = NewLibrary();
        var before = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fi-FI");
        try
        {
            var ex = await Assert.ThrowsAsync<LocalMcpException>(() => library.SaveAsync(new SavedScript { Name = "js", Source = "x", RunWithoutAsking = true }, Ct));
            Assert.Contains("only Python scripts", ex.Message, StringComparison.Ordinal);
            Assert.Contains("vain Python-skriptit", CoreText.ForUser(ex), StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }

    [Fact]
    public void An_edit_of_the_code_clears_run_without_asking_unless_confirmed()
    {
        var stored = Python();

        // Unchanged code (line ends alone are no change) keeps the mark.
        Assert.True(SavedScriptEdits.ApplyEdit(stored, stored with { Description = "New words." }, confirmed: false).RunWithoutAsking);
        Assert.True(SavedScriptEdits.ApplyEdit(stored, stored with { Source = Source.ReplaceLineEndings("\r\n") }, confirmed: false).RunWithoutAsking);

        // Changed source or packages clear it, unless the user confirms again.
        var edited = stored with { Source = Source + "print(1)\n" };
        Assert.False(SavedScriptEdits.ApplyEdit(stored, edited, confirmed: false).RunWithoutAsking);
        Assert.True(SavedScriptEdits.ApplyEdit(stored, edited, confirmed: true).RunWithoutAsking);
        var packages = stored with { Source = Source.Replace("pyserial>=3.5", "pyserial>=3.4", StringComparison.Ordinal) };
        Assert.False(SavedScriptEdits.ApplyEdit(stored, packages, confirmed: false).RunWithoutAsking);

        // A new script needs the confirmation; a mark ticked on a script that had none too.
        Assert.False(SavedScriptEdits.ApplyEdit(null, stored, confirmed: false).RunWithoutAsking);
        Assert.True(SavedScriptEdits.ApplyEdit(null, stored, confirmed: true).RunWithoutAsking);
        Assert.False(SavedScriptEdits.ApplyEdit(stored with { RunWithoutAsking = false }, stored, confirmed: false).RunWithoutAsking);

        // Never for JavaScript or a script that needs review, confirmed or not.
        Assert.False(SavedScriptEdits.ApplyEdit(stored, stored with { Language = ScriptLanguage.JavaScript }, confirmed: true).RunWithoutAsking);
        Assert.False(SavedScriptEdits.ApplyEdit(stored, stored with { NeedsReview = true }, confirmed: true).RunWithoutAsking);

        // Nothing else changes.
        var cleared = SavedScriptEdits.ApplyEdit(stored, edited, confirmed: false);
        Assert.Equal(edited with { RunWithoutAsking = false }, cleared);
        Assert.True(cleared.AllowWritesWithoutAsking);
    }

    [Fact]
    public async Task A_cleared_edit_saves_and_reads_back_without_the_mark()
    {
        using var library = NewLibrary();
        await library.SaveAsync(Python(), Ct);
        var stored = (await library.FindAsync("read-sensor", Ct))!;

        await library.SaveAsync(SavedScriptEdits.ApplyEdit(stored, stored with { Source = Source + "print(2)\n" }, confirmed: false), Ct);

        using var reopened = NewLibrary();
        var script = (await reopened.FindAsync("read-sensor", Ct))!;
        Assert.False(script.RunWithoutAsking);
        Assert.EndsWith("print(2)\n", script.Source, StringComparison.Ordinal);
    }
}
