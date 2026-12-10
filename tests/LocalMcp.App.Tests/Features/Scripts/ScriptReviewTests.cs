using LocalMcp.App.Features.Scripts;
using LocalMcp.App.Tests.Features.Profiles;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Features.Scripts;

/// <summary>WP 7C: the "Needs review" mark, the review view and how a review ends.</summary>
[EnglishUi]
public sealed class ScriptReviewTests
{
    private const string ImportedSource = "const c = open('crm');\nconst s = open(args[0]);\nc.exec('delete from tmp');\noutput(s.query('select 1'));";

    private readonly RecordingConfirmation _confirm = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SavedScript Imported(string name = "from_package") => new()
    {
        Name = name,
        Description = "Cleans the temp table.",
        Source = ImportedSource,
        Parameters = [new ScriptParameter("profile", "Where to read from.")],
        EnabledForAgents = false,
        NeedsReview = true,
    };

    private static SavedScript Reviewed(string name = "mine") => new() { Name = name, Source = "output(1);" };

    private ScriptsViewModel NewPage(IScriptLibrary library) => new(library, _confirm);

    [Fact]
    public async Task The_list_marks_scripts_that_need_review_counts_them_and_can_show_only_them()
    {
        var library = new InMemoryScriptLibrary(Imported("a_import"), Imported("b_import"), Reviewed(), Reviewed("off") with { EnabledForAgents = false });
        var page = NewPage(library);

        await page.LoadAsync();

        Assert.Equal(["a_import", "b_import", "mine", "off"], page.Scripts.Select(s => s.Name));
        Assert.Equal([true, true, false, false], page.Scripts.Select(s => s.NeedsReview));
        Assert.Equal([false, false, false, true], page.Scripts.Select(s => s.ShowDisabled));
        Assert.Equal(2, page.NeedsReviewCount);
        Assert.Equal("2 scripts need review.", page.NeedsReviewText);

        page.ShowOnlyNeedsReview = true;
        Assert.Equal(["a_import", "b_import"], page.Scripts.Select(s => s.Name));

        page.ShowOnlyNeedsReview = false;
        Assert.Equal(4, page.Scripts.Count);

        await library.RemoveAsync((await library.FindAsync("b_import", Ct))!.Id, Ct);
        await page.LoadAsync();
        Assert.Equal("1 script needs review.", page.NeedsReviewText);
    }

    [Fact]
    public async Task No_script_needing_review_shows_no_count()
    {
        var page = NewPage(new InMemoryScriptLibrary(Reviewed()));

        await page.LoadAsync();

        Assert.Equal(0, page.NeedsReviewCount);
        Assert.Null(page.NeedsReviewText);
    }

    [Fact]
    public async Task Selecting_a_script_that_needs_review_opens_the_review_with_what_it_does()
    {
        var page = NewPage(new InMemoryScriptLibrary(Imported(), Reviewed()));
        await page.LoadAsync();

        page.SelectedScript = page.Scripts.Single(s => s.Name == "from_package");

        Assert.Null(page.Editor);
        Assert.True(page.HasDetail);
        var review = page.Review!;
        Assert.Equal("from_package", review.Name);
        Assert.Equal("Cleans the temp table.", review.Description);
        Assert.Equal(ImportedSource, review.Source);
        Assert.Equal("profile", Assert.Single(review.Parameters).Name);
        Assert.Equal("crm", review.OpenedProfilesText);
        Assert.True(review.OpensComputedName);
        Assert.True(review.CallsExec);
        Assert.StartsWith("The source calls exec", review.WritesText, StringComparison.Ordinal);
        Assert.True(page.RemoveCommand.CanExecute(null));

        // A reviewed script still opens in the editor.
        page.SelectedScript = page.Scripts.Single(s => s.Name == "mine");
        Assert.Null(page.Review);
        Assert.NotNull(page.Editor);
    }

    [Fact]
    public async Task A_review_of_a_read_only_script_says_so()
    {
        var page = NewPage(new InMemoryScriptLibrary(Imported() with { Source = "output(1);", Description = string.Empty, Parameters = [] }));
        await page.LoadAsync();

        page.SelectedScript = page.Scripts.Single();

        var review = page.Review!;
        Assert.Equal("No description.", review.Description);
        Assert.False(review.HasParameters);
        Assert.Equal("No open(...) call with a written profile name was found.", review.OpenedProfilesText);
        Assert.False(review.OpensComputedName);
        Assert.False(review.CallsExec);
        Assert.StartsWith("No exec call was found", review.WritesText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Approve_and_enable_clears_the_flag_enables_the_script_and_never_pre_approves_writes()
    {
        var library = new ReviewRuleLibrary(new InMemoryScriptLibrary(Imported() with { AllowWritesWithoutAsking = true }));
        var page = NewPage(library);
        await page.LoadAsync();
        page.ShowOnlyNeedsReview = true;
        page.SelectedScript = page.Scripts.Single();

        await page.Review!.ApproveCommand.ExecuteAsync(null);

        var stored = (await library.FindAsync("from_package", Ct))!;
        Assert.False(stored.NeedsReview);
        Assert.True(stored.EnabledForAgents);
        Assert.False(stored.AllowWritesWithoutAsking);
        Assert.Equal(ImportedSource, stored.Source);

        // The page now shows the approved script in the editor, and the whole list again.
        Assert.Null(page.Review);
        Assert.Equal("Approved and enabled for agents. Its writes still ask for approval.", page.Editor!.Notice);
        Assert.True(page.Editor.EnabledForAgents);
        Assert.False(page.Editor.AllowWritesWithoutAsking);
        Assert.Equal(0, page.NeedsReviewCount);
        Assert.False(page.ShowOnlyNeedsReview);
        Assert.Equal("from_package", page.SelectedScript?.Name);
        Assert.False(page.SelectedScript!.NeedsReview);
    }

    [Fact]
    public async Task A_failed_approval_is_shown_in_the_review()
    {
        var library = new ReviewRuleLibrary(new InMemoryScriptLibrary(Imported())) { SaveError = new LocalMcpException(ErrorCode.Internal, "disk full") };
        var page = NewPage(library);
        await page.LoadAsync();
        page.SelectedScript = page.Scripts.Single();

        await page.Review!.ApproveCommand.ExecuteAsync(null);

        Assert.Equal("INTERNAL: disk full", page.Review!.ErrorMessage);
        Assert.True((await library.FindAsync("from_package", Ct))!.NeedsReview);
    }

    [Fact]
    public async Task Saving_from_the_editor_counts_as_review_and_leaves_enabling_to_the_user()
    {
        var library = new ReviewRuleLibrary(new InMemoryScriptLibrary(Imported()));
        var page = NewPage(library);
        await page.LoadAsync();
        page.SelectedScript = page.Scripts.Single();

        page.Review!.EditCommand.Execute(null);

        var editor = page.Editor!;
        Assert.Null(page.Review);
        Assert.Equal("This script came from a project package and has not been reviewed. Saving it counts as review: read the source first.", editor.Notice);
        Assert.False(editor.EnabledForAgents);

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Null(editor.ErrorMessage);
        var stored = (await library.FindAsync("from_package", Ct))!;
        Assert.False(stored.NeedsReview);
        Assert.False(stored.EnabledForAgents);
        Assert.Equal(0, page.NeedsReviewCount);

        editor.EnabledForAgents = true;
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.True((await library.FindAsync("from_package", Ct))!.EnabledForAgents);
    }

    [Fact]
    public async Task An_editor_opened_on_an_unreviewed_script_can_enable_it_on_save()
    {
        var imported = Imported();
        var library = new ReviewRuleLibrary(new InMemoryScriptLibrary(imported));
        var editor = new ScriptEditorViewModel(imported, library, _confirm) { EnabledForAgents = true };

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Null(editor.ErrorMessage);
        var stored = (await library.FindAsync("from_package", Ct))!;
        Assert.False(stored.NeedsReview);
        Assert.True(stored.EnabledForAgents);
    }

    [Fact]
    public async Task Close_leaves_the_script_unreviewed_and_remove_works_from_the_review()
    {
        var library = new InMemoryScriptLibrary(Imported());
        var page = NewPage(library);
        await page.LoadAsync();
        page.SelectedScript = page.Scripts.Single();

        page.Review!.CloseCommand.Execute(null);

        Assert.Null(page.SelectedScript);
        Assert.Null(page.Review);
        Assert.False(page.HasDetail);
        Assert.True((await library.FindAsync("from_package", Ct))!.NeedsReview);

        page.SelectedScript = page.Scripts.Single();
        await page.RemoveCommand.ExecuteAsync(null);

        Assert.Equal("Remove script", Assert.Single(_confirm.Questions).Title);
        Assert.Empty(await library.ListAsync(Ct));
        Assert.Empty(page.Scripts);
        Assert.False(page.HasDetail);
    }

    /// <summary>
    /// Adds the JSON store's rule to the in-memory library: a script that needs review cannot be
    /// stored enabled. Optionally fails every save.
    /// </summary>
    private sealed class ReviewRuleLibrary(InMemoryScriptLibrary inner) : IScriptLibrary
    {
        public LocalMcpException? SaveError { get; set; }

        public event EventHandler? Changed
        {
            add => inner.Changed += value;
            remove => inner.Changed -= value;
        }

        public Task<IReadOnlyList<SavedScript>> ListAsync(CancellationToken cancellationToken = default) => inner.ListAsync(cancellationToken);

        public Task<SavedScript?> FindAsync(string name, CancellationToken cancellationToken = default) => inner.FindAsync(name, cancellationToken);

        public Task SaveAsync(SavedScript script, CancellationToken cancellationToken = default)
        {
            if (SaveError is { } error)
            {
                throw error;
            }

            if (script.NeedsReview && script.EnabledForAgents)
            {
                throw new LocalMcpException(ErrorCode.Usage, $"Script '{script.Name}' needs review before it can be enabled for agents.");
            }

            return inner.SaveAsync(script, cancellationToken);
        }

        public Task RemoveAsync(Guid id, CancellationToken cancellationToken = default) => inner.RemoveAsync(id, cancellationToken);
    }
}
