using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Runtime;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.Core.Tests.Profiles;

public sealed class JsonProfileStoreTests : IDisposable
{
    private readonly TempSettings _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string FilePath => Path.Combine(_temp.Paths.SettingsDirectory, JsonProfileStore.FileName);

    public void Dispose() => _temp.Dispose();

    private JsonProfileStore NewStore() => new(_temp.Paths);

    private static Profile Postgres(string name = "shop") => new()
    {
        Name = name,
        Description = "Orders and customers. Read mostly.",
        Kind = DatabaseKind.PostgreSql,
        ConnectionString = "Host=db.example.com;Port=5433;Username=app;Database=shop;SSL Mode=Require",
        WriteMode = WriteMode.Ask,
        QueryCeiling = new QueryLimits(100, 4096, TimeSpan.FromSeconds(5)),
        LoadCeiling = new LoadLimits(1_000_000, 1L << 30, TimeSpan.FromMinutes(5)),
        EnabledForAgents = false,
    };

    [Fact]
    public async Task Missing_file_means_no_profiles_and_is_not_created()
    {
        using var store = NewStore();
        Assert.Empty(await store.ListAsync(Ct));
        Assert.Null(await store.FindAsync("anything", Ct));
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task Profiles_round_trip_through_the_file()
    {
        var shop = Postgres();
        var local = TestProfiles.Sqlite("local", "C:\\data\\local.db", WriteMode.Allow);
        var maria = new Profile
        {
            Name = "Maria.DB-1_x",
            Kind = DatabaseKind.MySql,
            ConnectionString = "Server=h1,h2;Port=3307;User ID=u;Database=d",
            LoadCeiling = new LoadLimits(null, 1024, TimeSpan.FromSeconds(1)),
        };

        using (var store = NewStore())
        {
            await store.SaveAsync(shop, Ct);
            await store.SaveAsync(local, Ct);
            await store.SaveAsync(maria, Ct);
        }

        using var reopened = NewStore();
        var list = await reopened.ListAsync(Ct);
        Assert.Equal([local, maria, shop], list);
    }

    [Fact]
    public async Task File_has_a_schema_version_and_readable_enums()
    {
        using var store = NewStore();
        await store.SaveAsync(Postgres(), Ct);

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(FilePath, Ct));
        Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        var p = doc.RootElement.GetProperty("profiles")[0];
        Assert.Equal("PostgreSql", p.GetProperty("kind").GetString());
        Assert.Equal("Ask", p.GetProperty("writeMode").GetString());
    }

    [Fact]
    public async Task Find_is_case_insensitive_and_returns_disabled_profiles()
    {
        using var store = NewStore();
        await store.SaveAsync(Postgres("Shop"), Ct);
        var found = await store.FindAsync("SHOP", Ct);
        Assert.NotNull(found);
        Assert.False(found.EnabledForAgents);
    }

    [Fact]
    public async Task Save_updates_by_id_and_rename_keeps_identity()
    {
        using var store = NewStore();
        var shop = Postgres();
        await store.SaveAsync(shop, Ct);
        await store.SaveAsync(shop with { Name = "SHOP", Description = "renamed" }, Ct);

        using var reopened = NewStore();
        var only = Assert.Single(await reopened.ListAsync(Ct));
        Assert.Equal(shop.Id, only.Id);
        Assert.Equal("SHOP", only.Name);
        Assert.Equal("renamed", only.Description);
    }

    [Fact]
    public async Task Duplicate_name_with_other_case_is_rejected_and_nothing_changes()
    {
        using var store = NewStore();
        await store.SaveAsync(Postgres("shop"), Ct);
        var before = await File.ReadAllBytesAsync(FilePath, Ct);
        var changes = 0;
        store.Changed += (_, _) => changes++;

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => store.SaveAsync(Postgres("Shop"), Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Equal(before, await File.ReadAllBytesAsync(FilePath, Ct));
        Assert.Equal(0, changes);
    }

    [Fact]
    public async Task Invalid_profile_is_rejected_before_touching_the_file()
    {
        using var store = NewStore();
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => store.SaveAsync(Postgres("bad name"), Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task Null_description_is_stored_as_empty()
    {
        using var store = NewStore();
        await store.SaveAsync(Postgres() with { Description = null! }, Ct);
        using var reopened = NewStore();
        Assert.Equal(string.Empty, Assert.Single(await reopened.ListAsync(Ct)).Description);
    }

    [Fact]
    public async Task Remove_deletes_and_raises_changed_only_when_something_was_removed()
    {
        using var store = NewStore();
        var shop = Postgres();
        await store.SaveAsync(shop, Ct);
        var changes = 0;
        store.Changed += (_, _) => changes++;

        await store.RemoveAsync(Guid.NewGuid(), Ct);
        Assert.Equal(0, changes);

        await store.RemoveAsync(shop.Id, Ct);
        Assert.Equal(1, changes);
        Assert.Empty(await store.ListAsync(Ct));

        using var reopened = NewStore();
        Assert.Empty(await reopened.ListAsync(Ct));
    }

    [Fact]
    public async Task Changed_is_raised_after_save_with_the_new_state_visible()
    {
        using var store = NewStore();
        // The handler runs after the store's lock is released, so it may read the store.
        var seen = new List<Task<IReadOnlyList<Profile>>>();
        store.Changed += (sender, _) =>
        {
            Assert.Same(store, sender);
            seen.Add(store.ListAsync(Ct));
        };
        await store.SaveAsync(Postgres("a"), Ct);
        var first = (await seen[0]).Count;
        await store.SaveAsync(Postgres("b"), Ct);
        Assert.Equal(1, first);
        Assert.Equal(2, (await seen[1]).Count);
    }

    [Fact]
    public async Task Concurrent_saves_are_all_kept()
    {
        using var store = NewStore();
        var profiles = Enumerable.Range(0, 40).Select(i => Postgres($"p{i:00}")).ToList();
        await Task.WhenAll(profiles.Select(p => Task.Run(() => store.SaveAsync(p, Ct), Ct)));

        using var reopened = NewStore();
        Assert.Equal(profiles.Select(p => p.Id).Order(), (await reopened.ListAsync(Ct)).Select(p => p.Id).Order());
        Assert.Equal([JsonProfileStore.FileName], Directory.GetFiles(_temp.Paths.SettingsDirectory).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("{ this is not json")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"schemaVersion\": 99, \"profiles\": []}")]
    [InlineData("{\"schemaVersion\": 1, \"profiles\": [{\"id\": \"7f0c6c3e-8a39-4a8c-9a59-0d6f8a1c2b11\", \"kind\": \"Sqlite\", \"connectionString\": \"Data Source=a.db\"}]}")]
    [InlineData("{\"schemaVersion\": 1, \"profiles\": [{\"id\": \"7f0c6c3e-8a39-4a8c-9a59-0d6f8a1c2b11\", \"name\": \"a\", \"kind\": \"Oracle\", \"connectionString\": \"x\"}]}")]
    [InlineData("{\"schemaVersion\": 1, \"profiles\": [{\"id\": \"7f0c6c3e-8a39-4a8c-9a59-0d6f8a1c2b11\", \"name\": \"a\", \"kind\": \"Sqlite\", \"connectionString\": \"Data Source=a.db\"}, {\"id\": \"7f0c6c3e-8a39-4a8c-9a59-0d6f8a1c2b12\", \"name\": \"A\", \"kind\": \"Sqlite\", \"connectionString\": \"Data Source=b.db\"}]}")]
    [InlineData("{\"schemaVersion\": 1, \"profiles\": [{\"id\": \"7f0c6c3e-8a39-4a8c-9a59-0d6f8a1c2b11\", \"name\": \"a\", \"kind\": \"Sqlite\", \"connectionString\": \"Data Source=a.db\", \"queryCeiling\": {\"maxRows\": 0, \"maxBytes\": 1, \"timeout\": \"00:00:01\"}}]}")]
    public async Task Unusable_file_fails_clearly_and_is_never_overwritten(string content)
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        await File.WriteAllTextAsync(FilePath, content, Ct);

        using var store = NewStore();
        var list = await Assert.ThrowsAsync<LocalMcpException>(() => store.ListAsync(Ct));
        Assert.Equal(ErrorCode.Internal, list.Code);
        Assert.Contains(FilePath, list.Message, StringComparison.Ordinal);
        Assert.Contains("left unchanged", list.Message, StringComparison.Ordinal);

        await Assert.ThrowsAsync<LocalMcpException>(() => store.SaveAsync(Postgres(), Ct));
        await Assert.ThrowsAsync<LocalMcpException>(() => store.RemoveAsync(Guid.NewGuid(), Ct));
        await Assert.ThrowsAsync<LocalMcpException>(() => store.FindAsync("a", Ct));
        Assert.Equal(content, await File.ReadAllTextAsync(FilePath, Ct));
    }

    [Fact]
    public async Task Loading_is_retried_after_the_user_fixes_the_file()
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        await File.WriteAllTextAsync(FilePath, "garbage", Ct);
        using var store = NewStore();
        await Assert.ThrowsAsync<LocalMcpException>(() => store.ListAsync(Ct));

        File.Delete(FilePath);
        Assert.Empty(await store.ListAsync(Ct));
    }

    [Fact]
    public async Task Hand_written_file_with_comments_and_defaults_loads()
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        await File.WriteAllTextAsync(FilePath, """
            {
              // written by hand
              "schemaVersion": 1,
              "profiles": [
                { "id": "7f0c6c3e-8a39-4a8c-9a59-0d6f8a1c2b11", "name": "local", "kind": "sqlite", "connectionString": "Data Source=a.db", },
              ],
            }
            """, Ct);

        using var store = NewStore();
        var p = Assert.Single(await store.ListAsync(Ct));
        Assert.Equal(DatabaseKind.Sqlite, p.Kind);
        Assert.Equal(WriteMode.Never, p.WriteMode);
        Assert.Equal(QueryLimits.Default, p.QueryCeiling);
        Assert.Equal(LoadLimits.Default, p.LoadCeiling);
        Assert.True(p.EnabledForAgents);
        Assert.Equal(string.Empty, p.Description);
    }

    [Fact]
    public async Task Cancelled_save_leaves_store_and_file_unchanged()
    {
        using var store = NewStore();
        await store.SaveAsync(Postgres("a"), Ct);
        var before = await File.ReadAllBytesAsync(FilePath, Ct);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.SaveAsync(Postgres("b"), cts.Token));

        Assert.Single(await store.ListAsync(Ct));
        Assert.Equal(before, await File.ReadAllBytesAsync(FilePath, Ct));
    }

    [Fact]
    public void Module_registers_stores_and_respects_earlier_registrations()
    {
        var services = new ServiceCollection()
            .AddSingleton(_temp.Paths)
            .AddServiceModules(typeof(ServiceModules).Assembly);
        using (var provider = services.BuildServiceProvider())
        {
            Assert.IsType<JsonProfileStore>(provider.GetRequiredService<IProfileStore>());
            Assert.Same(provider.GetRequiredService<IProfileStore>(), provider.GetRequiredService<IProfileStore>());
            Assert.IsType<DpapiSecretStore>(provider.GetRequiredService<ISecretStore>());
        }

        var fake = new InMemoryProfileStore();
        var overridden = new ServiceCollection()
            .AddSingleton(_temp.Paths)
            .AddSingleton<IProfileStore>(fake)
            .AddServiceModules(typeof(ServiceModules).Assembly);
        using var provider2 = overridden.BuildServiceProvider();
        Assert.Same(fake, provider2.GetRequiredService<IProfileStore>());
    }
}
