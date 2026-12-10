using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Policy;
using LocalMcp.Core.Tests.Profiles;

namespace LocalMcp.Core.Tests.Policy;

/// <summary>A client policy's allowed APIs (PLAN 7g): stored in <c>client-policies.json</c> and validated.</summary>
public sealed class ClientPolicyApiTests : IDisposable
{
    private readonly TempSettings _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string FilePath => Path.Combine(_temp.Paths.SettingsDirectory, JsonClientPolicyStore.FileName);

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Allowed_apis_round_trip_through_the_file()
    {
        var id = Guid.NewGuid();
        var policy = new ClientPolicy { AllowedProfiles = ["sales"], AllowedApis = ["shop", "Graph-2"], AllowWrites = true };

        using (var store = new JsonClientPolicyStore(_temp.Paths))
        {
            await store.SaveAsync(id, policy, Ct);
        }

        using var reopened = new JsonClientPolicyStore(_temp.Paths);
        var read = reopened.Get(id);
        Assert.Equal(["shop", "Graph-2"], read.AllowedApis);
        Assert.Equal(["sales"], read.AllowedProfiles);
        Assert.True(read.AllowsApi("graph-2"));
        Assert.False(read.AllowsApi("sales"));

        using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(FilePath, Ct));
        var client = json.RootElement.GetProperty("clients")[0];
        Assert.Equal(["shop", "Graph-2"], client.GetProperty("allowedApis").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal(1, json.RootElement.GetProperty("schemaVersion").GetInt32());
    }

    [Fact]
    public async Task A_file_written_before_api_sources_allows_no_api()
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        var id = Guid.NewGuid();
        await File.WriteAllTextAsync(FilePath, $$"""{ "schemaVersion": 1, "clients": [ { "principalId": "{{id}}", "allowedProfiles": ["sales"] } ] }""", Ct);
        using var store = new JsonClientPolicyStore(_temp.Paths);

        Assert.Null(store.Problem);
        Assert.Empty(store.Get(id).AllowedApis);
        Assert.Equal(["sales"], store.Get(id).AllowedProfiles);
        Assert.Empty(ClientPolicy.RemoteDefault.AllowedApis);
    }

    public static TheoryData<string[], string> BadApis => new()
    {
        { [" "], "must have a name" },
        { ["bad name!"], "is not a valid API name" },
        { ["shop", "SHOP"], "is allowed twice" },
    };

    [Theory]
    [MemberData(nameof(BadApis))]
    public async Task Invalid_api_names_are_refused_by_the_rules_and_the_store(string[] apis, string reason)
    {
        var policy = new ClientPolicy { AllowedApis = apis };
        Assert.Contains(ClientPolicyRules.Check(policy), e => e.Contains(reason, StringComparison.Ordinal));

        using var store = new JsonClientPolicyStore(_temp.Paths);
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => store.SaveAsync(Guid.NewGuid(), policy, Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task A_file_with_an_api_twice_allows_nothing_and_is_left_unchanged()
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        var id = Guid.NewGuid();
        var content = $$"""{ "schemaVersion": 1, "clients": [ { "principalId": "{{id}}", "allowedApis": ["shop", "Shop"] } ] }""";
        await File.WriteAllTextAsync(FilePath, content, Ct);
        using var store = new JsonClientPolicyStore(_temp.Paths);

        Assert.Same(ClientPolicy.RemoteDefault, store.Get(id));
        Assert.Contains("invalid values", store.Problem, StringComparison.Ordinal);
        Assert.Equal(content, await File.ReadAllTextAsync(FilePath, Ct));
    }

    [Fact]
    public void A_policy_without_apis_is_valid()
    {
        Assert.Empty(ClientPolicyRules.Check(new ClientPolicy { AllowedProfiles = ["sales"] }));
        Assert.Empty(ClientPolicyRules.Check(new ClientPolicy { AllowedApis = ["shop", "graph"] }));
    }
}
