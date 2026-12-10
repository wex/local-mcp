using LocalMcp.App.Features.Clients;
using LocalMcp.App.Tests.Features.Apis;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Clients;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.App.Tests.Features.Clients;

/// <summary>Allowed API sources in a remote client's policy (PLAN 7g): the editor's list, the summary and the stores behind them.</summary>
public sealed class ClientPolicyApisTests : IDisposable
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly PairingWindow _pairing;
    private readonly InMemoryApiSourceStore _apis = new(TestApis.Rest("crm-api"), TestApis.GraphQl("gql"), TestApis.Rest("billing"));
    private readonly InMemoryClientPolicyStore _policies = new();

    public ClientPolicyApisTests()
    {
        _pairing = new PairingWindow(_time);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _pairing.Dispose();

    private static ClientPolicyApiNames Listed(params string[] names) => new(names, null);

    // ---- The editor ----------------------------------------------------------------------

    [Fact]
    public void The_editor_lists_the_apis_none_allowed_by_default_and_saves_the_chosen_ones()
    {
        var editor = new ClientPolicyEditorViewModel(ClientPolicy.RemoteDefault, ["shop"], Listed("gql", "crm-api", "billing"));

        Assert.Equal(["billing", "crm-api", "gql"], editor.Apis.Select(a => a.Name));
        Assert.All(editor.Apis, a => Assert.False(a.IsAllowed));
        Assert.True(editor.HasApis);
        Assert.False(editor.HasApisProblem);
        Assert.False(editor.ShowNoApisYet);
        Assert.Empty(editor.TryBuild(out _)!.AllowedApis);

        editor.Apis.Single(a => a.Name == "crm-api").IsAllowed = true;
        editor.Apis.Single(a => a.Name == "gql").IsAllowed = true;

        var policy = editor.TryBuild(out var error)!;
        Assert.Null(error);
        Assert.Equal(["crm-api", "gql"], policy.AllowedApis);
        Assert.Empty(policy.AllowedProfiles);
    }

    [Fact]
    public void A_stored_policy_keeps_its_apis_and_one_the_store_no_longer_has_stays_visible()
    {
        var stored = new ClientPolicy { AllowedProfiles = ["shop"], AllowedApis = ["CRM-API", "gone-api"] };
        var editor = new ClientPolicyEditorViewModel(stored, ["shop"], Listed("crm-api", "gql"));

        Assert.True(editor.Apis.Single(a => a.Name == "crm-api").IsAllowed);
        Assert.False(editor.Apis.Single(a => a.Name == "gql").IsAllowed);
        var gone = editor.Apis.Single(a => a.Name == "gone-api");
        Assert.False(gone.Exists);
        Assert.True(gone.IsAllowed);
        Assert.Equal("gone-api (no such API now)", gone.DisplayName);

        var policy = editor.TryBuild(out _)!;
        Assert.Equal(["crm-api", "gone-api"], policy.AllowedApis);
        Assert.Equal(["shop"], policy.AllowedProfiles);

        gone.IsAllowed = false;
        Assert.Equal(["crm-api"], editor.TryBuild(out _)!.AllowedApis);
    }

    [Fact]
    public void No_apis_yet_is_said_when_the_store_has_none()
    {
        var editor = new ClientPolicyEditorViewModel(ClientPolicy.RemoteDefault, [], Listed());

        Assert.False(editor.HasApis);
        Assert.True(editor.ShowNoApisYet);
        Assert.Null(editor.ApisProblem);
    }

    [Fact]
    public void Without_an_api_store_the_editor_lists_none_says_why_and_keeps_the_stored_apis()
    {
        var editor = new ClientPolicyEditorViewModel(new ClientPolicy { AllowedApis = ["crm-api"] }, ["shop"]);

        Assert.Empty(editor.Apis);
        Assert.False(editor.ShowNoApisYet);
        Assert.True(editor.HasApisProblem);
        Assert.Equal("The APIs cannot be listed here, so this client's allowed APIs are kept as they are.", editor.ApisProblem);

        editor.Profiles.Single().IsAllowed = true;
        var policy = editor.TryBuild(out _)!;
        Assert.Equal(["crm-api"], policy.AllowedApis);
        Assert.Equal(["shop"], policy.AllowedProfiles);
    }

    [Fact]
    public async Task An_unusable_api_file_gives_no_apis_and_a_short_problem_note()
    {
        var failing = new FailingApiSourceStore
        {
            ListError = () => new LocalMcpException(ErrorCode.Internal, "api-sources.json cannot be used: it is not JSON."),
        };

        var names = await ClientPolicyApiNames.LoadAsync(failing, Ct);
        var editor = new ClientPolicyEditorViewModel(new ClientPolicy { AllowedApis = ["crm-api"] }, [], names);

        Assert.Empty(names.Names);
        Assert.Empty(editor.Apis);
        Assert.StartsWith("The APIs could not be read, so this client's allowed APIs are kept as they are: ", editor.ApisProblem, StringComparison.Ordinal);
        Assert.Contains("not JSON", editor.ApisProblem, StringComparison.Ordinal);
        Assert.Equal(["crm-api"], editor.TryBuild(out _)!.AllowedApis);
    }

    [Fact]
    public async Task The_names_come_from_the_store_and_a_missing_store_is_not_an_error()
    {
        var names = await ClientPolicyApiNames.LoadAsync(_apis, Ct);
        Assert.Equal(["billing", "crm-api", "gql"], names.Names);
        Assert.Null(names.Problem);

        var none = await ClientPolicyApiNames.LoadAsync(null, Ct);
        Assert.Empty(none.Names);
        Assert.NotNull(none.Problem);
    }

    [Fact]
    public void The_api_texts_are_in_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");
        var stored = new ClientPolicy { AllowedApis = ["gone-api"] };

        var editor = new ClientPolicyEditorViewModel(stored, [], Listed("crm-api"));
        Assert.Equal("gone-api (rajapintaa ei enää ole)", editor.Apis.Single(a => !a.Exists).DisplayName);

        var unavailable = new ClientPolicyEditorViewModel(stored, []);
        Assert.Equal("Rajapintoja ei voi näyttää tässä, joten tämän asiakkaan sallitut rajapinnat säilyvät ennallaan.", unavailable.ApisProblem);
    }

    [Fact]
    public void The_writes_texts_mention_api_writes()
    {
        Assert.Contains("an API request or a GraphQL mutation", ClientPolicyEditorViewModel.WritesWarning, StringComparison.Ordinal);
        Assert.Contains("api_request", LocalMcp.App.Localization.T.Get("Clients.PolicyWritesOffHint"), StringComparison.Ordinal);
        Assert.Contains("GraphQL mutations are refused", LocalMcp.App.Localization.T.Get("Clients.PolicyWritesOffHint"), StringComparison.Ordinal);

        using var _ = UiCulture.Use("fi-FI");
        Assert.Contains("rajapintapyyntö tai GraphQL-mutaatio", ClientPolicyEditorViewModel.WritesWarning, StringComparison.Ordinal);
        Assert.Contains("koneen ääressä", ClientPolicyEditorViewModel.WritesWarning, StringComparison.Ordinal);
        Assert.Contains("GraphQL-mutaatiot hylätään", LocalMcp.App.Localization.T.Get("Clients.PolicyWritesOffHint"), StringComparison.Ordinal);
    }

    // ---- The summary in the list ---------------------------------------------------------

    [Fact]
    public void The_summary_names_the_allowed_apis_or_says_none()
    {
        Assert.Equal("Read-only, no profiles, no APIs, no shared folders.", RemoteClientRow.Summarize(ClientPolicy.RemoteDefault));
        Assert.Equal(
            "Writes allowed (each one asks), profiles: shop, APIs: crm-api, gql, no shared folders.",
            RemoteClientRow.Summarize(new ClientPolicy { AllowWrites = true, AllowedProfiles = ["shop"], AllowedApis = ["crm-api", "gql"] }));

        using var _ = UiCulture.Use("fi-FI");
        Assert.Equal("Vain luku, ei profiileja, rajapinnat: crm-api, lukee jaettuja kansioita.", RemoteClientRow.Summarize(new ClientPolicy { AllowedApis = ["crm-api"], ReadSharedFolders = true }));
        Assert.Equal("Vain luku, ei profiileja, ei rajapintoja, ei jaettuja kansioita.", RemoteClientRow.Summarize(ClientPolicy.RemoteDefault));
    }

    // ---- The Clients page ----------------------------------------------------------------

    [Fact]
    public async Task The_clients_page_offers_the_api_sources_and_saves_the_allowed_ones()
    {
        var tokens = new FakeTokenStore();
        using var vm = new RemoteAccessViewModel(
            new InMemoryRemoteAccessSettings(), tokens, _pairing, new ClientConfigTests.FakeClipboard(), new FakeConfirm(), new FakeProbe(), new FakeNotice(), _time,
            new InMemoryProfileStore(TestProfiles.Sqlite("shop")), _policies, apis: _apis);
        await vm.LoadAsync();
        vm.NewTokenLabel = "claude-ai";
        await vm.CreateTokenCommand.ExecuteAsync(null);
        var id = vm.SelectedClient!.Id;

        var editor = vm.PolicyEditor!;
        Assert.Equal(["billing", "crm-api", "gql"], editor.Apis.Select(a => a.Name));
        editor.Apis.Single(a => a.Name == "crm-api").IsAllowed = true;
        await vm.SavePolicyCommand.ExecuteAsync(null);

        Assert.False(vm.PolicyMessageIsError);
        Assert.Equal(["crm-api"], _policies.Get(id).AllowedApis);
        Assert.Equal("Read-only, no profiles, APIs: crm-api, no shared folders.", vm.Clients.Single(c => c.Id == id).PolicySummary);

        // A new API source is offered the next time a policy is opened.
        await _apis.SaveAsync(TestApis.Rest("erp"), Ct);
        vm.EditPolicyCommand.Execute(null);
        vm.EditPolicyCommand.Execute(vm.Clients.Single(c => c.Id == id));
        Assert.Contains("erp", vm.PolicyEditor!.Apis.Select(a => a.Name));
        Assert.True(vm.PolicyEditor.Apis.Single(a => a.Name == "crm-api").IsAllowed);
    }

    [Fact]
    public async Task The_clients_page_copes_with_an_unusable_api_file()
    {
        var failing = new FailingApiSourceStore
        {
            ListError = () => new LocalMcpException(ErrorCode.Internal, "api-sources.json cannot be used."),
        };
        var tokens = new FakeTokenStore();
        using var vm = new RemoteAccessViewModel(
            new InMemoryRemoteAccessSettings(), tokens, _pairing, new ClientConfigTests.FakeClipboard(), new FakeConfirm(), new FakeProbe(), new FakeNotice(), _time,
            new InMemoryProfileStore(TestProfiles.Sqlite("shop")), _policies, apis: failing);
        await vm.LoadAsync();
        vm.NewTokenLabel = "claude-ai";
        await vm.CreateTokenCommand.ExecuteAsync(null);
        var id = vm.SelectedClient!.Id;
        await _policies.SaveAsync(id, new ClientPolicy { AllowedApis = ["crm-api"] }, Ct);

        vm.EditPolicyCommand.Execute(null);
        vm.EditPolicyCommand.Execute(vm.Clients.Single(c => c.Id == id));
        var editor = vm.PolicyEditor!;
        Assert.Empty(editor.Apis);
        Assert.Contains("api-sources.json cannot be used.", editor.ApisProblem, StringComparison.Ordinal);
        Assert.Equal(["shop"], editor.Profiles.Select(p => p.Name));

        editor.Profiles.Single().IsAllowed = true;
        await vm.SavePolicyCommand.ExecuteAsync(null);

        Assert.False(vm.PolicyMessageIsError);
        Assert.Equal(["crm-api"], _policies.Get(id).AllowedApis);
        Assert.Equal(["shop"], _policies.Get(id).AllowedProfiles);
    }

    // ---- Rendering -----------------------------------------------------------------------

    [Theory]
    [InlineData("en-US", "APIs it may use", "gone-api (no such API now)")]
    [InlineData("fi-FI", "Rajapinnat, joita se saa käyttää", "gone-api (rajapintaa ei enää ole)")]
    public void The_editor_renders_the_api_list(string culture, string heading, string gone)
    {
        ShellTestSupport.RunOnSta(() =>
        {
            PageRendering.UseCulture(culture);
            var editor = new ClientPolicyEditorViewModel(new ClientPolicy { AllowedApis = ["gone-api"] }, ["shop"], Listed("crm-api", "gql"));
            var page = PageRendering.Layout(new ClientPolicyEditorView { DataContext = editor }, 560);

            var texts = PageRendering.Texts(page).ToList();
            Assert.DoesNotContain(texts, t => t.Contains("[[", StringComparison.Ordinal));
            Assert.Contains(heading, texts);
            Assert.Contains("crm-api", texts);
            Assert.Contains("gql", texts);
            Assert.Contains(gone, texts);
            Assert.Empty(PageRendering.Clipped(page));
            PageRendering.Screenshot(page, $"clients-policy-apis-{culture}");
        });
    }

    [Fact]
    public void The_editor_renders_the_problem_note_instead_of_the_list()
    {
        ShellTestSupport.RunOnSta(() =>
        {
            PageRendering.UseCulture("en-US");
            var editor = new ClientPolicyEditorViewModel(ClientPolicy.RemoteDefault, ["shop"]);
            var page = PageRendering.Layout(new ClientPolicyEditorView { DataContext = editor }, 560);

            var texts = PageRendering.Texts(page).ToList();
            Assert.Contains(editor.ApisProblem!, texts);
            Assert.DoesNotContain("There are no APIs yet. Add one on the APIs page.", texts);
        });
    }
}
