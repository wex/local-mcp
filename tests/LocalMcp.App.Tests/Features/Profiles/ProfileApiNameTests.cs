using LocalMcp.App.Composition;
using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Tests.Features.Apis;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.App.Tests.Features.Profiles;

/// <summary>
/// Profiles and API sources share one set of names (PLAN 7g). The profile store cannot check API
/// names (the API source store depends on it), so the Profiles page refuses them.
/// </summary>
[EnglishUi]
public sealed class ProfileApiNameTests
{
    private readonly InMemoryProfileStore _store = new();
    private readonly InMemorySecretStore _secrets = new();
    private readonly InMemoryApiSourceStore _apis = new(TestApis.Rest("crm-api"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<ProfileEditorViewModel> NewProfileAsync(IApiSourceStore? apis, string name)
    {
        var vm = new ProfilesViewModel(_store, _secrets, new FakeQueryRunner(), new NoSplit(), new ScriptedConfirmation(), apis);
        await vm.LoadAsync();
        vm.AddCommand.Execute(null);
        var editor = vm.Editor!;
        editor.Name = name;
        editor.Kind = DatabaseKind.Sqlite;
        editor.ConnectionString = @"Data Source=C:\data\crm.db";
        return editor;
    }

    [Fact]
    public async Task A_profile_cannot_take_an_api_name_in_any_case()
    {
        var editor = await NewProfileAsync(_apis, "CRM-API");

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal("An API named 'crm-api' already exists; profiles and APIs share the same names.", editor.ErrorMessage);
        Assert.Empty(await _store.ListAsync(Ct));
        Assert.True(editor.IsNew);
    }

    [Fact]
    public async Task Another_name_is_saved()
    {
        var editor = await NewProfileAsync(_apis, "crm");

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Null(editor.ErrorMessage);
        Assert.Equal("crm", Assert.Single(await _store.ListAsync(Ct)).Name);
    }

    [Fact]
    public async Task The_refusal_is_in_finnish()
    {
        var editor = await NewProfileAsync(_apis, "crm-api");
        using var _ = UiCulture.Use("fi-FI");

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal("Rajapinta nimeltä 'crm-api' on jo olemassa; profiileilla ja rajapinnoilla on yhteiset nimet.", editor.ErrorMessage);
    }

    [Fact]
    public async Task Without_an_api_store_or_with_an_unreadable_one_the_profile_is_saved()
    {
        var withoutStore = await NewProfileAsync(null, "crm-api");
        await withoutStore.SaveCommand.ExecuteAsync(null);
        Assert.Null(withoutStore.ErrorMessage);

        var unreadable = await NewProfileAsync(new UnreadableApiSourceStore(), "erp");
        await unreadable.SaveCommand.ExecuteAsync(null);
        Assert.Null(unreadable.ErrorMessage);

        Assert.Equal(["crm-api", "erp"], (await _store.ListAsync(Ct)).Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_composed_app_gives_the_profiles_page_the_api_store()
    {
        var paths = AppPaths.ForTemp();
        try
        {
            using var host = AppComposition.BuildHost([], s => s.AddSingleton(paths));
            var apis = host.Services.GetRequiredService<IApiSourceStore>();
            await apis.SaveAsync(TestApis.Rest("crm-api"), Ct);

            var vm = host.Services.GetRequiredService<ProfilesViewModel>();
            vm.AddCommand.Execute(null);
            var editor = vm.Editor!;
            editor.Name = "crm-api";
            editor.Kind = DatabaseKind.Sqlite;
            editor.ConnectionString = @"Data Source=C:\data\crm.db";
            await editor.SaveCommand.ExecuteAsync(null);

            Assert.Equal("An API named 'crm-api' already exists; profiles and APIs share the same names.", editor.ErrorMessage);
            Assert.Null(await host.Services.GetRequiredService<IProfileStore>().FindAsync("crm-api", Ct));
        }
        finally
        {
            ShellTestSupport.DeleteQuietly(paths);
        }
    }

    private sealed class NoSplit : IConnectionInputSplitter
    {
        public ConnectionInputSplit? TrySplit(DatabaseKind kind, string input) => null;
    }

    private sealed class UnreadableApiSourceStore : IApiSourceStore
    {
        public event EventHandler? Changed { add { } remove { } }

        public Task<IReadOnlyList<ApiSource>> ListAsync(CancellationToken cancellationToken = default) => throw Unusable();

        public Task<ApiSource?> FindAsync(string name, CancellationToken cancellationToken = default) => throw Unusable();

        public Task SaveAsync(ApiSource source, CancellationToken cancellationToken = default) => throw Unusable();

        public Task RemoveAsync(Guid id, CancellationToken cancellationToken = default) => throw Unusable();

        private static LocalMcpException Unusable() => new(ErrorCode.Internal, "api-sources.json cannot be used.");
    }
}
