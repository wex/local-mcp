using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools;

public sealed class ListProfilesToolTests
{
    private static readonly Profile Prod = new()
    {
        Name = "prod",
        Kind = DatabaseKind.PostgreSql,
        ConnectionString = "Host=db.internal.example;Port=5432;Username=report_user;Database=sales",
        Description = "Sales data: orders, customers.",
        WriteMode = WriteMode.Ask,
        QueryCeiling = new QueryLimits(100, 4096, TimeSpan.FromSeconds(12.5)),
    };

    private static readonly Profile Shop = new()
    {
        Name = "Shop",
        Kind = DatabaseKind.MySql,
        ConnectionString = "Server=mysql.internal.example;User ID=shop_admin;Database=shop",
        WriteMode = WriteMode.Allow,
    };

    private static readonly Profile Hidden = TestProfiles.Sqlite("hidden-profile", @"C:\secret\path\hidden.db") with { EnabledForAgents = false };

    [Fact]
    public async Task Lists_enabled_profiles_with_only_the_agent_visible_fields()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync([Shop, Prod, Hidden, TestProfiles.Sqlite("local", @"C:\data\local.db", WriteMode.Never)]);
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("list_profiles", cancellationToken: ct));

        var profiles = json.GetProperty("profiles").EnumerateArray().ToList();
        Assert.Equal(["local", "prod", "Shop"], profiles.Select(p => p.GetProperty("name").GetString()));

        foreach (var p in profiles)
        {
            Assert.Equal(["description", "kind", "limits", "name", "write_mode"], p.EnumerateObject().Select(o => o.Name).Order(StringComparer.Ordinal));
            Assert.Equal(["max_bytes", "max_rows", "timeout_seconds"], p.GetProperty("limits").EnumerateObject().Select(o => o.Name).Order(StringComparer.Ordinal));
        }

        var prod = profiles[1];
        Assert.Equal("postgresql", prod.GetProperty("kind").GetString());
        Assert.Equal("Sales data: orders, customers.", prod.GetProperty("description").GetString());
        Assert.Equal("ask", prod.GetProperty("write_mode").GetString());
        Assert.Equal(100, prod.GetProperty("limits").GetProperty("max_rows").GetInt32());
        Assert.Equal(4096, prod.GetProperty("limits").GetProperty("max_bytes").GetInt64());
        Assert.Equal(13, prod.GetProperty("limits").GetProperty("timeout_seconds").GetInt64());

        Assert.Equal("mysql", profiles[2].GetProperty("kind").GetString());
        Assert.Equal("allow", profiles[2].GetProperty("write_mode").GetString());
        Assert.Equal("sqlite", profiles[0].GetProperty("kind").GetString());
        Assert.Equal("never", profiles[0].GetProperty("write_mode").GetString());
    }

    [Fact]
    public async Task Never_returns_connection_details_or_disabled_profiles()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync([Shop, Prod, Hidden]);
        var client = await server.ConnectAsync("x", ct);

        var result = await client.CallToolAsync("list_profiles", cancellationToken: ct);
        var everything = JsonSerializer.Serialize(result);

        string[] forbidden =
        [
            "db.internal.example", "report_user", "Host=", "Username", "5432", "mysql.internal.example", "shop_admin",
            "Server=", "User ID", "hidden-profile", @"secret\\path", "Data Source", "connection",
            Prod.Id.ToString(), Shop.Id.ToString(),
        ];
        foreach (var text in forbidden)
        {
            Assert.DoesNotContain(text, everything, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task No_profiles_gives_an_empty_list()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync([]);
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("list_profiles", cancellationToken: ct));
        Assert.Empty(json.GetProperty("profiles").EnumerateArray());
    }
}
