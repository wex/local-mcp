using System.Globalization;
using LocalMcp.Core.Apis;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Tests.Profiles;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.Core.Tests.Apis;

public sealed class JsonApiSourceStoreTests : IDisposable
{
    private readonly TempSettings _temp = new();
    private readonly InMemoryProfileStore _profiles = new(TestProfiles.Sqlite("warehouse"));

    private static CancellationToken Ct => ApiKit.Ct;

    private string FilePath => Path.Combine(_temp.Paths.SettingsDirectory, JsonApiSourceStore.FileName);

    public void Dispose() => _temp.Dispose();

    private JsonApiSourceStore NewStore() => new(_temp.Paths, _profiles);

    private static ApiSource Full() => new()
    {
        Name = "crm",
        Description = "Customers and deals.",
        Kind = ApiKind.Rest,
        BaseUrl = "https://api.crm.example/v2",
        Auth = new ApiAuth { Kind = ApiAuthKind.ClientCredentials, UserName = "client", TokenUrl = "https://login.crm.example/token?tenant=1", Scope = "read", Audience = "crm" },
        AllowedPaths = ["/customers", "/deals"],
        ReadPostPaths = ["/search"],
        DefaultHeaders = new Dictionary<string, string> { ["Accept-Version"] = "2" },
        AllowedRequestHeaders = ["X-Tenant"],
        OpenApiUrl = "/openapi.json",
        WriteMode = WriteMode.Ask,
        ResponseCeiling = new ApiLimits(4096, TimeSpan.FromSeconds(10)),
        LoadCeiling = new LoadLimits(1000, 1 << 20, TimeSpan.FromMinutes(2)),
        RequestsPerMinute = 120,
        EnabledForAgents = false,
    };

    [Fact]
    public async Task Missing_file_means_no_sources_and_is_not_created()
    {
        using var store = NewStore();
        Assert.Empty(await store.ListAsync(Ct));
        Assert.Null(await store.FindAsync("x", Ct));
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task Sources_round_trip_through_the_file()
    {
        var crm = Full();
        var graph = new ApiSource { Name = "Graph.QL-1", Kind = ApiKind.GraphQl, BaseUrl = "http://localhost:4000/graphql" };
        using (var store = NewStore())
        {
            await store.SaveAsync(crm, Ct);
            await store.SaveAsync(graph, Ct);
        }

        using var reread = NewStore();
        var list = await reread.ListAsync(Ct);
        Assert.Equal(["crm", "Graph.QL-1"], list.Select(s => s.Name));
        var back = (await reread.FindAsync("CRM", Ct))!;
        Assert.Equal(crm.Id, back.Id);
        Assert.Equal(crm.Auth, back.Auth);
        Assert.Equal(crm.AllowedPaths, back.AllowedPaths);
        Assert.Equal(crm.ReadPostPaths, back.ReadPostPaths);
        Assert.Equal("2", back.DefaultHeaders["Accept-Version"]);
        Assert.Equal(crm.AllowedRequestHeaders, back.AllowedRequestHeaders);
        Assert.Equal(crm.OpenApiUrl, back.OpenApiUrl);
        Assert.Equal(WriteMode.Ask, back.WriteMode);
        Assert.Equal(crm.ResponseCeiling, back.ResponseCeiling);
        Assert.Equal(crm.LoadCeiling, back.LoadCeiling);
        Assert.Equal(120, back.RequestsPerMinute);
        Assert.False(back.EnabledForAgents);
        Assert.Equal(ApiLimits.Default, list.Single(s => s.Name == "Graph.QL-1").ResponseCeiling);

        var text = await File.ReadAllTextAsync(FilePath, Ct);
        Assert.Contains("\"schemaVersion\": 1", text, StringComparison.Ordinal);
        Assert.Contains("\"ClientCredentials\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Save_updates_by_id_remove_removes_and_both_raise_changed()
    {
        using var store = NewStore();
        var changes = 0;
        store.Changed += (_, _) => changes++;
        var crm = Full();
        await store.SaveAsync(crm, Ct);
        await store.SaveAsync(crm with { Name = "crm2" }, Ct);
        Assert.Equal(["crm2"], (await store.ListAsync(Ct)).Select(s => s.Name));
        await store.RemoveAsync(crm.Id, Ct);
        await store.RemoveAsync(crm.Id, Ct);
        Assert.Empty(await store.ListAsync(Ct));
        Assert.Equal(3, changes);
    }

    [Fact]
    public async Task Names_are_unique_among_apis_and_profiles()
    {
        using var store = NewStore();
        await store.SaveAsync(Full(), Ct);

        var api = await Expect.FailsAsync(() => store.SaveAsync(Full() with { Id = Guid.NewGuid(), Name = "CRM" }, Ct), ErrorCode.Usage);
        Assert.Equal("An API named 'CRM' already exists.", api.Message);

        var profile = await Expect.FailsAsync(() => store.SaveAsync(Full() with { Id = Guid.NewGuid(), Name = "Warehouse" }, Ct), ErrorCode.Usage);
        Assert.Equal("A profile named 'warehouse' already exists; APIs and profiles share the same names.", profile.Message);
    }

    public static TheoryData<string, Func<ApiSource, ApiSource>> Invalid => new()
    {
        { "has no id", s => s with { Id = Guid.Empty } },
        { "API name must be", s => s with { Name = "has space" } },
        { "API name must be", s => s with { Name = new string('a', 65) } },
        { "unknown kind", s => s with { Kind = (ApiKind)9 } },
        { "unknown write mode", s => s with { WriteMode = (WriteMode)9 } },
        { "base URL is empty", s => s with { BaseUrl = " " } },
        { "full URL", s => s with { BaseUrl = "/v1" } },
        { "full URL", s => s with { BaseUrl = "ftp://x.example/" } },
        { "must use https", s => s with { BaseUrl = "http://api.example.com/v1" } },
        { "must use https", s => s with { BaseUrl = "http://192.168.1.5/v1" } },
        { "user name or password", s => s with { BaseUrl = "https://u:p@api.example.com/" } },
        { "query (?...) or a fragment", s => s with { BaseUrl = "https://api.example.com/?api_key=1" } },
        { "query (?...) or a fragment", s => s with { BaseUrl = "https://api.example.com/#x" } },
        { "unknown authentication kind", s => s with { Auth = new ApiAuth { Kind = (ApiAuthKind)9 } } },
        { "Name the header", s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.ApiKeyHeader } } },
        { "Name the header", s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.ApiKeyQuery, Name = " " } } },
        { "not a valid header name", s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.ApiKeyHeader, Name = "X Key" } } },
        { "cannot be sent in the 'Cookie' header", s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.ApiKeyHeader, Name = "Cookie" } } },
        { "cannot be sent in the 'Host' header", s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.ApiKeyHeader, Name = "Host" } } },
        { "not a valid query parameter name", s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.ApiKeyQuery, Name = "a&b" } } },
        { "needs a user name", s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.Basic } } },
        { "cannot contain ':'", s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.Basic, UserName = "a:b" } } },
        { "need a client id", s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.ClientCredentials, TokenUrl = "https://login.example/token" } } },
        { "token URL must be", s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.ClientCredentials, UserName = "c" } } },
        { "token URL must be", s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.ClientCredentials, UserName = "c", TokenUrl = "http://login.example/token" } } },
        { "control characters", s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.ClientCredentials, UserName = "c", Scope = "a\nb", TokenUrl = "https://l.example/t" } } },
        { "not a valid path", s => s with { AllowedPaths = ["/v1/../admin"] } },
        { "not a valid path", s => s with { AllowedPaths = ["/v1/%2e%2e"] } },
        { "not a valid path", s => s with { AllowedPaths = ["/search?x"] } },
        { "not a valid path", s => s with { AllowedPaths = [""] } },
        { "not a valid path", s => s with { ReadPostPaths = ["https://evil.example/"] } },
        { "At most 100 paths", s => s with { AllowedPaths = [.. Enumerable.Range(0, 101).Select(i => $"/p{i}")] } },
        { "set by local-mcp", s => s with { DefaultHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer x" } } },
        { "set by local-mcp", s => s with { DefaultHeaders = new Dictionary<string, string> { ["Cookie"] = "a=b" } } },
        { "set by local-mcp", s => s with { DefaultHeaders = new Dictionary<string, string> { ["Proxy-Foo"] = "x" } } },
        { "set by local-mcp", s => s with { DefaultHeaders = new Dictionary<string, string> { ["Connection"] = "close" } } },
        { "set by local-mcp", s => s with { DefaultHeaders = new Dictionary<string, string> { ["User-Agent"] = "me" } } },
        { "set by local-mcp", s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.ApiKeyHeader, Name = "X-Key" }, DefaultHeaders = new Dictionary<string, string> { ["x-key"] = "v" } } },
        { "line breaks", s => s with { DefaultHeaders = new Dictionary<string, string> { ["X-A"] = "a\r\nX-B: b" } } },
        { "not a valid header name", s => s with { DefaultHeaders = new Dictionary<string, string> { ["X A"] = "b" } } },
        { "set by local-mcp", s => s with { AllowedRequestHeaders = ["Host"] } },
        { "set by local-mcp", s => s with { AllowedRequestHeaders = ["Content-Length"] } },
        { "listed twice", s => s with { AllowedRequestHeaders = ["X-A", "x-a"] } },
        { "OpenAPI URL", s => s with { OpenApiUrl = "https://other.example/openapi.json" } },
        { "OpenAPI URL", s => s with { OpenApiUrl = "http://api.crm.example/openapi.json" } },
        { "OpenAPI URL", s => s with { OpenApiUrl = "../openapi.json" } },
        { "response size limit", s => s with { ResponseCeiling = new ApiLimits(0, TimeSpan.FromSeconds(1)) } },
        { "response size limit", s => s with { ResponseCeiling = new ApiLimits(17L * 1024 * 1024, TimeSpan.FromSeconds(1)) } },
        { "response timeout", s => s with { ResponseCeiling = new ApiLimits(10, TimeSpan.Zero) } },
        { "load row and byte limits", s => s with { LoadCeiling = new LoadLimits(0, 10, TimeSpan.FromSeconds(1)) } },
        { "load timeout", s => s with { LoadCeiling = new LoadLimits(null, 10, TimeSpan.FromDays(30)) } },
        { "between 1 and 6000", s => s with { RequestsPerMinute = 0 } },
        { "between 1 and 6000", s => s with { RequestsPerMinute = 6001 } },
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public async Task Invalid_sources_are_refused(string expected, Func<ApiSource, ApiSource> change)
    {
        using var store = NewStore();
        var e = await Expect.FailsAsync(() => store.SaveAsync(change(Full()), Ct), ErrorCode.Usage);
        Assert.Contains(expected, e.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(FilePath));
    }

    [Theory]
    [InlineData("https://api.crm.example/openapi.json")]
    [InlineData("/openapi.json?format=json")]
    [InlineData("docs/openapi.json")]
    public async Task OpenApi_urls_on_the_same_origin_or_under_the_base_are_valid(string url)
    {
        using var store = NewStore();
        await store.SaveAsync(Full() with { OpenApiUrl = url }, Ct);
    }

    [Fact]
    public async Task Validation_messages_are_in_finnish_for_the_ui()
    {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fi-FI");
        try
        {
            using var store = NewStore();
            var e = await Expect.FailsAsync(() => store.SaveAsync(Full() with { RequestsPerMinute = 0 }, Ct), ErrorCode.Usage);
            Assert.Equal("The request limit must be between 1 and 6000 requests per minute.", e.Message);
            Assert.Equal("Pyyntörajan on oltava 1–6000 pyyntöä minuutissa.", CoreText.ForUser(e));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Theory]
    [InlineData("{ not json", "is not valid JSON (line 1)")]
    [InlineData("", "is not valid JSON")]
    [InlineData("null", "it is empty")]
    [InlineData("{\"sources\":[]}", "it has no schemaVersion")]
    [InlineData("{\"schemaVersion\":2,\"sources\":[]}", "newer version of local-mcp (schema version 2, this version reads 1)")]
    [InlineData("{\"schemaVersion\":1,\"sources\":[null]}", "API 1 is null")]
    [InlineData("{\"schemaVersion\":1,\"sources\":[{\"id\":\"9b6c1a54-1111-4c4c-9c9c-000000000001\",\"name\":\"a\",\"kind\":\"rest\"}]}", "API 1 has no 'baseUrl'")]
    [InlineData("{\"schemaVersion\":1,\"sources\":[{\"id\":\"9b6c1a54-1111-4c4c-9c9c-000000000001\",\"name\":\"a\",\"kind\":\"rest\",\"baseUrl\":\"http://evil.example\"}]}", "API 1 is invalid: The base URL must use https")]
    [InlineData("{\"schemaVersion\":1,\"sources\":[{\"id\":\"9b6c1a54-1111-4c4c-9c9c-000000000001\",\"name\":\"a\",\"kind\":\"rest\",\"baseUrl\":\"https://a.example\"},{\"id\":\"9b6c1a54-1111-4c4c-9c9c-000000000001\",\"name\":\"b\",\"kind\":\"rest\",\"baseUrl\":\"https://a.example\"}]}", "API 2 has the same id")]
    [InlineData("{\"schemaVersion\":1,\"sources\":[{\"id\":\"9b6c1a54-1111-4c4c-9c9c-000000000001\",\"name\":\"a\",\"kind\":\"rest\",\"baseUrl\":\"https://a.example\"},{\"id\":\"9b6c1a54-1111-4c4c-9c9c-000000000002\",\"name\":\"A\",\"kind\":\"rest\",\"baseUrl\":\"https://a.example\"}]}", "API 2 has the same name as an earlier one ('A')")]
    [InlineData("{\"schemaVersion\":1,\"sources\":[{\"id\":\"9b6c1a54-1111-4c4c-9c9c-000000000001\",\"name\":\"a\",\"kind\":\"soap\",\"baseUrl\":\"https://a.example\"}]}", "is not valid JSON")]
    public async Task An_unusable_file_is_never_overwritten_and_every_call_says_why(string content, string reason)
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        await File.WriteAllTextAsync(FilePath, content, Ct);
        var before = await File.ReadAllBytesAsync(FilePath, Ct);
        using var store = NewStore();

        var list = await Expect.FailsAsync(() => store.ListAsync(Ct), ErrorCode.Internal);
        Assert.Contains(FilePath, list.Message, StringComparison.Ordinal);
        Assert.Contains(reason, list.Message, StringComparison.Ordinal);
        await Expect.FailsAsync(() => store.FindAsync("a", Ct), ErrorCode.Internal);
        await Expect.FailsAsync(() => store.SaveAsync(Full(), Ct), ErrorCode.Internal);
        await Expect.FailsAsync(() => store.RemoveAsync(Guid.NewGuid(), Ct), ErrorCode.Internal);

        Assert.Equal(before, await File.ReadAllBytesAsync(FilePath, Ct));
    }

    [Fact]
    public async Task A_fixed_file_is_read_on_the_next_call()
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        await File.WriteAllTextAsync(FilePath, "{ broken", Ct);
        using var store = NewStore();
        await Expect.FailsAsync(() => store.ListAsync(Ct), ErrorCode.Internal);

        await File.WriteAllTextAsync(FilePath, "{\"schemaVersion\":1,\"sources\":[]}", Ct);
        Assert.Empty(await store.ListAsync(Ct));
    }

    [Fact]
    public async Task Writes_leave_no_temporary_files()
    {
        using var store = NewStore();
        await store.SaveAsync(Full(), Ct);
        await store.SaveAsync(Full() with { Id = Guid.NewGuid(), Name = "other" }, Ct);
        Assert.Equal([FilePath], Directory.GetFiles(_temp.Paths.SettingsDirectory));
    }

    [Fact]
    public void The_module_registers_the_store_the_client_and_the_loader()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_temp.Paths);
        services.AddSingleton<IProfileStore>(_profiles);
        services.AddSingleton<ISecretStore>(new InMemorySecretStore());
        services.AddSingleton(TimeProvider.System);
        new ApisModule().Register(services);
        using var provider = services.BuildServiceProvider();

        Assert.IsType<JsonApiSourceStore>(provider.GetRequiredService<IApiSourceStore>());
        Assert.IsType<ApiClient>(provider.GetRequiredService<IApiClient>());
        Assert.IsType<ApiWorkspaceLoader>(provider.GetRequiredService<IApiWorkspaceLoader>());
        _ = provider.GetRequiredService<AppPaths>();
    }
}
