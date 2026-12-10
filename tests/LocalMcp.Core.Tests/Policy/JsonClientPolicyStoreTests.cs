using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Policy;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Tests.Profiles;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.Core.Tests.Policy;

public sealed class JsonClientPolicyStoreTests : IDisposable
{
    private readonly TempSettings _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string FilePath => Path.Combine(_temp.Paths.SettingsDirectory, JsonClientPolicyStore.FileName);

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Without_a_file_every_client_gets_the_remote_default()
    {
        using var store = new JsonClientPolicyStore(_temp.Paths);

        var policy = store.Get(Guid.NewGuid());

        Assert.Same(ClientPolicy.RemoteDefault, policy);
        Assert.Empty(policy.AllowedProfiles);
        Assert.False(policy.AllowWrites);
        Assert.False(policy.ReadSharedFolders);
        Assert.Equal(TimeSpan.FromSeconds(25), policy.Timeout);
        Assert.Null(store.Problem);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task A_saved_policy_round_trips_through_the_file()
    {
        var id = Guid.NewGuid();
        var other = Guid.NewGuid();
        var policy = new ClientPolicy
        {
            AllowedProfiles = ["sales", "Stock"],
            AllowWrites = false,
            ReadSharedFolders = true,
            MaxRows = 200,
            MaxBytes = 16_384,
            Timeout = TimeSpan.FromSeconds(20),
        };
        var noTimeCap = new ClientPolicy { AllowedProfiles = ["sales"], Timeout = null };

        using (var store = new JsonClientPolicyStore(_temp.Paths))
        {
            var changed = 0;
            store.Changed += (_, _) => changed++;
            await store.SaveAsync(id, policy, Ct);
            await store.SaveAsync(other, noTimeCap, Ct);
            Assert.Equal(2, changed);
            AssertSame(policy, store.Get(id));
        }

        using var reopened = new JsonClientPolicyStore(_temp.Paths);
        AssertSame(policy, reopened.Get(id));
        AssertSame(noTimeCap, reopened.Get(other));
        Assert.Null(reopened.Get(other).Timeout);
        Assert.Same(ClientPolicy.RemoteDefault, reopened.Get(Guid.NewGuid()));
        Assert.Null(reopened.Problem);
        Assert.Empty(Directory.GetFiles(_temp.Paths.SettingsDirectory, "*.tmp"));

        using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(FilePath, Ct));
        Assert.Equal(1, json.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(2, json.RootElement.GetProperty("clients").GetArrayLength());
    }

    [Fact]
    public async Task Remove_drops_the_policy_and_ignores_unknown_ids()
    {
        var id = Guid.NewGuid();
        using var store = new JsonClientPolicyStore(_temp.Paths);
        await store.SaveAsync(id, new ClientPolicy { AllowedProfiles = ["sales"] }, Ct);
        var changed = 0;
        store.Changed += (_, _) => changed++;

        await store.RemoveAsync(Guid.NewGuid(), Ct);
        Assert.Equal(0, changed);

        await store.RemoveAsync(id, Ct);
        Assert.Equal(1, changed);
        Assert.Same(ClientPolicy.RemoteDefault, store.Get(id));

        using var reopened = new JsonClientPolicyStore(_temp.Paths);
        Assert.Same(ClientPolicy.RemoteDefault, reopened.Get(id));
    }

    [Fact]
    public async Task The_stored_policy_is_a_copy_of_the_callers_list()
    {
        var id = Guid.NewGuid();
        var profiles = new List<string> { "sales" };
        using var store = new JsonClientPolicyStore(_temp.Paths);
        await store.SaveAsync(id, new ClientPolicy { AllowedProfiles = profiles }, Ct);

        profiles.Add("payroll");

        Assert.Equal(["sales"], store.Get(id).AllowedProfiles);
    }

    public static TheoryData<string> InvalidPolicies => ["rows", "bytes", "short", "long", "blank"];

    [Theory]
    [MemberData(nameof(InvalidPolicies))]
    public async Task Invalid_values_are_refused_with_usage_and_nothing_is_written(string which)
    {
        var policy = which switch
        {
            "rows" => new ClientPolicy { MaxRows = 0 },
            "bytes" => new ClientPolicy { MaxBytes = -1 },
            "short" => new ClientPolicy { Timeout = TimeSpan.FromMilliseconds(10) },
            "long" => new ClientPolicy { Timeout = TimeSpan.FromHours(2) },
            _ => new ClientPolicy { AllowedProfiles = [" "] },
        };
        using var store = new JsonClientPolicyStore(_temp.Paths);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => store.SaveAsync(Guid.NewGuid(), policy, Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task An_empty_principal_is_refused()
    {
        using var store = new JsonClientPolicyStore(_temp.Paths);
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => store.SaveAsync(Guid.Empty, new ClientPolicy(), Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
    }

    public static TheoryData<string, string> BadFiles => new()
    {
        { "not json", "is not valid JSON" },
        { "null", "is empty" },
        { """{ "clients": [] }""", "has no schemaVersion" },
        { """{ "schemaVersion": 99, "clients": [] }""", "newer version" },
        { """{ "schemaVersion": 1, "clients": [ { "allowedProfiles": ["sales"] } ] }""", "without a principalId" },
        { """{ "schemaVersion": 1, "clients": [ { "principalId": "6f1c3c55-1111-4b0e-9a55-0d5a7b7f0001", "maxRows": 0 } ] }""", "invalid values" },
        { """{ "schemaVersion": 1, "clients": [ { "principalId": "6f1c3c55-1111-4b0e-9a55-0d5a7b7f0001", "timeoutSeconds": 1e300 } ] }""", "invalid time cap" },
        { """{ "schemaVersion": 1, "clients": [ { "principalId": "6f1c3c55-1111-4b0e-9a55-0d5a7b7f0001" }, { "principalId": "6f1c3c55-1111-4b0e-9a55-0d5a7b7f0001" } ] }""", "twice" },
    };

    [Theory]
    [MemberData(nameof(BadFiles))]
    public async Task An_unusable_file_allows_nothing_is_left_unchanged_and_blocks_saving(string content, string reason)
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        await File.WriteAllTextAsync(FilePath, content, Ct);
        var known = Guid.Parse("6f1c3c55-1111-4b0e-9a55-0d5a7b7f0001");
        using var store = new JsonClientPolicyStore(_temp.Paths);

        Assert.Same(ClientPolicy.RemoteDefault, store.Get(known));
        Assert.Contains(reason, store.Problem, StringComparison.Ordinal);

        var save = await Assert.ThrowsAsync<LocalMcpException>(() => store.SaveAsync(known, new ClientPolicy { AllowedProfiles = ["sales"] }, Ct));
        Assert.Equal(ErrorCode.Internal, save.Code);
        var remove = await Assert.ThrowsAsync<LocalMcpException>(() => store.RemoveAsync(known, Ct));
        Assert.Equal(ErrorCode.Internal, remove.Code);
        Assert.Equal(content, await File.ReadAllTextAsync(FilePath, Ct));
    }

    [Fact]
    public async Task A_file_fixed_on_disk_is_used_by_the_next_save()
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        await File.WriteAllTextAsync(FilePath, "broken", Ct);
        using var store = new JsonClientPolicyStore(_temp.Paths);
        Assert.NotNull(store.Problem);

        File.Delete(FilePath);
        var id = Guid.NewGuid();
        await store.SaveAsync(id, new ClientPolicy { AllowedProfiles = ["sales"] }, Ct);

        Assert.Null(store.Problem);
        Assert.Equal(["sales"], store.Get(id).AllowedProfiles);
    }

    [Fact]
    public async Task Missing_values_in_a_hand_written_file_take_the_restrictive_defaults()
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        var id = Guid.NewGuid();
        await File.WriteAllTextAsync(FilePath, $$"""
            // Comments and trailing commas are accepted.
            { "schemaVersion": 1, "clients": [ { "principalId": "{{id}}", }, ], }
            """, Ct);
        using var store = new JsonClientPolicyStore(_temp.Paths);

        var policy = store.Get(id);

        Assert.Null(store.Problem);
        Assert.Empty(policy.AllowedProfiles);
        Assert.False(policy.AllowWrites);
        Assert.False(policy.ReadSharedFolders);
        Assert.Equal(TimeSpan.FromSeconds(25), policy.Timeout);
    }

    [Fact]
    public void The_module_registers_the_store()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_temp.Paths);
        services.AddServiceModules(typeof(JsonClientPolicyStore).Assembly);
        using var provider = services.BuildServiceProvider();

        Assert.IsType<JsonClientPolicyStore>(provider.GetRequiredService<IClientPolicyStore>());
    }

    private static void AssertSame(ClientPolicy expected, ClientPolicy actual)
    {
        Assert.Equal(expected.AllowedProfiles, actual.AllowedProfiles);
        Assert.Equal(expected.AllowWrites, actual.AllowWrites);
        Assert.Equal(expected.ReadSharedFolders, actual.ReadSharedFolders);
        Assert.Equal(expected.MaxRows, actual.MaxRows);
        Assert.Equal(expected.MaxBytes, actual.MaxBytes);
        Assert.Equal(expected.Timeout, actual.Timeout);
    }
}
