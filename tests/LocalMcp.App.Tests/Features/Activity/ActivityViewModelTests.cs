using System.Collections.Concurrent;
using LocalMcp.App.Features.Activity;
using LocalMcp.App.Features.Scripts;
using LocalMcp.App.Tests.Features.Scripts;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.App.Tests.Features.Activity;

public sealed class ActivityViewModelTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private readonly RecordingActivityLog _log = new();
    private readonly FakeTimeProvider _time = new(Now);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ActivityEntry Entry(
        TimeSpan ago,
        string client = "claude-code",
        string tool = "db_query",
        string? profile = "shop",
        string? statement = "SELECT 1",
        ErrorCode? error = null,
        string? parameters = null) => new()
        {
            Timestamp = Now - ago,
            Client = client,
            SessionId = "s1",
            Tool = tool,
            Profile = profile,
            Statement = statement,
            ParametersJson = parameters,
            Error = error,
            Message = error is null ? null : "failed",
            ElapsedMs = 5,
        };

    private async Task SeedAsync(params ActivityEntry[] entries)
    {
        foreach (var e in entries)
        {
            await _log.AppendAsync(e, Ct);
        }
    }

    [Fact]
    public async Task Load_lists_entries_in_the_time_range_newest_first()
    {
        await SeedAsync(
            Entry(TimeSpan.FromMinutes(5), statement: "SELECT 'recent'"),
            Entry(TimeSpan.FromHours(2), statement: "SELECT 'older'"),
            Entry(TimeSpan.FromDays(3), statement: "SELECT 'old'"));
        using var vm = new ActivityViewModel(_log, _time);

        await vm.LoadAsync();

        Assert.Equal("Last 24 hours", vm.SelectedTimeRange.Label);
        Assert.Equal(["SELECT 'recent'", "SELECT 'older'"], vm.Entries.Select(r => r.Statement));
        Assert.Equal(["claude-code"], vm.ClientOptions);

        vm.SelectedTimeRange = vm.TimeRanges.Single(r => r.Span is null);
        await vm.RefreshAsync();
        Assert.Equal(3, vm.Entries.Count);

        vm.SelectedTimeRange = vm.TimeRanges.Single(r => r.Label == "Last hour");
        await vm.RefreshAsync();
        Assert.Single(vm.Entries);
    }

    [Fact]
    public async Task Filters_are_passed_to_the_log()
    {
        await SeedAsync(
            Entry(TimeSpan.FromMinutes(1), client: "claude-desktop", statement: "SELECT * FROM orders"),
            Entry(TimeSpan.FromMinutes(2), tool: "db_exec", statement: "UPDATE orders SET x = 1", error: ErrorCode.ApprovalDenied),
            Entry(TimeSpan.FromMinutes(3), profile: "crm", statement: "SELECT * FROM leads"),
            Entry(TimeSpan.FromMinutes(4), tool: "db_tables", statement: null));
        using var vm = new ActivityViewModel(_log, _time);
        await vm.LoadAsync();
        Assert.Equal(4, vm.Entries.Count);
        Assert.Equal(["claude-code", "claude-desktop"], vm.ClientOptions);
        Assert.Equal(["crm", "shop"], vm.ProfileOptions);

        vm.ClientFilter = "claude-desktop";
        await vm.RefreshAsync();
        Assert.Equal(["SELECT * FROM orders"], vm.Entries.Select(r => r.Statement));

        vm.ClearFiltersCommand.Execute(null);
        vm.FailuresOnly = true;
        await vm.RefreshAsync();
        var failed = Assert.Single(vm.Entries);
        Assert.Equal("APPROVAL_DENIED", failed.Outcome);
        Assert.True(failed.IsFailure);

        vm.ClearFiltersCommand.Execute(null);
        vm.TextFilter = "ORDERS";
        await vm.RefreshAsync();
        Assert.Equal(2, vm.Entries.Count);

        vm.ClearFiltersCommand.Execute(null);
        vm.ProfileFilter = "crm";
        await vm.RefreshAsync();
        Assert.Equal(["SELECT * FROM leads"], vm.Entries.Select(r => r.Statement));

        vm.ClearFiltersCommand.Execute(null);
        vm.ToolFilter = "db_tables";
        await vm.RefreshAsync();
        Assert.Equal("db_tables", Assert.Single(vm.Entries).Tool);

        var filter = vm.CurrentFilter;
        Assert.Equal(Now - TimeSpan.FromDays(1), filter.From);
        Assert.Equal("db_tables", filter.Tool);
        Assert.Null(filter.Client);
    }

    [Fact]
    public async Task Changing_a_filter_refreshes_by_itself()
    {
        await SeedAsync(Entry(TimeSpan.FromMinutes(1)), Entry(TimeSpan.FromMinutes(2), error: ErrorCode.QueryError));
        using var vm = new ActivityViewModel(_log, _time);
        await vm.LoadAsync();

        vm.FailuresOnly = true;

        Assert.Single(vm.Entries);
    }

    [Fact]
    public async Task Appended_entries_show_up_live_when_they_match()
    {
        await SeedAsync(Entry(TimeSpan.FromMinutes(10), statement: "SELECT 'first'"));
        using var vm = new ActivityViewModel(_log, _time);
        await vm.LoadAsync();

        await _log.AppendAsync(Entry(TimeSpan.Zero, statement: "SELECT 'live'", client: "new-client"), Ct);

        Assert.Equal(["SELECT 'live'", "SELECT 'first'"], vm.Entries.Select(r => r.Statement));
        Assert.Contains("new-client", vm.ClientOptions);

        vm.FailuresOnly = true;
        await vm.RefreshAsync();
        await _log.AppendAsync(Entry(TimeSpan.Zero, statement: "SELECT 'ok'"), Ct);
        await _log.AppendAsync(Entry(TimeSpan.Zero, statement: "SELECT 'bad'", error: ErrorCode.Timeout), Ct);
        Assert.Equal(["SELECT 'bad'"], vm.Entries.Select(r => r.Statement));
    }

    [Fact]
    public async Task Appended_entries_are_marshalled_to_the_ui_context()
    {
        var ui = new QueueSynchronizationContext();
        ActivityViewModel vm;
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(ui);
        try
        {
            vm = new ActivityViewModel(_log, _time);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        using (vm)
        {
            await vm.LoadAsync();

            // The log raises the event on the appending thread.
            await Task.Run(() => _log.AppendAsync(Entry(TimeSpan.Zero, statement: "SELECT 'bg'"), Ct), Ct);

            Assert.Empty(vm.Entries);
            Assert.Equal(1, ui.Pending);

            ui.RunAll();

            Assert.Equal("SELECT 'bg'", Assert.Single(vm.Entries).Statement);
        }
    }

    [Fact]
    public async Task Stopped_view_model_ignores_appends()
    {
        var vm = new ActivityViewModel(_log, _time);
        await vm.LoadAsync();
        vm.Dispose();

        await _log.AppendAsync(Entry(TimeSpan.Zero), Ct);

        Assert.Empty(vm.Entries);

        vm.StartListening();
        await _log.AppendAsync(Entry(TimeSpan.Zero), Ct);
        Assert.Single(vm.Entries);
        vm.Dispose();
    }

    [Fact]
    public async Task Details_show_full_statement_and_parameters()
    {
        var statement = "UPDATE orders\nSET status = ?\nWHERE id = ?";
        await SeedAsync(Entry(TimeSpan.FromMinutes(1), tool: "db_exec", statement: statement, parameters: "[\"shipped\",42]"));
        using var vm = new ActivityViewModel(_log, _time);
        await vm.LoadAsync();

        vm.SelectedEntry = vm.Entries[0];

        Assert.Equal(statement, vm.SelectedEntry.Statement);
        Assert.Equal("UPDATE orders SET status = ? WHERE id = ?", vm.SelectedEntry.StatementPreview);
        Assert.Contains("\"shipped\"", vm.SelectedEntry.Parameters, StringComparison.Ordinal);
        Assert.Contains("42", vm.SelectedEntry.Parameters, StringComparison.Ordinal);
        Assert.Contains('\n', vm.SelectedEntry.Parameters);

        // The selection survives a refresh.
        await vm.RefreshAsync();
        Assert.Equal(vm.Entries[0], vm.SelectedEntry);
        Assert.False(vm.SelectedEntry!.HasArguments);
        Assert.Equal(string.Empty, vm.SelectedEntry.Arguments);
    }

    [Fact]
    public async Task Details_show_the_arguments_as_indented_json()
    {
        await SeedAsync(
            Entry(TimeSpan.FromMinutes(1), tool: "workspace_load", statement: "SELECT * FROM orders", parameters: "[5]")
                with { ArgumentsJson = """{"table":"tilaukset_ä","replace":true}""" });
        using var vm = new ActivityViewModel(_log, _time);
        await vm.LoadAsync();

        vm.SelectedEntry = vm.Entries[0];

        Assert.True(vm.SelectedEntry.HasArguments);
        Assert.Equal("{\n  \"table\": \"tilaukset_ä\",\n  \"replace\": true\n}", vm.SelectedEntry.Arguments.ReplaceLineEndings("\n"));
        Assert.Equal("table: tilaukset_ä, replace: true", vm.SelectedEntry.ArgumentsPreview);

        // A statement is what the list shows; the arguments stay in the details.
        Assert.Equal("SELECT * FROM orders", vm.SelectedEntry.StatementPreview);
        Assert.Equal("[\n  5\n]", vm.SelectedEntry.Parameters.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void The_list_shows_the_arguments_briefly_when_there_is_no_statement()
    {
        var describe = new ActivityRow(Entry(TimeSpan.Zero, tool: "db_describe", statement: null) with { ArgumentsJson = """{"table":"orders"}""" });
        var import = new ActivityRow(Entry(TimeSpan.Zero, tool: "workspace_import", statement: null)
            with { ArgumentsJson = """{"path":"inbox/a.csv","table":"orders","max_entries":5,"nested":{"a":[1,"b"]}}""" });
        var broken = new ActivityRow(Entry(TimeSpan.Zero, statement: "") with { ArgumentsJson = "not json" });
        var longPath = new ActivityRow(Entry(TimeSpan.Zero, statement: null) with { ArgumentsJson = $$"""{"path":"{{new string('p', 300)}}"}""" });
        var none = new ActivityRow(Entry(TimeSpan.Zero, tool: "list_profiles", statement: null));

        Assert.Equal("table: orders", describe.StatementPreview);
        Assert.Equal("""path: inbox/a.csv, table: orders, max_entries: 5, nested: {"a":[1,"b"]}""", import.StatementPreview);
        Assert.Equal("not json", broken.StatementPreview);
        Assert.Equal("not json", broken.Arguments);
        Assert.Equal(160, longPath.StatementPreview.Length);
        Assert.EndsWith("...", longPath.StatementPreview, StringComparison.Ordinal);
        Assert.Equal(string.Empty, none.StatementPreview);
        Assert.False(none.HasArguments);
    }

    [Fact]
    public void Matches_follows_the_filter_fields()
    {
        var e = Entry(TimeSpan.FromMinutes(1), statement: "select * from Orders");
        Assert.True(ActivityViewModel.Matches(new ActivityFilter(), e));
        Assert.True(ActivityViewModel.Matches(new ActivityFilter { Text = "ORDERS", Client = "CLAUDE-CODE" }, e));
        Assert.False(ActivityViewModel.Matches(new ActivityFilter { From = Now }, e));
        Assert.False(ActivityViewModel.Matches(new ActivityFilter { To = Now - TimeSpan.FromHours(1) }, e));
        Assert.False(ActivityViewModel.Matches(new ActivityFilter { FailuresOnly = true }, e));
        Assert.False(ActivityViewModel.Matches(new ActivityFilter { Profile = "crm" }, e));
    }

    [Fact]
    public void The_text_filter_of_live_entries_matches_the_arguments_too()
    {
        var describe = Entry(TimeSpan.FromMinutes(1), tool: "db_describe", statement: null) with { ArgumentsJson = """{"table":"Tilaukset"}""" };

        Assert.True(ActivityViewModel.Matches(new ActivityFilter { Text = "tilaukset" }, describe));
        Assert.False(ActivityViewModel.Matches(new ActivityFilter { Text = "orders" }, describe));
    }

    [Fact]
    public async Task Save_as_script_opens_the_scripts_page_with_the_run_js_source()
    {
        const string source = "const rows = open('shop').query('SELECT id FROM orders WHERE total > ?', [args[0]]);\noutput(rows.length);";
        await SeedAsync(Entry(TimeSpan.FromMinutes(1), tool: "run_js", profile: null, statement: source, parameters: "[100]"));
        var library = new InMemoryScriptLibrary();
        var confirm = new RecordingConfirmation();
        var page = new FakeScriptsPage(library, confirm);
        var handoff = new ScriptDraftHandoff(page);
        page.Handoff = handoff;
        using var vm = new ActivityViewModel(_log, _time, handoff);
        await vm.LoadAsync();

        Assert.False(vm.CanSaveSelectedAsScript);
        Assert.False(vm.SaveAsScriptCommand.CanExecute(null));

        vm.SelectedEntry = vm.Entries.Single();
        Assert.True(vm.CanSaveSelectedAsScript);
        Assert.True(vm.SaveAsScriptCommand.CanExecute(null));

        vm.SaveAsScriptCommand.Execute(null);

        Assert.Equal(1, page.Shown);
        Assert.Null(vm.ErrorMessage);
        var editor = page.Page!.Editor!;
        Assert.True(editor.IsNew);
        Assert.Equal(source, editor.Source);
        Assert.Equal(string.Empty, editor.Name);
        Assert.False(editor.AllowWritesWithoutAsking);
        Assert.Empty(editor.Parameters);
        Assert.Null(handoff.TakePending());
        Assert.Empty(await library.ListAsync(Ct));
    }

    [Fact]
    public async Task Save_as_script_is_offered_only_for_run_js_entries_with_a_source()
    {
        await SeedAsync(
            Entry(TimeSpan.FromMinutes(1), tool: "db_query", statement: "SELECT 1"),
            Entry(TimeSpan.FromMinutes(2), tool: "run_js/query", statement: "SELECT id FROM orders"),
            Entry(TimeSpan.FromMinutes(3), tool: "db_exec", statement: "UPDATE orders SET x = 1"),
            Entry(TimeSpan.FromMinutes(4), tool: "run_js", statement: null),
            Entry(TimeSpan.FromMinutes(5), tool: "RUN_JS", statement: "output(1);"),
            Entry(TimeSpan.FromMinutes(6), tool: "run_js", statement: "output(1);", error: ErrorCode.ScriptError));
        var page = new FakeScriptsPage(new InMemoryScriptLibrary(), new RecordingConfirmation());
        var handoff = new ScriptDraftHandoff(page);
        page.Handoff = handoff;
        using var vm = new ActivityViewModel(_log, _time, handoff);
        await vm.LoadAsync();

        var offered = new List<string>();
        foreach (var row in vm.Entries)
        {
            vm.SelectedEntry = row;
            Assert.Equal(vm.CanSaveSelectedAsScript, vm.SaveAsScriptCommand.CanExecute(null));
            if (vm.CanSaveSelectedAsScript)
            {
                offered.Add(row.Tool);
            }
            else
            {
                vm.SaveAsScriptCommand.Execute(null);
            }
        }

        // A failed run_js call can be saved too: the user may fix the source before saving.
        Assert.Equal(["run_js"], offered);
        Assert.Equal(0, page.Shown);
    }

    [Fact]
    public async Task Save_as_script_is_not_offered_without_the_scripts_page()
    {
        await SeedAsync(Entry(TimeSpan.FromMinutes(1), tool: "run_js", statement: "output(1);"));
        using var vm = new ActivityViewModel(_log, _time);
        await vm.LoadAsync();

        vm.SelectedEntry = vm.Entries.Single();

        Assert.True(vm.SelectedEntry.CanSaveAsScript);
        Assert.False(vm.CanSaveSelectedAsScript);
        Assert.False(vm.SaveAsScriptCommand.CanExecute(null));
    }

    [Fact]
    public async Task Save_as_script_reports_a_page_that_cannot_be_shown()
    {
        await SeedAsync(Entry(TimeSpan.FromMinutes(1), tool: "run_js", statement: "output(1);"));
        var page = new FakeScriptsPage(new InMemoryScriptLibrary(), new RecordingConfirmation()) { Available = false };
        using var vm = new ActivityViewModel(_log, _time, new ScriptDraftHandoff(page));
        await vm.LoadAsync();
        vm.SelectedEntry = vm.Entries.Single();

        vm.SaveAsScriptCommand.Execute(null);

        Assert.Equal("The Scripts page could not be opened.", vm.ErrorMessage);
    }

    /// <summary>A UI-thread stand-in: posts are queued until the test pumps them.</summary>
    private sealed class QueueSynchronizationContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();

        public int Pending => _queue.Count;

        public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));

        public void RunAll()
        {
            while (_queue.TryDequeue(out var item))
            {
                item.Callback(item.State);
            }
        }
    }
}
