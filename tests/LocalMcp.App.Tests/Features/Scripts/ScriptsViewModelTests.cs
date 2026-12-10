using System.Globalization;
using System.Windows.Controls;
using LocalMcp.App.Features.Activity;
using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Features.Scripts;
using LocalMcp.App.Tests.Features.Profiles;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.App.Tests.Features.Scripts;

[EnglishUi]
public sealed class ScriptsViewModelTests
{
    private const string WritingSource = "const db = open('shop');\ndb.exec('UPDATE orders SET status = ? WHERE id = ?', [args[1], args[0]]);";

    private readonly RecordingConfirmation _confirm = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SavedScript Script(
        string name,
        string source = "output(1);",
        bool allowWrites = false,
        bool enabled = true,
        string description = "",
        params ScriptParameter[] parameters) => new()
        {
            Name = name,
            Source = source,
            AllowWritesWithoutAsking = allowWrites,
            EnabledForAgents = enabled,
            Description = description,
            Parameters = parameters,
            Updated = new DateTimeOffset(2026, 12, 1, 8, 30, 0, TimeSpan.Zero),
        };

    private ScriptsViewModel NewViewModel(IScriptLibrary library) => new(library, _confirm);

    private async Task<(ScriptsViewModel Page, ScriptEditorViewModel Editor)> OpenAsync(IScriptLibrary library, string name)
    {
        var vm = NewViewModel(library);
        await vm.LoadAsync();
        vm.SelectedScript = vm.Scripts.Single(s => s.Name == name);
        return (vm, vm.Editor!);
    }

    [Fact]
    public async Task Load_lists_scripts_with_their_markers()
    {
        var library = new InMemoryScriptLibrary(
            Script("monthly-totals", description: "Order totals per month.\nArgs: year."),
            Script("fix-status", WritingSource, allowWrites: true),
            Script("old-report", enabled: false));
        var vm = NewViewModel(library);

        await vm.LoadAsync();

        Assert.Null(vm.ErrorMessage);
        Assert.Equal(["fix-status", "monthly-totals", "old-report"], vm.Scripts.Select(s => s.Name));
        var totals = vm.Scripts[1];
        Assert.Equal("Order totals per month.", totals.DescriptionPreview);
        Assert.True(totals.EnabledForAgents);
        Assert.False(totals.AllowWritesWithoutAsking);
        Assert.Equal("Updated " + totals.Script.Updated.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), totals.UpdatedText);
        Assert.True(vm.Scripts[0].AllowWritesWithoutAsking);
        Assert.False(vm.Scripts[2].EnabledForAgents);
        Assert.Null(vm.Editor);
    }

    [Fact]
    public async Task Load_failure_is_shown_instead_of_the_list()
    {
        var vm = NewViewModel(new FailingScriptLibrary(new LocalMcpException(ErrorCode.Internal, "scripts.json is not valid JSON.")));

        await vm.LoadAsync();

        Assert.Empty(vm.Scripts);
        Assert.Equal("The saved scripts could not be read: scripts.json is not valid JSON.", vm.ErrorMessage);
    }

    [Fact]
    public async Task Add_saves_a_new_script_with_its_parameters()
    {
        var library = new InMemoryScriptLibrary();
        var vm = NewViewModel(library);
        await vm.LoadAsync();

        vm.AddCommand.Execute(null);
        var editor = vm.Editor!;
        Assert.True(editor.IsNew);
        Assert.Equal("New script", editor.Heading);
        Assert.True(editor.EnabledForAgents);
        Assert.False(editor.AllowWritesWithoutAsking);
        Assert.False(vm.RemoveCommand.CanExecute(null));

        editor.Name = "  order-total ";
        editor.Description = " Total of one order. ";
        editor.Source = "const r = open('shop').query('SELECT total FROM orders WHERE id = ?', [args[0]]); output(r[0]);";
        editor.AddParameterCommand.Execute(null);
        editor.AddParameterCommand.Execute(null);
        editor.AddParameterCommand.Execute(null);
        editor.Parameters[0].Name = "order_id";
        editor.Parameters[0].Description = "Id of the order.";
        editor.Parameters[1].Name = "unused";
        editor.Parameters[2].Name = "currency";
        editor.Parameters[2].Description = "ISO code.";
        editor.Parameters[2].Required = false;
        editor.RemoveParameterCommand.Execute(editor.Parameters[1]);

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Null(editor.ErrorMessage);
        Assert.Equal("Saved.", editor.InfoMessage);
        var saved = Assert.Single(await library.ListAsync(Ct));
        Assert.Equal(editor.Id, saved.Id);
        Assert.Equal("order-total", saved.Name);
        Assert.Equal("Total of one order.", saved.Description);
        Assert.Equal(editor.Source, saved.Source);
        Assert.Equal(
            [new ScriptParameter("order_id", "Id of the order.", true), new ScriptParameter("currency", "ISO code.", false)],
            saved.Parameters);
        Assert.True(saved.EnabledForAgents);
        Assert.False(saved.AllowWritesWithoutAsking);

        // The editor stays open on the saved script, which the list now shows and selects.
        Assert.False(editor.IsNew);
        Assert.Equal("order-total", editor.Name);
        Assert.Same(editor, vm.Editor);
        Assert.Equal(saved.Id, vm.SelectedScript?.Id);
        Assert.True(vm.RemoveCommand.CanExecute(null));
    }

    [Fact]
    public async Task Selecting_a_script_opens_it_and_saving_updates_it()
    {
        var script = Script(
            "monthly-totals",
            description: "Totals.",
            parameters: [new ScriptParameter("year", "Four digits."), new ScriptParameter("profile", "Profile name.", Required: false)]);
        var library = new InMemoryScriptLibrary(script);
        var (vm, editor) = await OpenAsync(library, "monthly-totals");

        Assert.False(editor.IsNew);
        Assert.Equal("Edit script", editor.Heading);
        Assert.Equal(script.Id, editor.Id);
        Assert.Equal("Totals.", editor.Description);
        Assert.Equal(script.Source, editor.Source);
        Assert.Equal(["year", "profile"], editor.Parameters.Select(p => p.Name));
        Assert.False(editor.Parameters[1].Required);

        editor.Description = "Order totals per month.";
        editor.EnabledForAgents = false;
        editor.Parameters[0].Description = "Year, e.g. 2026.";
        editor.RemoveParameterCommand.Execute(editor.Parameters[1]);
        await editor.SaveCommand.ExecuteAsync(null);

        var saved = Assert.Single(await library.ListAsync(Ct));
        Assert.Equal(script.Id, saved.Id);
        Assert.Equal("Order totals per month.", saved.Description);
        Assert.False(saved.EnabledForAgents);
        Assert.Equal([new ScriptParameter("year", "Year, e.g. 2026.", true)], saved.Parameters);
        Assert.False(vm.Scripts.Single().EnabledForAgents);
        Assert.Empty(_confirm.Questions);
    }

    [Fact]
    public async Task Remove_asks_first_and_keeps_the_script_when_declined()
    {
        var library = new InMemoryScriptLibrary(Script("cleanup"), Script("report"));
        var (vm, _) = await OpenAsync(library, "cleanup");
        Assert.True(vm.RemoveCommand.CanExecute(null));

        _confirm.Answer = false;
        await vm.RemoveCommand.ExecuteAsync(null);

        var question = Assert.Single(_confirm.Questions);
        Assert.Equal("Remove script", question.Title);
        Assert.Contains("'cleanup'", question.Message, StringComparison.Ordinal);
        Assert.Equal(2, (await library.ListAsync(Ct)).Count);
        Assert.NotNull(vm.Editor);

        _confirm.Answer = true;
        await vm.RemoveCommand.ExecuteAsync(null);

        Assert.Equal(["report"], (await library.ListAsync(Ct)).Select(s => s.Name));
        Assert.Equal(["report"], vm.Scripts.Select(s => s.Name));
        Assert.Null(vm.Editor);
        Assert.Null(vm.SelectedScript);
        Assert.False(vm.RemoveCommand.CanExecute(null));
    }

    [Fact]
    public async Task Validation_errors_are_shown_in_the_form_and_nothing_is_saved()
    {
        var library = new InMemoryScriptLibrary(Script("taken"));
        var vm = NewViewModel(library);
        await vm.LoadAsync();
        vm.AddCommand.Execute(null);
        var editor = vm.Editor!;

        // Checked before the store: a name, and a name for every parameter row.
        editor.Source = "output(1);";
        editor.AddParameterCommand.Execute(null);
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Equal("Name is required." + Environment.NewLine + "Parameter 1 (args[0]) needs a name.", editor.ErrorMessage);

        // The store's Usage messages are shown as they are.
        editor.Parameters[0].Name = "x";
        editor.Name = "TAKEN";
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Equal("A script named 'TAKEN' already exists.", editor.ErrorMessage);

        editor.Name = "fresh";
        editor.Source = "  \n ";
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Equal("The script has no source.", editor.ErrorMessage);
        Assert.Null(editor.InfoMessage);
        Assert.True(editor.IsNew);
        Assert.Equal(["taken"], (await library.ListAsync(Ct)).Select(s => s.Name));

        // A valid save clears the error.
        editor.Source = "output(2);";
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Null(editor.ErrorMessage);
        Assert.Equal(2, vm.Scripts.Count);
    }

    [Fact]
    public async Task Other_store_errors_show_their_code()
    {
        var library = new FailingScriptLibrary(new LocalMcpException(ErrorCode.Internal, "The settings file is locked."));
        var editor = new ScriptEditorViewModel(null, library, _confirm) { Name = "x", Source = "output(1);" };

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal("INTERNAL: The settings file is locked.", editor.ErrorMessage);
    }

    [Fact]
    public async Task Changing_the_source_clears_writes_without_asking_unless_confirmed()
    {
        var script = Script("fix-status", WritingSource, allowWrites: true);
        var library = new InMemoryScriptLibrary(script);
        var (vm, editor) = await OpenAsync(library, "fix-status");
        Assert.True(editor.AllowWritesWithoutAsking);
        Assert.False(editor.SourceChangedSinceApproval);

        editor.Source = WritingSource + "\ndb.exec('DELETE FROM orders');";
        Assert.True(editor.SourceChangedSinceApproval);

        _confirm.Answer = false;
        await editor.SaveCommand.ExecuteAsync(null);

        var question = Assert.Single(_confirm.Questions);
        Assert.Equal("Allow writes without asking", question.Title);
        var saved = Assert.Single(await library.ListAsync(Ct));
        Assert.Equal(editor.Source, saved.Source);
        Assert.False(saved.AllowWritesWithoutAsking);
        Assert.False(editor.AllowWritesWithoutAsking);
        Assert.False(editor.SourceChangedSinceApproval);
        Assert.Contains("turned off because the source changed", editor.InfoMessage, StringComparison.Ordinal);
        Assert.False(vm.Scripts.Single().AllowWritesWithoutAsking);
    }

    [Fact]
    public async Task Confirming_again_keeps_writes_without_asking_for_the_new_source()
    {
        var library = new InMemoryScriptLibrary(Script("fix-status", WritingSource, allowWrites: true));
        var (_, editor) = await OpenAsync(library, "fix-status");

        editor.Source = WritingSource + "\noutput('done');";
        _confirm.Answer = true;
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Single(_confirm.Questions);
        var saved = Assert.Single(await library.ListAsync(Ct));
        Assert.True(saved.AllowWritesWithoutAsking);
        Assert.Equal(editor.Source, saved.Source);
        Assert.Equal("Saved.", editor.InfoMessage);
        Assert.False(editor.SourceChangedSinceApproval);

        // The confirmation now belongs to the saved source: saving it again does not ask.
        editor.Description = "Sets an order's status.";
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Single(_confirm.Questions);
        Assert.True(Assert.Single(await library.ListAsync(Ct)).AllowWritesWithoutAsking);
    }

    [Fact]
    public async Task Writes_without_asking_needs_no_new_confirmation_when_the_source_is_unchanged()
    {
        var library = new InMemoryScriptLibrary(Script("fix-status", WritingSource, allowWrites: true));
        var (_, editor) = await OpenAsync(library, "fix-status");

        // Edited and changed back: the same exact source as approved.
        editor.Source = "something else";
        editor.Source = WritingSource;
        editor.Name = "fix-order-status";
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Empty(_confirm.Questions);
        var saved = Assert.Single(await library.ListAsync(Ct));
        Assert.True(saved.AllowWritesWithoutAsking);
        Assert.Equal("fix-order-status", saved.Name);
    }

    [Fact]
    public async Task Ticking_the_box_approves_the_source_shown_at_that_moment()
    {
        var library = new InMemoryScriptLibrary();
        var vm = NewViewModel(library);
        await vm.LoadAsync();
        vm.AddCommand.Execute(null);
        var editor = vm.Editor!;
        editor.Name = "fix-status";
        editor.Source = WritingSource;

        editor.AllowWritesWithoutAsking = true;
        Assert.False(editor.SourceChangedSinceApproval);

        // Changed after ticking: saving asks again.
        editor.Source = WritingSource + " // v2";
        Assert.True(editor.SourceChangedSinceApproval);
        _confirm.Answer = false;
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Single(_confirm.Questions);
        Assert.False(Assert.Single(await library.ListAsync(Ct)).AllowWritesWithoutAsking);

        // Ticking it again for the current source is the confirmation.
        editor.AllowWritesWithoutAsking = true;
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Single(_confirm.Questions);
        Assert.True(Assert.Single(await library.ListAsync(Ct)).AllowWritesWithoutAsking);
        Assert.Equal("Saved.", editor.InfoMessage);
    }

    [Fact]
    public async Task A_draft_opens_a_new_script_with_the_source_and_writes_asking()
    {
        var library = new InMemoryScriptLibrary(Script("existing"));
        var page = new FakeScriptsPage(library, _confirm);
        var handoff = new ScriptDraftHandoff(page);
        page.Handoff = handoff;

        Assert.True(handoff.Open(new ScriptDraft(WritingSource)));

        var vm = page.Page!;
        await vm.LoadAsync();
        var editor = vm.Editor!;
        Assert.True(editor.IsNew);
        Assert.Equal(string.Empty, editor.Name);
        Assert.Equal(WritingSource, editor.Source);
        Assert.False(editor.AllowWritesWithoutAsking);
        Assert.Equal(ScriptsViewModel.DraftNotice, editor.Notice);
        Assert.Null(vm.SelectedScript);
        Assert.Single(vm.Scripts);

        // The draft was used once; the next visit opens no editor.
        Assert.Null(handoff.TakePending());
        Assert.Null(ScriptsFeature.CreateViewModel(library, _confirm, handoff).Editor);

        editor.Name = "fix-status";
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Null(editor.Notice);
        Assert.Equal(2, vm.Scripts.Count);
    }

    [Fact]
    public void A_draft_the_page_did_not_take_is_dropped()
    {
        var page = new FakeScriptsPage(new InMemoryScriptLibrary(), _confirm) { Available = false };
        var handoff = new ScriptDraftHandoff(page);

        Assert.False(handoff.Open(new ScriptDraft("output(1);")));
        Assert.Null(handoff.TakePending());
    }

    [Fact]
    public void Missing_script_library_shows_a_message_instead_of_the_page()
    {
        Assert.Equal("Scripts", new ScriptsFeature().Title);
        Assert.Equal(280, new ScriptsFeature().Order);

        // The STA thread has the process's UI culture: compare with the text in that culture.
        ShellTestSupport.RunOnSta(ShowsTheUnavailableMessage);
    }

    private void ShowsTheUnavailableMessage()
    {
        var feature = new ScriptsFeature();

        var services = new ServiceCollection();
        feature.ConfigureServices(services);
        services.AddSingleton<IScriptsPageNavigator>(new FakeScriptsPage(new InMemoryScriptLibrary(), _confirm) { Available = false });
        using var provider = services.BuildServiceProvider();

        var view = feature.CreateView(provider);

        var text = Assert.IsType<TextBlock>(view);
        Assert.Equal(ScriptsFeature.UnavailableMessage, text.Text);
    }

    [Fact]
    public async Task The_feature_wires_save_as_script_into_the_activity_page()
    {
        var log = new RecordingActivityLog();
        await log.AppendAsync(
            new ActivityEntry
            {
                Timestamp = DateTimeOffset.UtcNow,
                Client = "claude-code",
                SessionId = "s1",
                Tool = "run_js",
                Statement = "output(1);",
            },
            Ct);
        var services = new ServiceCollection();
        services.AddSingleton<IActivityLog>(log);
        services.AddSingleton(TimeProvider.System);
        new ActivityFeature().ConfigureServices(services);
        new ScriptsFeature().ConfigureServices(services);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });

        Assert.IsType<ScriptDraftHandoff>(provider.GetRequiredService<IScriptDraftHandoff>());
        Assert.IsType<MessageBoxConfirmationPrompt>(provider.GetRequiredService<IConfirmationPrompt>());
        using var activity = provider.GetRequiredService<ActivityViewModel>();
        await activity.LoadAsync();
        activity.SelectedEntry = activity.Entries.Single();

        Assert.True(activity.CanSaveSelectedAsScript);
    }
}
