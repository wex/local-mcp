using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;

namespace LocalMcp.Core.Tests.Packages;

/// <summary>WP 11D: API source templates in project packages (PLAN 7i, <c>apis.json</c>).</summary>
public sealed class ApiTemplatePackageTests
{
    private const string Secret = "Sup3r-Secret-Token-9f2c";
    private const string Tenant = "tenant-acme-4711";

    private static CancellationToken Ct => PackageFixture.Ct;

    private static ApiSource Crm() => new()
    {
        Name = "crm-api",
        Description = "Customers and orders.\nRead with /v1/customers.",
        Kind = ApiKind.Rest,
        BaseUrl = "https://api.example.test/v1",
        Auth = new ApiAuth
        {
            Kind = ApiAuthKind.ClientCredentials,
            UserName = "client-42",
            TokenUrl = "https://login.example.test/oauth/token",
            Scope = "crm.read",
            Audience = "https://api.example.test",
        },
        AllowedPaths = ["/customers", "/orders"],
        ReadPostPaths = ["/customers/search"],
        DefaultHeaders = new Dictionary<string, string> { ["X-Tenant"] = Tenant, ["Accept-Version"] = "2" },
        AllowedRequestHeaders = ["X-Request-Id"],
        OpenApiUrl = "/openapi.json",
        WriteMode = WriteMode.Allow,
        ResponseCeiling = new ApiLimits(64 * 1024, TimeSpan.FromSeconds(45)),
        LoadCeiling = new LoadLimits(50_000, 512L * 1024 * 1024, TimeSpan.FromMinutes(20)),
        RequestsPerMinute = 120,
        EnabledForAgents = true,
    };

    private static ApiSource Graph() => new()
    {
        Name = "gql",
        Kind = ApiKind.GraphQl,
        BaseUrl = "https://api.example.test/graphql",
        Auth = new ApiAuth { Kind = ApiAuthKind.ApiKeyHeader, Name = "X-Api-Key" },
        WriteMode = WriteMode.Ask,
    };

    private static async Task<PackageFixture> SenderAsync()
    {
        var sender = new PackageFixture();
        var crm = Crm();
        var graph = Graph();
        await sender.Apis.SaveAsync(crm, Ct);
        await sender.Apis.SaveAsync(graph, Ct);
        await sender.Secrets.SetAsync(crm.Id, SecretKind.Password, Secret, Ct);
        await sender.Secrets.SetAsync(graph.Id, SecretKind.Password, Secret + "-graph", Ct);
        return sender;
    }

    /// <summary>Every entry of the package, unpacked, as text.</summary>
    private static Dictionary<string, string> Entries(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        return archive.Entries.ToDictionary(
            e => e.FullName,
            e =>
            {
                using var reader = new StreamReader(e.Open(), Encoding.UTF8);
                return reader.ReadToEnd();
            });
    }

    [Fact]
    public async Task Exported_templates_never_carry_the_secret_id_write_mode_or_enabled_state()
    {
        await using var sender = await SenderAsync();
        var path = sender.File("apis.lmcp");
        var ids = (await sender.Apis.ListAsync(Ct)).Select(a => a.Id.ToString()).ToList();

        await sender.Service.ExportAsync(new PackageExportRequest { Apis = ["crm-api", "gql"], CreatedBy = "Niko" }, path, Ct);

        var entries = Entries(path);
        Assert.Equal(["apis.json", "manifest.json"], entries.Keys.Order(StringComparer.Ordinal));
        var all = string.Concat(entries.Values) + Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path, Ct));
        Assert.DoesNotContain(Secret, all, StringComparison.Ordinal);
        foreach (var id in ids)
        {
            Assert.DoesNotContain(id, all, StringComparison.OrdinalIgnoreCase);
        }

        var apis = JsonNode.Parse(entries["apis.json"])!["apis"]!.AsArray();
        Assert.Equal(2, apis.Count);
        foreach (var api in apis.Select(a => a!.AsObject()))
        {
            Assert.DoesNotContain(api, p => p.Key is "id" or "secret" or "writeMode" or "enabledForAgents");
        }

        var crm = apis.Single(a => (string?)a!["name"] == "crm-api")!;
        Assert.Equal("Rest", (string?)crm["kind"]);
        Assert.Equal("ClientCredentials", (string?)crm["auth"]!["kind"]);
        Assert.Equal("client-42", (string?)crm["auth"]!["userName"]);
        Assert.Equal(Tenant, (string?)crm["defaultHeaders"]!["X-Tenant"]);
        Assert.Equal(45_000, (long)crm["responseCeiling"]!["timeoutMs"]!);

        var manifest = JsonNode.Parse(entries["manifest.json"])!;
        Assert.Equal(ProjectPackageFormat.VersionWithoutPython, (int)manifest["formatVersion"]!);
        Assert.Equal(["crm-api", "gql"], manifest["apis"]!.AsArray().Select(n => (string?)n).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Default_headers_stay_out_when_the_user_unticks_them()
    {
        await using var sender = await SenderAsync();
        var path = sender.File("no-headers.lmcp");

        await sender.Service.ExportAsync(new PackageExportRequest { Apis = ["crm-api"], IncludeApiHeaders = false }, path, Ct);

        var text = Entries(path)["apis.json"];
        Assert.DoesNotContain(Tenant, text, StringComparison.Ordinal);
        Assert.DoesNotContain("Accept-Version", text, StringComparison.Ordinal);
        Assert.Contains("X-Request-Id", text, StringComparison.Ordinal); // allowed request headers are names only and stay

        await using var recipient = new PackageFixture();
        var preview = await recipient.Service.OpenAsync(path, Ct);
        Assert.Empty(Assert.Single(preview.Apis).Api.DefaultHeaders);
    }

    [Fact]
    public async Task Templates_round_trip_and_arrive_disabled_never_writing_and_without_a_secret()
    {
        await using var sender = await SenderAsync();
        await using var recipient = new PackageFixture();
        var path = sender.File("apis.lmcp");
        var original = Crm();
        await sender.Service.ExportAsync(new PackageExportRequest { Apis = ["crm-api", "gql"] }, path, Ct);

        var preview = await recipient.Service.OpenAsync(path, Ct);

        Assert.Empty(preview.Scripts);
        Assert.Empty(preview.Profiles);
        Assert.All(preview.Apis, a => Assert.False(a.NameTaken));
        var crm = preview.Apis.Single(a => a.Api.Name == "crm-api").Api;
        Assert.Equal((original.Description, ApiKind.Rest, original.BaseUrl), (crm.Description, crm.Kind, crm.BaseUrl));
        Assert.Equal(original.Auth, crm.Auth);
        Assert.Equal(original.AllowedPaths, crm.AllowedPaths);
        Assert.Equal(original.ReadPostPaths, crm.ReadPostPaths);
        Assert.Equal(original.DefaultHeaders.OrderBy(h => h.Key, StringComparer.Ordinal), crm.DefaultHeaders.OrderBy(h => h.Key, StringComparer.Ordinal));
        Assert.Equal(original.AllowedRequestHeaders, crm.AllowedRequestHeaders);
        Assert.Equal(original.OpenApiUrl, crm.OpenApiUrl);
        Assert.Equal(original.ResponseCeiling, crm.ResponseCeiling);
        Assert.Equal(original.LoadCeiling, crm.LoadCeiling);
        Assert.Equal(120, crm.RequestsPerMinute);
        var graph = preview.Apis.Single(a => a.Api.Name == "gql").Api;
        Assert.Equal(new ApiAuth { Kind = ApiAuthKind.ApiKeyHeader, Name = "X-Api-Key" }, graph.Auth);

        var result = await recipient.Service.ImportAsync(
            preview.Id,
            new PackageImportRequest { Apis = new Dictionary<string, string> { ["crm-api"] = "crm-api", ["gql"] = "board-gql" } },
            Ct);

        Assert.Equal(["crm-api", "board-gql"], result.Apis);
        Assert.Empty(result.Profiles);
        var senderIds = (await sender.Apis.ListAsync(Ct)).Select(a => a.Id).ToHashSet();
        var imported = await recipient.Apis.ListAsync(Ct);
        Assert.Equal(["board-gql", "crm-api"], imported.Select(a => a.Name));
        foreach (var api in imported)
        {
            Assert.False(api.EnabledForAgents);
            Assert.Equal(WriteMode.Never, api.WriteMode);
            Assert.DoesNotContain(api.Id, senderIds);
            Assert.Null(await recipient.Secrets.GetAsync(api.Id, SecretKind.Password, Ct));
        }

        var importedCrm = imported.Single(a => a.Name == "crm-api");
        Assert.Equal(original.Auth, importedCrm.Auth);
        Assert.Equal(original.AllowedPaths, importedCrm.AllowedPaths);
        Assert.Equal(original.DefaultHeaders["X-Tenant"], importedCrm.DefaultHeaders["X-Tenant"]);
        Assert.Equal(original.LoadCeiling, importedCrm.LoadCeiling);
        Assert.Equal(ApiKind.GraphQl, imported.Single(a => a.Name == "board-gql").Kind);
    }

    [Fact]
    public async Task Apis_go_alongside_scripts_and_profiles_and_an_unknown_name_writes_nothing()
    {
        await using var sender = await SenderAsync();
        await sender.Profiles.SaveAsync(new Profile { Name = "local_db", Kind = DatabaseKind.Sqlite, ConnectionString = "Data Source=C:\\data\\x.db" }, Ct);
        var path = sender.File("mixed.lmcp");

        var result = await sender.Service.ExportAsync(new PackageExportRequest { Profiles = ["local_db"], Apis = ["gql"] }, path, Ct);
        Assert.Equal(1, result.Profiles);
        Assert.Equal(["apis.json", "manifest.json", "profiles.json"], Entries(path).Keys.Order(StringComparer.Ordinal));

        var missing = sender.File("missing.lmcp");
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => sender.Service.ExportAsync(new PackageExportRequest { Apis = ["nope"] }, missing, Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("no API named 'nope'", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(missing));
    }

    [Fact]
    public async Task Names_taken_by_an_api_or_a_profile_are_marked_and_refused_before_anything_is_imported()
    {
        await using var sender = await SenderAsync();
        await sender.Profiles.SaveAsync(new Profile { Name = "warehouse", Kind = DatabaseKind.Sqlite, ConnectionString = "Data Source=C:\\data\\w.db" }, Ct);
        var path = sender.File("apis.lmcp");
        await sender.Service.ExportAsync(new PackageExportRequest { Apis = ["crm-api", "gql"], Profiles = ["warehouse"] }, path, Ct);

        await using var recipient = new PackageFixture();
        await recipient.Profiles.SaveAsync(new Profile { Name = "crm-api", Kind = DatabaseKind.Sqlite, ConnectionString = "Data Source=C:\\data\\c.db" }, Ct);
        await recipient.Apis.SaveAsync(Graph() with { Id = Guid.NewGuid() }, Ct);
        await recipient.Apis.SaveAsync(Graph() with { Id = Guid.NewGuid(), Name = "warehouse" }, Ct);

        var preview = await recipient.Service.OpenAsync(path, Ct);

        Assert.True(preview.Apis.Single(a => a.Api.Name == "crm-api").NameTaken); // a profile has it
        Assert.True(preview.Apis.Single(a => a.Api.Name == "gql").NameTaken); // an API has it
        Assert.True(Assert.Single(preview.Profiles).NameTaken); // profiles and APIs share names

        async Task ImportRefusedAsync(PackageImportRequest request, string expected)
        {
            var ex = await Assert.ThrowsAsync<LocalMcpException>(() => recipient.Service.ImportAsync(preview.Id, request, Ct));
            Assert.Equal(ErrorCode.Usage, ex.Code);
            Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
            Assert.Equal(["gql", "warehouse"], (await recipient.Apis.ListAsync(Ct)).Select(a => a.Name));
            Assert.Equal(["crm-api"], (await recipient.Profiles.ListAsync(Ct)).Select(p => p.Name));
        }

        await ImportRefusedAsync(new PackageImportRequest { Apis = new Dictionary<string, string> { ["crm-api"] = "crm-api" } }, "An API or profile named 'crm-api' already exists");
        await ImportRefusedAsync(new PackageImportRequest { Apis = new Dictionary<string, string> { ["gql"] = "GQL" } }, "named 'GQL' already exists");
        await ImportRefusedAsync(new PackageImportRequest { Profiles = new Dictionary<string, string> { ["warehouse"] = "warehouse" } }, "named 'warehouse' already exists");
        await ImportRefusedAsync(
            new PackageImportRequest
            {
                Profiles = new Dictionary<string, string> { ["warehouse"] = "shared" },
                Apis = new Dictionary<string, string> { ["gql"] = "shared" },
            },
            "named 'shared' already exists");
        await ImportRefusedAsync(new PackageImportRequest { Apis = new Dictionary<string, string> { ["crm-api"] = "crm 2" } }, "'crm 2' is not a valid API name");
        await ImportRefusedAsync(new PackageImportRequest { Apis = new Dictionary<string, string> { ["other"] = "other" } }, "no API named 'other'");
        await ImportRefusedAsync(
            new PackageImportRequest { Apis = new Dictionary<string, string> { ["crm-api"] = "same", ["gql"] = "SAME" } },
            "named 'SAME' already exists");

        var result = await recipient.Service.ImportAsync(
            preview.Id,
            new PackageImportRequest
            {
                Profiles = new Dictionary<string, string> { ["warehouse"] = "warehouse_2" },
                Apis = new Dictionary<string, string> { ["crm-api"] = "crm-api_2", ["gql"] = "gql_2" },
            },
            Ct);
        Assert.Equal(["crm-api_2", "gql_2"], result.Apis);
        Assert.Equal(["warehouse_2"], result.Profiles);
    }

    // ---- Crafted packages: apis.json is untrusted ----

    private static JsonObject Template(string name = "shop") => new()
    {
        ["name"] = name,
        ["description"] = "A shop.",
        ["kind"] = "Rest",
        ["baseUrl"] = "https://shop.example.test/api",
        ["auth"] = new JsonObject { ["kind"] = "Bearer" },
        ["allowedPaths"] = new JsonArray("/products"),
        ["readPostPaths"] = new JsonArray(),
        ["defaultHeaders"] = new JsonObject { ["Accept-Version"] = "3" },
        ["allowedRequestHeaders"] = new JsonArray("X-Trace"),
        ["openApiUrl"] = "/openapi.json",
        ["responseCeiling"] = new JsonObject { ["maxBytes"] = 32768, ["timeoutMs"] = 30000 },
        ["loadCeiling"] = new JsonObject { ["maxBytes"] = 1048576, ["timeoutMs"] = 600000 },
        ["requestsPerMinute"] = 60,
    };

    private static void WriteApis(string path, params JsonObject[] templates) =>
        WriteApis(path, templates.Select(t => (string)t["name"]!).ToArray(), CraftedPackages.Utf8(new JsonObject { ["apis"] = new JsonArray(templates.Select(t => (JsonNode?)t).ToArray()) }));

    private static void WriteApis(string path, string[] listed, byte[] apisJson)
    {
        var manifest = CraftedPackages.Manifest();
        manifest["apis"] = new JsonArray(listed.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
        CraftedPackages.WriteRaw(path, ("manifest.json", CraftedPackages.Utf8(manifest)), ("apis.json", apisJson));
    }

    private static async Task<string> RefusedAsync(PackageFixture fx, string path)
    {
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Service.OpenAsync(path, Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.StartsWith("The package cannot be opened.", ex.Message, StringComparison.Ordinal);
        Assert.True(!Directory.Exists(fx.ImportRoot) || Directory.GetFileSystemEntries(fx.ImportRoot).Length == 0);
        return ex.Message;
    }

    [Fact]
    public async Task A_crafted_package_with_only_an_api_opens_and_ignores_fields_it_does_not_know()
    {
        await using var fx = new PackageFixture();
        var path = fx.File("crafted.lmcp");
        var template = Template();
        template["secret"] = "smuggled";
        template["id"] = Guid.NewGuid().ToString();
        template["writeMode"] = "Allow";
        template["enabledForAgents"] = true;
        WriteApis(path, template);

        var preview = await fx.Service.OpenAsync(path, Ct);
        var api = Assert.Single(preview.Apis).Api;
        Assert.Equal(("shop", "https://shop.example.test/api", ApiAuthKind.Bearer), (api.Name, api.BaseUrl, api.Auth.Kind));
        Assert.Equal("3", api.DefaultHeaders["Accept-Version"]);

        await fx.Service.ImportAsync(preview.Id, new PackageImportRequest { Apis = new Dictionary<string, string> { ["shop"] = "shop" } }, Ct);

        var imported = Assert.Single(await fx.Apis.ListAsync(Ct));
        Assert.False(imported.EnabledForAgents);
        Assert.Equal(WriteMode.Never, imported.WriteMode);
        Assert.NotEqual(Guid.Parse((string)template["id"]!), imported.Id);
        Assert.Null(await fx.Secrets.GetAsync(imported.Id, SecretKind.Password, Ct));
    }

    [Fact]
    public async Task Fields_of_another_authentication_kind_are_dropped()
    {
        await using var fx = new PackageFixture();
        var path = fx.File("crafted.lmcp");
        var template = Template();
        template["auth"] = new JsonObject { ["kind"] = "bearer", ["name"] = "X-Key", ["userName"] = "someone", ["tokenUrl"] = "https://evil.example.test/token" };
        WriteApis(path, template);

        var preview = await fx.Service.OpenAsync(path, Ct);

        Assert.Equal(new ApiAuth { Kind = ApiAuthKind.Bearer }, Assert.Single(preview.Apis).Api.Auth);
    }

    public static TheoryData<string, string> BadTemplates => new()
    {
        { """{"baseUrl":"http://shop.example.test/api"}""", "must use https" },
        { """{"baseUrl":"https://shop.example.test/api?key=1"}""", "must not have a query" },
        { """{"baseUrl":"https://user:pw@shop.example.test/api"}""", "user name or password" },
        { """{"baseUrl":"ftp://shop.example.test"}""", "full URL" },
        { """{"baseUrl":null}""", "base URL is empty" },
        { """{"defaultHeaders":{"Authorization":"Bearer x"}}""", "'Authorization' header is set by local-mcp" },
        { """{"defaultHeaders":{"Cookie":"a=b"}}""", "'Cookie' header is set by local-mcp" },
        { """{"defaultHeaders":{"Host":"evil.example.test"}}""", "'Host' header is set by local-mcp" },
        { """{"defaultHeaders":{"Proxy-Thing":"x"}}""", "set by local-mcp" },
        { """{"defaultHeaders":{"X-A":"line\r\nInjected: yes"}}""", "must not contain line breaks" },
        { """{"defaultHeaders":{"X-A":null}}""", "must not contain line breaks" },
        { """{"defaultHeaders":{"X-A":"1","x-a":"2"}}""", "listed twice" },
        { """{"defaultHeaders":{"Bad Name":"1"}}""", "not a valid header name" },
        { """{"allowedRequestHeaders":["Cookie"]}""", "'Cookie' header is set by local-mcp" },
        { """{"allowedRequestHeaders":[null]}""", "not a valid header name" },
        { """{"auth":{"kind":"ApiKeyHeader","name":"Cookie"}}""", "cannot be sent in the 'Cookie' header" },
        { """{"auth":{"kind":"ApiKeyHeader","name":"X-Key"},"defaultHeaders":{"X-Key":"guess"}}""", "'X-Key' header is set by local-mcp" },
        { """{"auth":{"kind":"ClientCredentials","userName":"c","tokenUrl":"http://login.example.test/token"}}""", "token URL" },
        { """{"auth":{"kind":"Basic","userName":"a:b"}}""", "cannot contain ':'" },
        { """{"auth":{"kind":"Basic","userName":"line\nbreak"}}""", "control characters" },
        { """{"auth":{"kind":"Kerberos"}}""", "unknown authentication kind" },
        { """{"auth":{"kind":"3"}}""", "unknown authentication kind" },
        { """{"kind":"Soap"}""", "unknown kind" },
        { """{"kind":"1"}""", "unknown kind" },
        { """{"allowedPaths":["../admin"]}""", "is not a valid path" },
        { """{"readPostPaths":["/a/%2e%2e/b"]}""", "is not a valid path" },
        { """{"allowedPaths":[null]}""", "is not a valid path" },
        { """{"openApiUrl":"https://elsewhere.example.test/openapi.json"}""", "OpenAPI URL" },
        { """{"responseCeiling":{"maxBytes":0,"timeoutMs":1000}}""", "response size limit" },
        { """{"responseCeiling":{"maxBytes":999999999999,"timeoutMs":1000}}""", "response size limit" },
        { """{"responseCeiling":{"maxBytes":1024}}""", "response timeout" },
        { """{"responseCeiling":{"maxBytes":1024,"timeoutMs":9000000000000000000}}""", "response timeout" },
        { """{"loadCeiling":{"maxRows":-5,"maxBytes":1024,"timeoutMs":1000}}""", "not valid" },
        { """{"loadCeiling":{"maxBytes":1024,"timeoutMs":-1}}""", "not valid" },
        { """{"requestsPerMinute":0}""", "between 1 and 6000" },
        { """{"requestsPerMinute":6001}""", "between 1 and 6000" },
        { """{"description":"bell\u0007"}""", "control characters" },
    };

    [Theory]
    [MemberData(nameof(BadTemplates))]
    public async Task A_template_the_api_store_would_refuse_refuses_the_package(string change, string expected)
    {
        await using var fx = new PackageFixture();
        var path = fx.File("crafted.lmcp");
        var template = Template();
        foreach (var (key, value) in JsonNode.Parse(change)!.AsObject())
        {
            template[key] = value?.DeepClone();
        }

        WriteApis(path, template);

        var message = await RefusedAsync(fx, path);
        Assert.Contains("The API 'shop' in the package is not valid", message, StringComparison.Ordinal);
        Assert.Contains(expected, message, StringComparison.Ordinal);
    }

    public static TheoryData<string> WrongTypes => new()
    {
        """{"requestsPerMinute":"60"}""",
        """{"requestsPerMinute":60.5}""",
        """{"allowedPaths":"/products"}""",
        """{"allowedPaths":[5]}""",
        """{"defaultHeaders":["Accept-Version: 3"]}""",
        """{"defaultHeaders":{"X-A":5}}""",
        """{"responseCeiling":{"maxBytes":"1024","timeoutMs":1000}}""",
        """{"responseCeiling":[]}""",
        """{"kind":1}""",
        """{"auth":"Bearer"}""",
        """{"name":42}""",
    };

    [Theory]
    [MemberData(nameof(WrongTypes))]
    public async Task A_template_of_the_wrong_shape_refuses_the_package(string change)
    {
        await using var fx = new PackageFixture();
        var path = fx.File("crafted.lmcp");
        var template = Template();
        foreach (var (key, value) in JsonNode.Parse(change)!.AsObject())
        {
            template[key] = value?.DeepClone();
        }

        WriteApis(path, ["shop"], CraftedPackages.Utf8(new JsonObject { ["apis"] = new JsonArray(template) }));

        Assert.Contains("apis.json in the package is not valid JSON", await RefusedAsync(fx, path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Names_duplicates_lists_and_sizes_are_checked_like_the_other_entries()
    {
        await using var fx = new PackageFixture(new ProjectPackageLimits { MaxJsonBytes = 8 * 1024, MaxItems = 3 });
        var path = fx.File("crafted.lmcp");

        WriteApis(path, Template("bad name"));
        Assert.Contains("An API in the package has no valid name", await RefusedAsync(fx, path), StringComparison.Ordinal);

        WriteApis(path, Template(new string('a', 65)));
        Assert.Contains("no valid name", await RefusedAsync(fx, path), StringComparison.Ordinal);

        WriteApis(path, Template("shop"), Template("SHOP"));
        Assert.Contains("The manifest and apis.json do not match", await RefusedAsync(fx, path), StringComparison.Ordinal);

        WriteApis(path, ["shop", "other"], CraftedPackages.Utf8(new JsonObject { ["apis"] = new JsonArray(Template("shop")) }));
        Assert.Contains("do not match", await RefusedAsync(fx, path), StringComparison.Ordinal);

        WriteApis(path, ["a", "b", "c", "d"], CraftedPackages.Utf8(new JsonObject { ["apis"] = new JsonArray(Template("a"), Template("b"), Template("c"), Template("d")) }));
        Assert.Contains("do not match", await RefusedAsync(fx, path), StringComparison.Ordinal);

        WriteApis(path, ["shop"], CraftedPackages.Utf8(new JsonObject { ["apis"] = new JsonArray(new JsonObject { ["name"] = "shop" }) }));
        Assert.Contains("unknown kind", await RefusedAsync(fx, path), StringComparison.Ordinal);

        WriteApis(path, ["shop"], CraftedPackages.Utf8(new JsonObject { ["apis"] = new JsonArray((JsonNode?)null) }));
        Assert.Contains("no valid name", await RefusedAsync(fx, path), StringComparison.Ordinal);

        WriteApis(path, ["shop"], Encoding.UTF8.GetBytes("""{"apis":[{"name":"shop","name":"other"}]}"""));
        Assert.Contains("not valid JSON", await RefusedAsync(fx, path), StringComparison.Ordinal);

        var big = Template();
        big["description"] = new string('x', 9 * 1024);
        WriteApis(path, big);
        Assert.Contains("'apis.json' is larger than it may be", await RefusedAsync(fx, path), StringComparison.Ordinal);

        // Listed in the manifest without the entry, and the entry without the list.
        var manifest = CraftedPackages.Manifest();
        manifest["apis"] = new JsonArray("shop");
        CraftedPackages.WriteRaw(path, ("manifest.json", CraftedPackages.Utf8(manifest)));
        Assert.Contains("do not match", await RefusedAsync(fx, path), StringComparison.Ordinal);
        CraftedPackages.Write(path, ("apis.json", CraftedPackages.Utf8(new JsonObject { ["apis"] = new JsonArray(Template()) })));
        Assert.Contains("do not match", await RefusedAsync(fx, path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_description_over_the_package_cap_refuses_the_package_and_the_export()
    {
        await using var fx = new PackageFixture();
        var path = fx.File("crafted.lmcp");
        var template = Template();
        template["description"] = new string('x', 16_001);
        WriteApis(path, template);

        Assert.Contains("longer than 16000 characters", await RefusedAsync(fx, path), StringComparison.Ordinal);

        await fx.Apis.SaveAsync(Graph() with { Description = new string('y', 16_001) }, Ct);
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Service.ExportAsync(new PackageExportRequest { Apis = ["gql"] }, fx.File("out.lmcp"), Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("The API 'gql' cannot go in a package", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(fx.File("out.lmcp")));
    }
}
