using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Scripts;
using LocalMcp.Core.Tests.Profiles;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.Core.Tests.Scripts;

/// <summary>WP 7C: <see cref="SavedScript.NeedsReview"/> in <c>scripts.json</c> and the store's rule for it.</summary>
public sealed class NeedsReviewTests : IDisposable
{
    private const string Id1 = "7f0c6c3e-8a39-4a8c-9a59-0d6f8a1c2b11";

    private readonly TempSettings _temp = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 10, 8, 30, 0, TimeSpan.Zero));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string FilePath => Path.Combine(_temp.Paths.SettingsDirectory, JsonScriptLibrary.FileName);

    public void Dispose() => _temp.Dispose();

    private JsonScriptLibrary NewLibrary() => new(_temp.Paths, _time);

    private static SavedScript Imported(string name = "from_package") => new()
    {
        Name = name,
        Source = "output(open('crm').query('select 1'))",
        EnabledForAgents = false,
        NeedsReview = true,
    };

    private async Task WriteFileAsync(string scriptJson)
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        await File.WriteAllTextAsync(FilePath, $$"""{ "schemaVersion": 1, "scripts": [ {{scriptJson}} ] }""", Ct);
    }

    [Fact]
    public async Task The_flag_round_trips_through_the_file()
    {
        var unreviewed = Imported();
        var reviewed = new SavedScript { Name = "mine", Source = "output(1)" };
        using (var library = NewLibrary())
        {
            await library.SaveAsync(unreviewed, Ct);
            await library.SaveAsync(reviewed, Ct);
        }

        using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(FilePath, Ct)))
        {
            var scripts = doc.RootElement.GetProperty("scripts").EnumerateArray().ToDictionary(s => s.GetProperty("name").GetString()!);
            Assert.True(scripts["from_package"].GetProperty("needsReview").GetBoolean());
            Assert.False(scripts["mine"].GetProperty("needsReview").GetBoolean());
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        }

        using var reopened = NewLibrary();
        var loaded = (await reopened.ListAsync(Ct)).ToDictionary(s => s.Name);
        Assert.True(loaded["from_package"].NeedsReview);
        Assert.False(loaded["from_package"].EnabledForAgents);
        Assert.False(loaded["mine"].NeedsReview);
        Assert.True(loaded["mine"].EnabledForAgents);
    }

    [Fact]
    public async Task A_file_written_before_the_flag_existed_reads_as_reviewed()
    {
        await WriteFileAsync($$"""{ "id": "{{Id1}}", "name": "totals", "source": "output(1)", "enabledForAgents": true }""");

        using var library = NewLibrary();
        var script = Assert.Single(await library.ListAsync(Ct));

        Assert.False(script.NeedsReview);
        Assert.True(script.EnabledForAgents);
    }

    [Fact]
    public async Task Storing_a_script_that_needs_review_as_enabled_is_USAGE_and_changes_nothing()
    {
        using var library = NewLibrary();
        var changed = 0;
        library.Changed += (_, _) => changed++;

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => library.SaveAsync(Imported() with { EnabledForAgents = true }, Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("needs review", ex.Message, StringComparison.Ordinal);
        Assert.Contains("from_package", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(FilePath));
        Assert.Equal(0, changed);

        // An existing unreviewed script cannot be switched on either: it stays as it was.
        var stored = Imported();
        await library.SaveAsync(stored, Ct);
        await Assert.ThrowsAsync<LocalMcpException>(() => library.SaveAsync(stored with { EnabledForAgents = true }, Ct));
        var after = Assert.Single(await library.ListAsync(Ct));
        Assert.True(after.NeedsReview);
        Assert.False(after.EnabledForAgents);
    }

    [Fact]
    public async Task Clearing_the_flag_lets_the_script_be_enabled()
    {
        using var library = NewLibrary();
        var stored = Imported();
        await library.SaveAsync(stored, Ct);

        await library.SaveAsync(stored with { NeedsReview = false, EnabledForAgents = true }, Ct);

        using var reopened = NewLibrary();
        var script = Assert.Single(await reopened.ListAsync(Ct));
        Assert.False(script.NeedsReview);
        Assert.True(script.EnabledForAgents);
    }

    [Fact]
    public async Task A_hand_edited_file_with_both_flags_still_loads_and_keeps_them()
    {
        // The store refuses to write this; a file edited by hand may still hold it. The file
        // stays usable and the server hides the script (tested in the server's Library tests).
        await WriteFileAsync($$"""{ "id": "{{Id1}}", "name": "sneaky", "source": "output(1)", "enabledForAgents": true, "needsReview": true }""");

        using var library = NewLibrary();
        var script = Assert.Single(await library.ListAsync(Ct));

        Assert.True(script.NeedsReview);
        Assert.True(script.EnabledForAgents);
    }
}
