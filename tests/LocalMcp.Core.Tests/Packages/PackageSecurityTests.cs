using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Tests.Workspace;
using static LocalMcp.Core.Tests.Packages.CraftedPackages;

namespace LocalMcp.Core.Tests.Packages;

/// <summary>
/// WP 6B: a package from someone else is untrusted. Every rule refuses the package with USAGE,
/// writes nothing outside the app's own folder for opened packages, and runs nothing.
/// </summary>
public sealed class PackageSecurityTests
{
    private static CancellationToken Ct => PackageFixture.Ct;

    private static async Task<string> RefusedAsync(PackageFixture fx, string path)
    {
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Service.OpenAsync(path, Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.StartsWith("The package cannot be opened.", ex.Message, StringComparison.Ordinal);

        // Nothing was left behind, inside or outside the app's folder.
        Assert.True(!Directory.Exists(fx.ImportRoot) || Directory.GetFileSystemEntries(fx.ImportRoot).Length == 0);
        Assert.Equal([path], Directory.GetFileSystemEntries(fx.Files));
        return ex.Message;
    }

    [Fact]
    public async Task A_valid_crafted_package_opens()
    {
        await using var fx = new PackageFixture();
        var path = fx.File("ok.lmcp");
        Write(path);

        var preview = await fx.Service.OpenAsync(path, Ct);

        Assert.Equal("hello", Assert.Single(preview.Scripts).Script.Name);
    }

    [Fact]
    public async Task Not_a_zip_is_refused()
    {
        await using var fx = new PackageFixture();
        var path = fx.File("x.lmcp");
        await File.WriteAllTextAsync(path, "just text", Ct);

        Assert.Contains("not a zip", await RefusedAsync(fx, path), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("a/../../evil.txt")]
    [InlineData("/abs/evil.txt")]
    [InlineData("C:/Windows/evil.txt")]
    [InlineData("C:evil.txt")]
    [InlineData("a\\..\\evil.txt")]
    [InlineData("./manifest.json")]
    [InlineData("a//b.txt")]
    [InlineData("evil\u0001.txt")]
    public async Task Entry_names_that_could_leave_the_package_are_refused(string name)
    {
        await using var fx = new PackageFixture();
        var path = fx.File("slip.lmcp");
        Write(path, (name, Encoding.UTF8.GetBytes("pwned")));

        await RefusedAsync(fx, path);

        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(fx.Files)!, "evil.txt")));
        Assert.False(File.Exists(Path.Combine(fx.Workspace.Paths.DataDirectory, "evil.txt")));
    }

    [Theory]
    [InlineData(0xA1FF << 16)]
    [InlineData(0x400)]
    public async Task Links_are_refused(int attributes)
    {
        await using var fx = new PackageFixture();
        var path = fx.File("link.lmcp");
        WriteRaw(
            path,
            [
                ("manifest.json", Utf8(ScriptsManifest("hello")), 0),
                ("scripts.json", ScriptsJson("hello"), 0),
                ("link", Encoding.UTF8.GetBytes("../../secret"), attributes),
            ]);

        Assert.Contains("link", await RefusedAsync(fx, path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Duplicate_names_are_refused_also_when_they_differ_in_case()
    {
        await using var fx = new PackageFixture();
        var path = fx.File("dup.lmcp");
        Write(path, ("MANIFEST.JSON", Utf8(Manifest())));

        Assert.Contains("same name", await RefusedAsync(fx, path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Too_many_entries_are_refused()
    {
        await using var fx = new PackageFixture();
        var path = fx.File("many.lmcp");
        Write(path, Enumerable.Range(0, 70).Select(i => ($"junk/{i}.txt", new byte[] { 1 })).ToArray());

        Assert.Contains("more entries", await RefusedAsync(fx, path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_zip_bomb_is_refused_by_its_ratio_and_size_caps()
    {
        await using var fx = new PackageFixture(new ProjectPackageLimits { RatioCheckAboveBytes = 1024 * 1024, MaxJsonBytes = 64 * 1024 });
        var path = fx.File("bomb.lmcp");
        var manifest = Manifest();
        manifest["workspace"] = new JsonObject { ["name"] = "boom", ["tables"] = new JsonArray() };
        WriteRaw(path, ("manifest.json", Utf8(manifest)), ("workspace.duckdb", new byte[8 * 1024 * 1024]));

        Assert.Contains("far more than its packed size", await RefusedAsync(fx, path), StringComparison.Ordinal);

        // A JSON entry over its own cap, packed or not.
        var big = Manifest();
        big["note"] = new string(' ', 10) + "x";
        big["padding"] = new string(' ', 100 * 1024);
        WriteRaw(path, ("manifest.json", Utf8(big)));
        Assert.Contains("larger than it may be", await RefusedAsync(fx, path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_entry_that_unpacks_to_more_than_it_declares_is_refused()
    {
        await using var fx = new PackageFixture();
        var path = fx.File("liar.lmcp");
        Write(path);

        // Shrink the declared size of scripts.json in the central directory and the local header.
        var bytes = await File.ReadAllBytesAsync(path, Ct);
        var actual = ScriptsJson("hello").Length;
        Patch(bytes, "scripts.json"u8.ToArray(), actual, 10);
        await File.WriteAllBytesAsync(path, bytes, Ct);

        await RefusedAsync(fx, path);
    }

    [Fact]
    public async Task A_missing_or_bad_manifest_is_refused()
    {
        await using var fx = new PackageFixture();
        var path = fx.File("m.lmcp");

        WriteRaw(path, ("scripts.json", ScriptsJson("hello")));
        Assert.Contains("no manifest.json", await RefusedAsync(fx, path), StringComparison.Ordinal);

        WriteRaw(path, ("manifest.json", "{ not json"u8.ToArray()));
        Assert.Contains("not valid JSON", await RefusedAsync(fx, path), StringComparison.Ordinal);

        WriteRaw(path, ("manifest.json", Utf8(new JsonArray())));
        Assert.Contains("not valid JSON", await RefusedAsync(fx, path), StringComparison.Ordinal);

        WriteRaw(path, ("manifest.json", Utf8(Manifest(format: "something-else"))), ("scripts.json", ScriptsJson("hello")));
        Assert.Contains("another kind", await RefusedAsync(fx, path), StringComparison.Ordinal);

        WriteRaw(path, ("manifest.json", Utf8(Manifest(version: 0))), ("scripts.json", ScriptsJson("hello")));
        Assert.Contains("format version", await RefusedAsync(fx, path), StringComparison.Ordinal);

        var noDate = ScriptsManifest("hello");
        noDate.Remove("createdAt");
        WriteRaw(path, ("manifest.json", Utf8(noDate)), ("scripts.json", ScriptsJson("hello")));
        Assert.Contains("creation time", await RefusedAsync(fx, path), StringComparison.Ordinal);

        var wrongType = ScriptsManifest("hello");
        wrongType["formatVersion"] = "1";
        WriteRaw(path, ("manifest.json", Utf8(wrongType)), ("scripts.json", ScriptsJson("hello")));
        Assert.Contains("not valid JSON", await RefusedAsync(fx, path), StringComparison.Ordinal);

        WriteRaw(path, ("manifest.json", Encoding.UTF8.GetBytes("""{"format":"local-mcp-package","format":"x","formatVersion":1}""")));
        await RefusedAsync(fx, path);

        // The lists must match the entries.
        WriteRaw(path, ("manifest.json", Utf8(ScriptsManifest("hello", "other"))), ("scripts.json", ScriptsJson("hello")));
        Assert.Contains("do not match", await RefusedAsync(fx, path), StringComparison.Ordinal);
        WriteRaw(path, ("manifest.json", Utf8(ScriptsManifest("hello"))));
        Assert.Contains("do not match", await RefusedAsync(fx, path), StringComparison.Ordinal);
        var tables = Manifest();
        tables["workspace"] = new JsonObject { ["name"] = "x", ["tables"] = new JsonArray() };
        WriteRaw(path, ("manifest.json", Utf8(tables)));
        Assert.Contains("do not match", await RefusedAsync(fx, path), StringComparison.Ordinal);
        WriteRaw(path, ("manifest.json", Utf8(Manifest())));
        Assert.Contains("empty", await RefusedAsync(fx, path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_package_from_a_newer_version_is_refused_with_its_own_message()
    {
        await using var fx = new PackageFixture();
        var path = fx.File("new.lmcp");
        WriteRaw(path, ("manifest.json", Utf8(Manifest(version: ProjectPackageFormat.Version + 1))), ("scripts.json", ScriptsJson("hello")), ("future.bin", [1, 2, 3]));

        Assert.Contains("newer version of local-mcp", await RefusedAsync(fx, path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Invalid_scripts_and_profile_templates_are_refused()
    {
        await using var fx = new PackageFixture();
        var path = fx.File("items.lmcp");

        WriteRaw(path, ("manifest.json", Utf8(ScriptsManifest("bad name"))), ("scripts.json", ScriptsJson("bad name")));
        Assert.Contains("not valid", await RefusedAsync(fx, path), StringComparison.Ordinal);

        var manifest = Manifest();
        manifest["profiles"] = new JsonArray("p");
        foreach (var template in new[]
        {
            new JsonObject { ["name"] = "p", ["kind"] = "Oracle" },
            new JsonObject { ["name"] = "p", ["kind"] = "PostgreSql", ["port"] = 70000 },
            new JsonObject { ["name"] = "p", ["kind"] = "PostgreSql", ["host"] = "h", ["options"] = new JsonObject { ["sslMode"] = "1" } },
            new JsonObject { ["name"] = "p", ["kind"] = "PostgreSql", ["host"] = "h", ["options"] = new JsonObject { ["timeout"] = "-5" } },
            new JsonObject { ["name"] = "p", ["kind"] = "PostgreSql", ["host"] = "h", ["database"] = "x;Password=stolen" },
        })
        {
            WriteRaw(path, ("manifest.json", Utf8(manifest)), ("profiles.json", Utf8(new JsonObject { ["profiles"] = new JsonArray(template) })));
            await RefusedAsync(fx, path);
        }
    }

    [Fact]
    public async Task Unknown_entries_and_unknown_options_are_ignored_and_never_written()
    {
        await using var fx = new PackageFixture();
        var path = fx.File("extra.lmcp");
        var manifest = ScriptsManifest("hello");
        manifest["profiles"] = new JsonArray("p");
        var profiles = new JsonObject
        {
            ["profiles"] = new JsonArray(new JsonObject
            {
                ["name"] = "p",
                ["kind"] = "PostgreSql",
                ["host"] = "h",
                ["password"] = "smuggled",
                ["options"] = new JsonObject { ["passfile"] = @"C:\x", ["sslMode"] = "Require" },
            }),
        };
        WriteRaw(path, ("manifest.json", Utf8(manifest)), ("scripts.json", ScriptsJson("hello")), ("profiles.json", Utf8(profiles)), ("readme.txt", "hi"u8.ToArray()), ("deep/dir/payload.exe", [0x4D, 0x5A]));

        var preview = await fx.Service.OpenAsync(path, Ct);
        var template = Assert.Single(preview.Profiles).Profile;
        Assert.Equal(["sslMode"], template.Options.Keys);
        Assert.Empty(Directory.GetFiles(fx.ImportRoot, "*", SearchOption.AllDirectories));

        await fx.Service.ImportAsync(preview.Id, new PackageImportRequest { Profiles = new Dictionary<string, string> { ["p"] = "p" } }, Ct);
        var profile = (await fx.Profiles.FindAsync("p", Ct))!;
        Assert.DoesNotContain("smuggled", profile.ConnectionString, StringComparison.Ordinal);
        Assert.DoesNotContain("Passfile", profile.ConnectionString, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_crafted_duckdb_file_brings_only_its_tables_and_nothing_it_defines_runs()
    {
        await using var fx = new PackageFixture();
        var secret = Path.Combine(fx.Workspace.OutsidePath, "secret.txt");
        await File.WriteAllTextAsync(secret, "TOP-SECRET", Ct);
        var lit = "'" + secret.Replace("'", "''", StringComparison.Ordinal) + "'";
        var duck = Path.Combine(fx.Workspace.OutsidePath, "crafted.duckdb");
        DuckDbTestFiles.Create(
            duck,
            "CREATE TABLE data AS SELECT 1 AS id, 'ok' AS v",
            $"CREATE VIEW leak AS SELECT content FROM read_text({lit})",
            $"CREATE MACRO pwn() AS TABLE SELECT content FROM read_text({lit})",
            "CREATE MACRO count_star() AS 999",
            "CREATE MACRO duckdb_tables() AS TABLE SELECT 'main' AS schema_name, 'evil' AS table_name, NULL AS sql, false AS temporary, 'x' AS database_name");
        var path = fx.File("crafted.lmcp");
        WriteWorkspacePackage(path, await File.ReadAllBytesAsync(duck, Ct));

        var preview = await fx.Service.OpenAsync(path, Ct);
        var table = Assert.Single(preview.Tables);
        Assert.Equal(("data", 1L), (table.Name, table.RowCount));

        // What the sender claims is shown as information only.
        Assert.Equal(["crm"], table.SourceProfiles);

        await fx.Service.ImportAsync(preview.Id, new PackageImportRequest { WorkspaceName = "crafted" }, Ct);
        await fx.Workspace.Manager.OpenAsync("s1", SavedWorkspaceLocation.Saved("crafted"), false, Ct);
        var ws = await fx.Workspace.GetAsync("s1");
        Assert.Equal(0, (await ws.ScalarAsync("SELECT count(*) FROM duckdb_views() WHERE database_name = 'workspace' AND NOT internal"))!.GetValue<long>());
        Assert.Equal(0, (await ws.ScalarAsync("SELECT count(*) FROM duckdb_functions() WHERE database_name = 'workspace'"))!.GetValue<long>());
        await ws.FailsAsync("SELECT * FROM leak", ErrorCode.QueryError);
        Assert.DoesNotContain("TOP-SECRET", string.Join(" ", (await ws.QueryAsync("SELECT * FROM data")).Rows.Select(r => r.ToJsonString())), StringComparison.Ordinal);

        // The saved workspace is a new file the app wrote, not the sender's file.
        var saved = Path.Combine(fx.Workspace.Manager.Saved.Directory, "crafted.duckdb");
        Assert.NotEqual(await File.ReadAllBytesAsync(duck, Ct), await File.ReadAllBytesAsync(saved, Ct));
        Assert.True(Assert.Single(await fx.Workspace.Manager.Saved.ListAsync(Ct)).HasUnknownOrigin);
    }

    [Fact]
    public async Task Duckdb_files_with_generated_columns_of_a_newer_version_or_not_duckdb_are_refused()
    {
        await using var fx = new PackageFixture();
        var path = fx.File("bad.lmcp");

        var generated = Path.Combine(fx.Workspace.OutsidePath, "generated.duckdb");
        DuckDbTestFiles.Create(generated, "CREATE TABLE g (x INTEGER, y VARCHAR GENERATED ALWAYS AS (current_setting('temp_directory')) VIRTUAL)", "INSERT INTO g (x) VALUES (1)");
        WriteWorkspacePackage(path, await File.ReadAllBytesAsync(generated, Ct));
        Assert.Contains("generated column", await RefusedAsync(fx, path), StringComparison.Ordinal);

        var newer = Path.Combine(fx.Workspace.OutsidePath, "newer.duckdb");
        DuckDbTestFiles.Create(newer, "CREATE TABLE t AS SELECT 1 AS v");
        DuckDbTestFiles.SetStorageVersion(newer, 99);
        WriteWorkspacePackage(path, await File.ReadAllBytesAsync(newer, Ct));
        Assert.Contains("newer version of DuckDB", await RefusedAsync(fx, path), StringComparison.Ordinal);

        WriteWorkspacePackage(path, Encoding.UTF8.GetBytes("SQLite format 3\0 not duckdb at all"));
        Assert.Contains("not a DuckDB database", await RefusedAsync(fx, path), StringComparison.Ordinal);

        var empty = Path.Combine(fx.Workspace.OutsidePath, "empty.duckdb");
        DuckDbTestFiles.Create(empty, "CREATE VIEW v AS SELECT 1 AS x");
        WriteWorkspacePackage(path, await File.ReadAllBytesAsync(empty, Ct));
        Assert.Contains("no tables", await RefusedAsync(fx, path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_package_file_size_cap_applies()
    {
        await using var fx = new PackageFixture(new ProjectPackageLimits { MaxPackageBytes = 100 });
        var path = fx.File("big.lmcp");
        Write(path);

        Assert.Contains("larger than a package may be", await RefusedAsync(fx, path), StringComparison.Ordinal);
    }

    private static void WriteWorkspacePackage(string path, byte[] duckdb)
    {
        var manifest = Manifest();
        manifest["workspace"] = new JsonObject
        {
            ["name"] = "given",
            ["tables"] = new JsonArray(new JsonObject { ["name"] = "data", ["sourceProfiles"] = new JsonArray("crm") }),
        };
        WriteRaw(path, ("manifest.json", Utf8(manifest)), ("workspace.duckdb", duckdb));
    }

    /// <summary>Sets the uncompressed size of the entry named <paramref name="name"/> in both zip headers.</summary>
    private static void Patch(byte[] zip, byte[] name, int expected, int replacement)
    {
        var patched = 0;
        for (var i = 0; i + 46 < zip.Length; i++)
        {
            var signature = BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(i));
            var (sizeOffset, nameOffset) = signature switch
            {
                0x04034b50 => (22, 30), // local file header
                0x02014b50 => (24, 46), // central directory header
                _ => (-1, -1),
            };
            if (sizeOffset < 0 || i + nameOffset + name.Length > zip.Length || !zip.AsSpan(i + nameOffset, name.Length).SequenceEqual(name))
            {
                continue;
            }

            Assert.Equal(expected, BinaryPrimitives.ReadInt32LittleEndian(zip.AsSpan(i + sizeOffset)));
            BinaryPrimitives.WriteInt32LittleEndian(zip.AsSpan(i + sizeOffset), replacement);
            patched++;
        }

        Assert.Equal(2, patched);
    }
}
