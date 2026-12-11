using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Scripts;
using LocalMcp.Core.Tests.Profiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.Core.Tests.Scripts;

public sealed class JsonScriptLibraryTests : IDisposable
{
    private const string Id1 = "7f0c6c3e-8a39-4a8c-9a59-0d6f8a1c2b11";
    private const string Id2 = "7f0c6c3e-8a39-4a8c-9a59-0d6f8a1c2b12";

    private static readonly DateTimeOffset Start = new(2026, 12, 10, 8, 30, 0, TimeSpan.Zero);

    private readonly TempSettings _temp = new();
    private readonly FakeTimeProvider _time = new(Start);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string FilePath => Path.Combine(_temp.Paths.SettingsDirectory, JsonScriptLibrary.FileName);

    public void Dispose() => _temp.Dispose();

    private JsonScriptLibrary NewLibrary() => new(_temp.Paths, _time);

    private static SavedScript Script(string name = "monthly-sales", string source = "output(args[0])") => new()
    {
        Name = name,
        Description = "Sales per month between two dates. Returns [{month, total}].",
        Source = source,
        Parameters =
        [
            new ScriptParameter("from", "First day, YYYY-MM-DD."),
            new ScriptParameter("to_date", "Last day, YYYY-MM-DD."),
            new ScriptParameter("limit", "Most months to return.", Required: false),
        ],
        AllowWritesWithoutAsking = true,
        EnabledForAgents = false,
    };

    /// <summary>Records compare their parameter lists by reference; this compares them by value.</summary>
    private static void AssertSame(SavedScript expected, SavedScript actual)
    {
        IReadOnlyList<ScriptParameter> none = Array.Empty<ScriptParameter>();
        Assert.Equal(expected with { Parameters = none }, actual with { Parameters = none });
        Assert.Equal(expected.Parameters, actual.Parameters);
    }

    [Fact]
    public async Task Missing_file_means_no_scripts_and_is_not_created()
    {
        using var library = NewLibrary();
        Assert.Empty(await library.ListAsync(Ct));
        Assert.Null(await library.FindAsync("anything", Ct));
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task Scripts_round_trip_through_the_file_with_updated_set_from_the_clock()
    {
        var sales = Script();
        var plain = new SavedScript { Name = "a.b_c-1", Source = "output(1)" };

        using (var library = NewLibrary())
        {
            await library.SaveAsync(sales, Ct);
            _time.Advance(TimeSpan.FromMinutes(5));
            await library.SaveAsync(plain, Ct);
        }

        using var reopened = NewLibrary();
        var list = await reopened.ListAsync(Ct);
        Assert.Equal(["a.b_c-1", "monthly-sales"], list.Select(s => s.Name));
        AssertSame(plain with { Updated = Start + TimeSpan.FromMinutes(5) }, list[0]);
        AssertSame(sales with { Updated = Start }, list[1]);
        Assert.True(list[0].EnabledForAgents);
        Assert.False(list[0].AllowWritesWithoutAsking);
        Assert.Empty(list[0].Parameters);
    }

    [Fact]
    public async Task File_has_a_schema_version_and_camel_case_fields()
    {
        using var library = NewLibrary();
        await library.SaveAsync(Script(), Ct);

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(FilePath, Ct));
        Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        var s = doc.RootElement.GetProperty("scripts")[0];
        Assert.Equal("monthly-sales", s.GetProperty("name").GetString());
        Assert.Equal("output(args[0])", s.GetProperty("source").GetString());
        Assert.True(s.GetProperty("allowWritesWithoutAsking").GetBoolean());
        Assert.False(s.GetProperty("enabledForAgents").GetBoolean());
        Assert.False(s.GetProperty("parameters")[2].GetProperty("required").GetBoolean());
    }

    [Fact]
    public async Task Find_is_case_insensitive_and_returns_disabled_scripts()
    {
        using var library = NewLibrary();
        await library.SaveAsync(Script(), Ct);

        var found = await library.FindAsync("MONTHLY-Sales", Ct);
        Assert.NotNull(found);
        Assert.False(found.EnabledForAgents);
        Assert.Null(await library.FindAsync("monthly", Ct));
    }

    [Fact]
    public async Task Save_updates_by_id_and_rename_keeps_identity()
    {
        using var library = NewLibrary();
        var script = Script();
        await library.SaveAsync(script, Ct);
        _time.Advance(TimeSpan.FromHours(1));

        await library.SaveAsync(script with { Name = "renamed", Source = "output(2)" }, Ct);

        var saved = Assert.Single(await library.ListAsync(Ct));
        Assert.Equal(script.Id, saved.Id);
        Assert.Equal("renamed", saved.Name);
        Assert.Equal("output(2)", saved.Source);
        Assert.Equal(Start + TimeSpan.FromHours(1), saved.Updated);
    }

    [Fact]
    public async Task Updated_given_by_the_caller_is_replaced()
    {
        using var library = NewLibrary();
        await library.SaveAsync(Script() with { Updated = new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero) }, Ct);
        Assert.Equal(Start, Assert.Single(await library.ListAsync(Ct)).Updated);
    }

    [Theory]
    [InlineData("monthly-sales")]
    [InlineData("MONTHLY-SALES")]
    public async Task Duplicate_name_in_any_case_is_USAGE_and_nothing_changes(string name)
    {
        using var library = NewLibrary();
        await library.SaveAsync(Script(), Ct);
        var before = await File.ReadAllBytesAsync(FilePath, Ct);
        var changes = 0;
        library.Changed += (_, _) => changes++;

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => library.SaveAsync(Script(name), Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("already exists", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, changes);
        Assert.Single(await library.ListAsync(Ct));
        Assert.Equal(before, await File.ReadAllBytesAsync(FilePath, Ct));
    }

    private static readonly Dictionary<string, Func<SavedScript>> Invalid = new()
    {
        ["no id"] = () => Script() with { Id = Guid.Empty },
        ["empty name"] = () => Script(""),
        ["space in name"] = () => Script("monthly sales"),
        ["slash in name"] = () => Script("a/b"),
        ["non-ASCII letter in name"] = () => Script("myynti-ä"),
        ["name without a letter or digit"] = () => Script("._-"),
        ["name of 65 characters"] = () => Script(new string('a', 65)),
        ["empty source"] = () => Script(source: ""),
        ["blank source"] = () => Script(source: "  \n\t "),
        ["long description"] = () => Script() with { Description = new string('d', ScriptValidator.MaxDescriptionLength + 1) },
        ["empty parameter name"] = () => Script() with { Parameters = [new ScriptParameter("", "x")] },
        ["dash in parameter name"] = () => Script() with { Parameters = [new ScriptParameter("from-date", "x")] },
        ["dot in parameter name"] = () => Script() with { Parameters = [new ScriptParameter("a.b", "x")] },
        ["parameter name of 65 characters"] = () => Script() with { Parameters = [new ScriptParameter(new string('p', 65), "x")] },
        ["duplicate parameter names"] = () => Script() with { Parameters = [new ScriptParameter("from", "x"), new ScriptParameter("FROM", "y")] },
        ["long parameter description"] = () => Script() with { Parameters = [new ScriptParameter("p", new string('d', ScriptValidator.MaxParameterDescriptionLength + 1))] },
        ["null parameter"] = () => Script() with { Parameters = [null!] },
        ["null parameter list"] = () => Script() with { Parameters = null! },
    };

    public static TheoryData<string> InvalidCases() => new(Invalid.Keys);

    [Theory]
    [MemberData(nameof(InvalidCases))]
    public async Task Invalid_script_is_USAGE_before_touching_the_file(string why)
    {
        var script = Invalid[why]();
        using var library = NewLibrary();
        var changes = 0;
        library.Changed += (_, _) => changes++;

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => library.SaveAsync(script, Ct));

        Assert.True(ex.Code == ErrorCode.Usage, why);
        Assert.False(File.Exists(FilePath), why);
        Assert.Equal(0, changes);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("9")]
    [InlineData("a.b-c_d")]
    [InlineData("_x")]
    public async Task Valid_names_are_accepted(string name)
    {
        using var library = NewLibrary();
        await library.SaveAsync(Script(name) with { Parameters = [new ScriptParameter("A_1", "x"), new ScriptParameter(new string('p', 64), "y")] }, Ct);
        Assert.Equal(name, Assert.Single(await library.ListAsync(Ct)).Name);
    }

    [Fact]
    public async Task Null_descriptions_are_stored_as_empty()
    {
        using var library = NewLibrary();
        await library.SaveAsync(Script() with { Description = null!, Parameters = [new ScriptParameter("p", null!)] }, Ct);

        using var reopened = NewLibrary();
        var saved = Assert.Single(await reopened.ListAsync(Ct));
        Assert.Equal(string.Empty, saved.Description);
        Assert.Equal(string.Empty, saved.Parameters[0].Description);
    }

    [Fact]
    public async Task A_parameter_list_changed_after_saving_does_not_change_the_stored_script()
    {
        using var library = NewLibrary();
        var parameters = new List<ScriptParameter> { new("p", "x") };
        await library.SaveAsync(Script() with { Parameters = parameters }, Ct);

        parameters.Add(new ScriptParameter("q", "y"));

        Assert.Single(Assert.Single(await library.ListAsync(Ct)).Parameters);
    }

    [Fact]
    public async Task Remove_deletes_and_raises_changed_only_when_something_was_removed()
    {
        using var library = NewLibrary();
        var script = Script();
        await library.SaveAsync(script, Ct);
        var changes = 0;
        library.Changed += (_, _) => changes++;

        await library.RemoveAsync(Guid.NewGuid(), Ct);
        Assert.Equal(0, changes);

        await library.RemoveAsync(script.Id, Ct);
        Assert.Equal(1, changes);
        Assert.Empty(await library.ListAsync(Ct));

        using var reopened = NewLibrary();
        Assert.Empty(await reopened.ListAsync(Ct));
    }

    [Fact]
    public async Task Changed_is_raised_after_the_lock_is_released_with_the_new_state_visible()
    {
        using var library = NewLibrary();
        var seen = new List<Task<IReadOnlyList<SavedScript>>>();
        library.Changed += (sender, _) =>
        {
            Assert.Same(library, sender);

            // Would never complete if the store still held its lock.
            seen.Add(library.ListAsync(Ct));
        };

        await library.SaveAsync(Script("a"), Ct);
        await library.SaveAsync(Script("b"), Ct);
        var b = (await library.FindAsync("b", Ct))!;
        await library.RemoveAsync(b.Id, Ct);

        Assert.Equal(3, seen.Count);
        Assert.All(seen, t => Assert.True(t.IsCompletedSuccessfully));
        Assert.Equal([1, 2, 1], (await Task.WhenAll(seen)).Select(l => l.Count));
    }

    [Fact]
    public async Task Concurrent_saves_are_all_kept()
    {
        using var library = NewLibrary();
        var scripts = Enumerable.Range(0, 40).Select(i => Script($"s{i:00}")).ToList();
        await Task.WhenAll(scripts.Select(s => Task.Run(() => library.SaveAsync(s, Ct), Ct)));

        using var reopened = NewLibrary();
        Assert.Equal(scripts.Select(s => s.Id).Order(), (await reopened.ListAsync(Ct)).Select(s => s.Id).Order());
        Assert.Equal([JsonScriptLibrary.FileName], Directory.GetFiles(_temp.Paths.SettingsDirectory).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("{ this is not json")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"schemaVersion\": 3, \"scripts\": []}")]
    [InlineData("{\"schemaVersion\": 1, \"scripts\": [null]}")]
    [InlineData("{\"schemaVersion\": 2, \"scripts\": [{\"id\": \"" + Id1 + "\", \"name\": \"a\", \"language\": \"Ruby\", \"source\": \"x\"}]}")]
    [InlineData("{\"schemaVersion\": 1, \"scripts\": [{\"id\": \"" + Id1 + "\", \"source\": \"output(1)\"}]}")]
    [InlineData("{\"schemaVersion\": 1, \"scripts\": [{\"id\": \"" + Id1 + "\", \"name\": \"a\"}]}")]
    [InlineData("{\"schemaVersion\": 1, \"scripts\": [{\"name\": \"a\", \"source\": \"output(1)\"}]}")]
    [InlineData("{\"schemaVersion\": 1, \"scripts\": [{\"id\": \"" + Id1 + "\", \"name\": \"a b\", \"source\": \"output(1)\"}]}")]
    [InlineData("{\"schemaVersion\": 1, \"scripts\": [{\"id\": \"" + Id1 + "\", \"name\": \"a\", \"source\": \" \"}]}")]
    [InlineData("{\"schemaVersion\": 1, \"scripts\": [{\"id\": \"" + Id1 + "\", \"name\": \"a\", \"source\": \"x\", \"parameters\": [{\"description\": \"no name\"}]}]}")]
    [InlineData("{\"schemaVersion\": 1, \"scripts\": [{\"id\": \"" + Id1 + "\", \"name\": \"a\", \"source\": \"x\", \"parameters\": [{\"name\": \"p\"}, {\"name\": \"P\"}]}]}")]
    [InlineData("{\"schemaVersion\": 1, \"scripts\": [{\"id\": \"" + Id1 + "\", \"name\": \"a\", \"source\": \"x\"}, {\"id\": \"" + Id2 + "\", \"name\": \"A\", \"source\": \"y\"}]}")]
    [InlineData("{\"schemaVersion\": 1, \"scripts\": [{\"id\": \"" + Id1 + "\", \"name\": \"a\", \"source\": \"x\"}, {\"id\": \"" + Id1 + "\", \"name\": \"b\", \"source\": \"y\"}]}")]
    public async Task Unusable_file_fails_clearly_and_is_never_overwritten(string content)
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        await File.WriteAllTextAsync(FilePath, content, Ct);

        using var library = NewLibrary();
        var list = await Assert.ThrowsAsync<LocalMcpException>(() => library.ListAsync(Ct));
        Assert.Equal(ErrorCode.Internal, list.Code);
        Assert.Contains(FilePath, list.Message, StringComparison.Ordinal);
        Assert.Contains("left unchanged", list.Message, StringComparison.Ordinal);

        Assert.Equal(ErrorCode.Internal, (await Assert.ThrowsAsync<LocalMcpException>(() => library.SaveAsync(Script(), Ct))).Code);
        Assert.Equal(ErrorCode.Internal, (await Assert.ThrowsAsync<LocalMcpException>(() => library.RemoveAsync(Guid.NewGuid(), Ct))).Code);
        Assert.Equal(ErrorCode.Internal, (await Assert.ThrowsAsync<LocalMcpException>(() => library.FindAsync("a", Ct))).Code);
        Assert.Equal(content, await File.ReadAllTextAsync(FilePath, Ct));
    }

    [Fact]
    public async Task Newer_file_names_the_schema_versions()
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        await File.WriteAllTextAsync(FilePath, "{\"schemaVersion\": 7, \"scripts\": []}", Ct);

        using var library = NewLibrary();
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => library.ListAsync(Ct));
        Assert.Contains("newer version", ex.Message, StringComparison.Ordinal);
        Assert.Contains("schema version 7", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Loading_is_retried_after_the_user_fixes_the_file()
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        await File.WriteAllTextAsync(FilePath, "garbage", Ct);
        using var library = NewLibrary();
        await Assert.ThrowsAsync<LocalMcpException>(() => library.ListAsync(Ct));

        File.Delete(FilePath);
        Assert.Empty(await library.ListAsync(Ct));
    }

    [Fact]
    public async Task Hand_written_file_with_comments_and_defaults_loads()
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        await File.WriteAllTextAsync(FilePath, """
            {
              // written by hand
              "schemaVersion": 1,
              "scripts": [
                { "id": "7f0c6c3e-8a39-4a8c-9a59-0d6f8a1c2b11", "name": "totals", "source": "output(1)",
                  "parameters": [ { "name": "from" }, ], },
              ],
            }
            """, Ct);

        using var library = NewLibrary();
        var s = Assert.Single(await library.ListAsync(Ct));
        Assert.Equal("totals", s.Name);
        Assert.Equal(string.Empty, s.Description);
        Assert.True(s.EnabledForAgents);
        Assert.False(s.AllowWritesWithoutAsking);
        Assert.Equal(new ScriptParameter("from", string.Empty, Required: true), Assert.Single(s.Parameters));
    }

    [Fact]
    public async Task Cancelled_save_leaves_library_and_file_unchanged()
    {
        using var library = NewLibrary();
        await library.SaveAsync(Script("a"), Ct);
        var before = await File.ReadAllBytesAsync(FilePath, Ct);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => library.SaveAsync(Script("b"), cts.Token));

        Assert.Single(await library.ListAsync(Ct));
        Assert.Equal(before, await File.ReadAllBytesAsync(FilePath, Ct));
    }

    [Fact]
    public void Module_registers_the_library_and_respects_earlier_registrations()
    {
        var services = new ServiceCollection()
            .AddSingleton(_temp.Paths)
            .AddSingleton<TimeProvider>(_time)
            .AddServiceModules(typeof(ServiceModules).Assembly);
        using (var provider = services.BuildServiceProvider())
        {
            var library = Assert.IsType<JsonScriptLibrary>(provider.GetRequiredService<IScriptLibrary>());
            Assert.Equal(FilePath, library.FilePath);
        }

        var replaced = new LocalMcp.Testing.InMemoryScriptLibrary();
        var custom = new ServiceCollection()
            .AddSingleton<IScriptLibrary>(replaced)
            .AddServiceModules(typeof(ServiceModules).Assembly);
        using var customProvider = custom.BuildServiceProvider();
        Assert.Same(replaced, customProvider.GetRequiredService<IScriptLibrary>());
    }
}
