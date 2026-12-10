using System.IO.Compression;
using System.Text;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Tests.Workspace;

namespace LocalMcp.Core.Tests.Packages;

/// <summary>WP 6B: export, preview and import of project packages between two users' apps.</summary>
public sealed class ProjectPackageTests
{
    private const string Password = "S3cret-Passw0rd!";
    private const string KeyPassword = "Key-Pa55phrase";

    private static CancellationToken Ct => PackageFixture.Ct;

    private static Profile Postgres(string name = "crm") => new()
    {
        Name = name,
        Description = "Customers and orders.",
        Kind = DatabaseKind.PostgreSql,
        ConnectionString = @"Host=db.example.test;Port=5433;Database=crm;Username=niko_user;SSL Mode=Require;Search Path=sales;Passfile=C:\private\pgpass.conf;SSL Certificate=C:\private\client.crt;SSL Key=C:\private\client.key;Root Certificate=C:\private\root.crt;Application Name=report;Timeout=40",
        WriteMode = WriteMode.Allow,
    };

    private static Profile MySql() => new()
    {
        Name = "shop",
        Kind = DatabaseKind.MySql,
        ConnectionString = @"Server=mysql.example.test;Port=3307;Database=shop;User ID=shop_reader;SSL Mode=VerifyFull;SslCa=C:\private\ca.pem;SslKey=C:\private\mysql.key;SslCert=C:\private\mysql.crt;Connection Timeout=20",
    };

    private static Profile Sqlite() => new()
    {
        Name = "local_db",
        Kind = DatabaseKind.Sqlite,
        ConnectionString = @"Data Source=C:\data\local.db;Mode=ReadOnly",
    };

    private static async Task<PackageFixture> SenderAsync()
    {
        var sender = new PackageFixture();
        var crm = Postgres();
        await sender.Profiles.SaveAsync(crm, Ct);
        await sender.Profiles.SaveAsync(MySql(), Ct);
        await sender.Profiles.SaveAsync(Sqlite(), Ct);
        await sender.Secrets.SetAsync(crm.Id, SecretKind.Password, Password, Ct);
        await sender.Secrets.SetAsync(crm.Id, SecretKind.ClientKeyPassword, KeyPassword, Ct);
        await sender.Scripts.SaveAsync(
            new SavedScript
            {
                Name = "monthly_report",
                Description = "Totals per month.",
                Source = "const c = open('crm'); output(c.query('select 1'));",
                Parameters = [new ScriptParameter("month", "YYYY-MM")],
                AllowWritesWithoutAsking = true,
                EnabledForAgents = true,
            },
            Ct);
        await sender.Scripts.SaveAsync(new SavedScript { Name = "cleanup", Source = "conn.exec('delete from t')", AllowWritesWithoutAsking = true }, Ct);
        await sender.SaveWorkspaceAsync("sales_2026", new SourceProfile(crm.Id, crm.Name), rows: 7);
        return sender;
    }

    private static PackageExportRequest Everything(bool usernames = false) => new()
    {
        SavedWorkspace = "sales_2026",
        Scripts = ["monthly_report", "cleanup"],
        Profiles = ["crm", "shop", "local_db"],
        IncludeUsernames = usernames,
        CreatedBy = "Niko",
        Note = "Sales figures for the board.",
    };

    [Fact]
    public async Task Export_preview_and_import_round_trip()
    {
        await using var sender = await SenderAsync();
        await using var recipient = new PackageFixture();
        var path = sender.File("sales.lmcp");

        var exported = await sender.Service.ExportAsync(Everything(), path, Ct);

        Assert.Equal(Path.GetFullPath(path), exported.Path);
        Assert.Equal((1, 2, 3), (exported.Tables, exported.Scripts, exported.Profiles));
        Assert.Equal(new FileInfo(path).Length, exported.Bytes);
        Assert.Empty(Directory.GetFiles(sender.Files, "*.tmp", new EnumerationOptions { AttributesToSkip = 0 }));

        var preview = await recipient.Service.OpenAsync(path, Ct);

        Assert.Equal("sales.lmcp", preview.FileName);
        Assert.Equal("Niko", preview.CreatedBy);
        Assert.Equal("Sales figures for the board.", preview.Note);
        Assert.Equal("sales_2026", preview.WorkspaceName);
        Assert.False(preview.WorkspaceNameTaken);
        var table = Assert.Single(preview.Tables);
        Assert.Equal(("orders", 7L), (table.Name, table.RowCount));
        Assert.Equal(["crm"], table.SourceProfiles);
        Assert.False(table.UnknownOrigin);
        Assert.Equal(["cleanup", "monthly_report"], preview.Scripts.Select(s => s.Script.Name).Order());
        var report = preview.Scripts.Single(s => s.Script.Name == "monthly_report").Script;
        Assert.Equal("Totals per month.", report.Description);
        Assert.Equal("month", Assert.Single(report.Parameters).Name);
        var crm = preview.Profiles.Single(p => p.Profile.Name == "crm").Profile;
        Assert.Equal((DatabaseKind.PostgreSql, "db.example.test", 5433, "crm", (string?)null), (crm.Kind, crm.Host, crm.Port, crm.Database, crm.Username));
        Assert.Equal("Require", crm.Options["sslMode"]);
        Assert.Equal("sales", crm.Options["searchPath"]);
        Assert.Equal("40", crm.Options["timeout"]);
        Assert.Equal("Customers and orders.", crm.Description);
        var sqlite = preview.Profiles.Single(p => p.Profile.Name == "local_db").Profile;
        Assert.Equal((@"C:\data\local.db", "ReadOnly"), (sqlite.Database, sqlite.Options["mode"]));

        var result = await recipient.Service.ImportAsync(
            preview.Id,
            new PackageImportRequest
            {
                WorkspaceName = "board_sales",
                Scripts = new Dictionary<string, string> { ["monthly_report"] = "monthly_report", ["cleanup"] = "cleanup" },
                Profiles = new Dictionary<string, string> { ["crm"] = "crm", ["shop"] = "shop", ["local_db"] = "local_db" },
            },
            Ct);

        Assert.Equal("board_sales", result.WorkspaceName);
        Assert.Equal(2, result.Scripts.Count);
        Assert.Equal(3, result.Profiles.Count);

        // The tables are a new saved workspace of unknown origin here: the sender's profiles are not the recipient's.
        var saved = Assert.Single(await recipient.Workspace.Manager.Saved.ListAsync(Ct));
        Assert.Equal("board_sales", saved.Name);
        Assert.Equal(["orders"], saved.Tables);
        Assert.True(saved.HasUnknownOrigin);
        var opened = await recipient.Workspace.Manager.OpenAsync("r1", SavedWorkspaceLocation.Saved("board_sales"), false, Ct);
        Assert.Equal(7, Assert.Single(opened.Tables).RowCount);
        var ws = await recipient.Workspace.GetAsync("r1");
        Assert.Equal("16.5000", (await ws.ScalarAsync("SELECT max(amount) FROM orders"))!.GetValue<string>());

        // Scripts arrive unreviewed: hidden from agents and without any pre-approval.
        foreach (var script in await recipient.Scripts.ListAsync(Ct))
        {
            Assert.True(script.NeedsReview);
            Assert.False(script.EnabledForAgents);
            Assert.False(script.AllowWritesWithoutAsking);
        }

        Assert.Equal("const c = open('crm'); output(c.query('select 1'));", (await recipient.Scripts.FindAsync("monthly_report", Ct))!.Source);

        // Profiles arrive disabled, never writing, without secrets or user names.
        foreach (var profile in await recipient.Profiles.ListAsync(Ct))
        {
            Assert.False(profile.EnabledForAgents);
            Assert.Equal(WriteMode.Never, profile.WriteMode);
            Assert.DoesNotContain("private", profile.ConnectionString, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("niko_user", profile.ConnectionString, StringComparison.Ordinal);
            Assert.DoesNotContain("shop_reader", profile.ConnectionString, StringComparison.Ordinal);
        }

        var imported = (await recipient.Profiles.FindAsync("crm", Ct))!;
        var builder = new Npgsql.NpgsqlConnectionStringBuilder(imported.ConnectionString);
        Assert.Equal(("db.example.test", 5433, "crm", Npgsql.SslMode.Require, "sales"), (builder.Host, builder.Port, builder.Database, builder.SslMode, builder.SearchPath));
        Assert.Null(builder.Passfile);
        Assert.Null(builder.SslKey);
        Assert.Equal("Customers and orders.", imported.Description);
        var shop = new MySqlConnector.MySqlConnectionStringBuilder((await recipient.Profiles.FindAsync("shop", Ct))!.ConnectionString);
        Assert.Equal(("mysql.example.test", 3307u, "shop", MySqlConnector.MySqlSslMode.VerifyFull, 20u, ""), (shop.Server, shop.Port, shop.Database, shop.SslMode, shop.ConnectionTimeout, shop.SslKey));
        Assert.Equal(@"Data Source=C:\data\local.db;Mode=ReadOnly", (await recipient.Profiles.FindAsync("local_db", Ct))!.ConnectionString);

        // Closing deletes what was unpacked.
        Assert.NotEmpty(Directory.GetDirectories(recipient.ImportRoot));
        recipient.Service.Close(preview.Id);
        Assert.Empty(Directory.GetDirectories(recipient.ImportRoot));
        Assert.Equal(ErrorCode.Usage, (await Assert.ThrowsAsync<LocalMcpException>(() => recipient.Service.ImportAsync(preview.Id, new PackageImportRequest(), Ct))).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Nothing_secret_is_in_any_entry_of_a_package(bool usernames)
    {
        await using var sender = await SenderAsync();
        var path = sender.File("all.lmcp");

        await sender.Service.ExportAsync(Everything(usernames), path, Ct);

        using var archive = ZipFile.OpenRead(path);
        Assert.Equal(["manifest.json", "profiles.json", "scripts.json", "workspace.duckdb"], archive.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
        var all = new StringBuilder();
        foreach (var entry in archive.Entries)
        {
            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var bytes = buffer.ToArray();
            foreach (var text in new[] { Encoding.UTF8.GetString(bytes), Encoding.Unicode.GetString(bytes), Encoding.Latin1.GetString(bytes) })
            {
                foreach (var secret in new[] { Password, KeyPassword, "pgpass", "client.key", "client.crt", "root.crt", @"C:\private", "mysql.key", "ca.pem" })
                {
                    Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
                }

                if (!usernames)
                {
                    Assert.DoesNotContain("niko_user", text, StringComparison.Ordinal);
                    Assert.DoesNotContain("shop_reader", text, StringComparison.Ordinal);
                }
            }

            if (entry.FullName.EndsWith(".json", StringComparison.Ordinal))
            {
                all.Append(Encoding.UTF8.GetString(bytes));
            }
        }

        // No approval or enabled state travels, and the user names only when asked for.
        var json = all.ToString();
        Assert.DoesNotContain("allowWrites", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("enabled", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("writeMode", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", json, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(usernames, json.Contains("niko_user", StringComparison.Ordinal));
        Assert.Equal(usernames, json.Contains("shop_reader", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Conflicting_names_need_new_names_and_nothing_is_replaced()
    {
        await using var sender = await SenderAsync();
        await using var recipient = new PackageFixture();
        await recipient.SaveWorkspaceAsync("sales_2026", new SourceProfile(Guid.NewGuid(), "mine"), table: "mine");
        await recipient.Scripts.SaveAsync(new SavedScript { Name = "monthly_report", Source = "output('mine')", EnabledForAgents = true }, Ct);
        await recipient.Profiles.SaveAsync(Postgres() with { Id = Guid.NewGuid(), Description = "Mine." }, Ct);
        var path = sender.File("sales.lmcp");
        await sender.Service.ExportAsync(Everything(), path, Ct);

        var preview = await recipient.Service.OpenAsync(path, Ct);

        Assert.True(preview.WorkspaceNameTaken);
        Assert.True(preview.Scripts.Single(s => s.Script.Name == "monthly_report").NameTaken);
        Assert.False(preview.Scripts.Single(s => s.Script.Name == "cleanup").NameTaken);
        Assert.True(preview.Profiles.Single(p => p.Profile.Name == "crm").NameTaken);

        // Taken names, a name used twice and an invalid name fail before anything is imported.
        await AssertRefusedAsync(new PackageImportRequest { WorkspaceName = "SALES_2026" });
        await AssertRefusedAsync(new PackageImportRequest { Scripts = new Dictionary<string, string> { ["monthly_report"] = "Monthly_Report" } });
        await AssertRefusedAsync(new PackageImportRequest { Profiles = new Dictionary<string, string> { ["crm"] = "crm" } });
        await AssertRefusedAsync(new PackageImportRequest { Scripts = new Dictionary<string, string> { ["monthly_report"] = "same", ["cleanup"] = "SAME" } });
        await AssertRefusedAsync(new PackageImportRequest { WorkspaceName = "ok", Profiles = new Dictionary<string, string> { ["shop"] = "bad name" } });
        await AssertRefusedAsync(new PackageImportRequest { Scripts = new Dictionary<string, string> { ["nosuch"] = "x" } });
        Assert.Single(await recipient.Workspace.Manager.Saved.ListAsync(Ct));
        Assert.Single(await recipient.Scripts.ListAsync(Ct));
        Assert.Single(await recipient.Profiles.ListAsync(Ct));

        // New names, and only what was ticked.
        var result = await recipient.Service.ImportAsync(
            preview.Id,
            new PackageImportRequest
            {
                WorkspaceName = "sales_2026_board",
                Scripts = new Dictionary<string, string> { ["monthly_report"] = "monthly_report_2" },
                Profiles = new Dictionary<string, string> { ["crm"] = "crm_board" },
            },
            Ct);

        Assert.Equal(["monthly_report_2"], result.Scripts);
        Assert.Equal(["sales_2026", "sales_2026_board"], (await recipient.Workspace.Manager.Saved.ListAsync(Ct)).Select(s => s.Name));
        Assert.Equal(["monthly_report", "monthly_report_2"], (await recipient.Scripts.ListAsync(Ct)).Select(s => s.Name).Order());
        Assert.Equal("output('mine')", (await recipient.Scripts.FindAsync("monthly_report", Ct))!.Source);
        Assert.True((await recipient.Scripts.FindAsync("monthly_report", Ct))!.EnabledForAgents);
        Assert.Equal(["crm", "crm_board"], (await recipient.Profiles.ListAsync(Ct)).Select(p => p.Name));
        Assert.Equal("Mine.", (await recipient.Profiles.FindAsync("crm", Ct))!.Description);
        Assert.Equal(["mine"], (await recipient.Workspace.Manager.Saved.ListAsync(Ct)).Single(s => s.Name == "sales_2026").Tables);

        async Task AssertRefusedAsync(PackageImportRequest request) =>
            Assert.Equal(ErrorCode.Usage, (await Assert.ThrowsAsync<LocalMcpException>(() => recipient.Service.ImportAsync(preview.Id, request, Ct))).Code);
    }

    [Fact]
    public async Task A_package_of_scripts_only_and_an_export_that_fails_leave_the_old_file()
    {
        await using var sender = await SenderAsync();
        var path = sender.File("scripts.lmcp");
        await File.WriteAllTextAsync(path, "the user's old file", Ct);

        // Nothing named, an unknown name, a label too long: nothing is written.
        await AssertFailsAsync(new PackageExportRequest());
        await AssertFailsAsync(new PackageExportRequest { Scripts = ["nosuch"] });
        await AssertFailsAsync(new PackageExportRequest { Profiles = ["nosuch"] });
        await AssertFailsAsync(new PackageExportRequest { SavedWorkspace = "nosuch" });
        await AssertFailsAsync(new PackageExportRequest { Scripts = ["cleanup"], CreatedBy = new string('x', 201) });
        Assert.Equal("the user's old file", await File.ReadAllTextAsync(path, Ct));
        Assert.Single(Directory.GetFiles(sender.Files));

        // The chosen file is replaced only by a complete package.
        await sender.Service.ExportAsync(new PackageExportRequest { Scripts = ["cleanup"] }, path, Ct);
        await using var recipient = new PackageFixture();
        var preview = await recipient.Service.OpenAsync(path, Ct);
        Assert.Null(preview.WorkspaceName);
        Assert.Empty(preview.Tables);
        Assert.Empty(preview.Profiles);
        Assert.Equal("cleanup", Assert.Single(preview.Scripts).Script.Name);
        Assert.Empty(Directory.GetFiles(Path.Combine(recipient.ImportRoot, preview.Id.ToString("N"))));

        async Task AssertFailsAsync(PackageExportRequest request) =>
            Assert.Equal(ErrorCode.Usage, (await Assert.ThrowsAsync<LocalMcpException>(() => sender.Service.ExportAsync(request, path, Ct))).Code);
    }

    [Fact]
    public async Task Source_profiles_in_the_manifest_use_the_current_profile_name()
    {
        await using var sender = await SenderAsync();
        var crm = (await sender.Profiles.FindAsync("crm", Ct))!;
        await sender.Profiles.SaveAsync(crm with { Name = "crm_renamed" }, Ct);
        await using var recipient = new PackageFixture();
        var path = sender.File("renamed.lmcp");

        await sender.Service.ExportAsync(new PackageExportRequest { SavedWorkspace = "sales_2026" }, path, Ct);

        var preview = await recipient.Service.OpenAsync(path, Ct);
        Assert.Equal(["crm_renamed"], Assert.Single(preview.Tables).SourceProfiles);
    }

    [Fact]
    public async Task Leftovers_of_a_package_opened_before_a_crash_are_removed()
    {
        await using var sender = await SenderAsync();
        await using var recipient = new PackageFixture();
        var stale = Path.Combine(recipient.ImportRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stale);
        await File.WriteAllTextAsync(Path.Combine(stale, "workspace.duckdb"), "old", Ct);
        var path = sender.File("p.lmcp");
        await sender.Service.ExportAsync(new PackageExportRequest { Scripts = ["cleanup"] }, path, Ct);

        var preview = await recipient.Service.OpenAsync(path, Ct);

        Assert.False(Directory.Exists(stale));
        Assert.Equal([preview.Id.ToString("N")], Directory.GetDirectories(recipient.ImportRoot).Select(Path.GetFileName));
    }
}
