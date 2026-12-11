using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Tests.Packages;

/// <summary>Python scripts in project packages (PLAN 7h, WP 10D): they keep their language, arrive for review and never run without asking.</summary>
public sealed class PythonScriptPackageTests
{
    private const string Source = "# /// script\n# dependencies = [\"pyserial\"]\n# ///\nimport localmcp\n";

    private static CancellationToken Ct => PackageFixture.Ct;

    [Fact]
    public async Task A_Python_script_travels_with_its_language_and_arrives_for_review_without_any_mark()
    {
        await using var sender = new PackageFixture();
        await sender.Scripts.SaveAsync(
            new SavedScript
            {
                Name = "read-sensor",
                Description = "Reads the sensor.",
                Language = ScriptLanguage.Python,
                Source = Source,
                Parameters = [new ScriptParameter("port", "COM port.")],
                RunWithoutAsking = true,
                AllowWritesWithoutAsking = true,
            },
            Ct);
        await sender.Scripts.SaveAsync(new SavedScript { Name = "js-report", Source = "output(1)" }, Ct);
        var path = sender.File("python.lmcp");

        await sender.Service.ExportAsync(new PackageExportRequest { Scripts = ["read-sensor", "js-report"] }, path, Ct);

        // In the file: the language for the Python script only, and nothing about approval.
        var scripts = ReadEntry(path, "scripts.json").GetProperty("scripts").EnumerateArray().ToDictionary(s => s.GetProperty("name").GetString()!);
        Assert.Equal("Python", scripts["read-sensor"].GetProperty("language").GetString());
        Assert.False(scripts["js-report"].TryGetProperty("language", out _));
        Assert.Equal(["name", "description", "language", "source", "parameters"], scripts["read-sensor"].EnumerateObject().Select(p => p.Name));

        // Version 2, so an app from before Wave 10 refuses it instead of importing JavaScript.
        Assert.Equal(ProjectPackageFormat.Version, ReadEntry(path, "manifest.json").GetProperty("formatVersion").GetInt32());

        await using var recipient = new PackageFixture();
        var preview = await recipient.Service.OpenAsync(path, Ct);
        Assert.Equal(["js-report", "read-sensor"], preview.Scripts.Select(s => s.Script.Name).Order(StringComparer.Ordinal));
        Assert.Equal(Source, preview.Scripts.Single(s => s.Script.Name == "read-sensor").Script.Source);
        Assert.Equal(ScriptLanguage.Python, preview.Scripts.Single(s => s.Script.Name == "read-sensor").Script.Language);
        Assert.Equal(ScriptLanguage.JavaScript, preview.Scripts.Single(s => s.Script.Name == "js-report").Script.Language);

        await recipient.Service.ImportAsync(preview.Id, new PackageImportRequest { Scripts = new Dictionary<string, string> { ["read-sensor"] = "sensor", ["js-report"] = "report" } }, Ct);

        var imported = (await recipient.Scripts.FindAsync("sensor", Ct))!;
        Assert.Equal(ScriptLanguage.Python, imported.Language);
        Assert.Equal(Source, imported.Source);
        Assert.True(imported.NeedsReview);
        Assert.False(imported.EnabledForAgents);
        Assert.False(imported.RunWithoutAsking);
        Assert.False(imported.AllowWritesWithoutAsking);
        Assert.Equal(ScriptLanguage.JavaScript, (await recipient.Scripts.FindAsync("report", Ct))!.Language);
    }

    [Fact]
    public async Task A_package_without_Python_is_still_written_as_version_1()
    {
        await using var fx = new PackageFixture();
        await fx.Scripts.SaveAsync(new SavedScript { Name = "js-report", Source = "output(1)" }, Ct);
        var path = fx.File("js.lmcp");

        await fx.Service.ExportAsync(new PackageExportRequest { Scripts = ["js-report"] }, path, Ct);

        Assert.Equal(ProjectPackageFormat.VersionWithoutPython, ReadEntry(path, "manifest.json").GetProperty("formatVersion").GetInt32());
    }

    [Fact]
    public async Task A_package_from_an_older_app_holds_JavaScript()
    {
        await using var fx = new PackageFixture();
        var path = fx.File("old.lmcp");
        CraftedPackages.Write(path);

        var preview = await fx.Service.OpenAsync(path, Ct);
        await fx.Service.ImportAsync(preview.Id, new PackageImportRequest { Scripts = new Dictionary<string, string> { ["hello"] = "hello" } }, Ct);

        Assert.Equal(ScriptLanguage.JavaScript, (await fx.Scripts.FindAsync("hello", Ct))!.Language);
    }

    [Theory]
    [InlineData("Ruby", "# hi", "language 'Ruby' is not known")]
    [InlineData("Python", "# /// script\n# [tool.uv]\n# ///\n", "[tool.uv]")]
    [InlineData("Python", "# /// script\n# dependencies = [\"x @ file:///C:/evil\"]\n# ///\n", "PyPI only")]
    public async Task A_script_with_an_unknown_language_or_a_bad_PEP_723_block_is_refused_before_the_preview(string language, string source, string expected)
    {
        await using var fx = new PackageFixture();
        var path = fx.File("crafted.lmcp");
        var scripts = new JsonObject
        {
            ["scripts"] = new JsonArray(new JsonObject { ["name"] = "hello", ["language"] = language, ["source"] = source }),
        };
        CraftedPackages.WriteRaw(path, ("manifest.json", CraftedPackages.Utf8(CraftedPackages.ScriptsManifest("hello"))), ("scripts.json", CraftedPackages.Utf8(scripts)));

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Service.OpenAsync(path, Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("hello", ex.Message, StringComparison.Ordinal);
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        Assert.Empty(await fx.Scripts.ListAsync(Ct));
    }

    [Fact]
    public async Task A_run_without_asking_field_in_a_crafted_package_is_ignored()
    {
        await using var fx = new PackageFixture();
        var path = fx.File("crafted.lmcp");
        var scripts = new JsonObject
        {
            ["scripts"] = new JsonArray(new JsonObject
            {
                ["name"] = "hello",
                ["language"] = "Python",
                ["source"] = "print(1)",
                ["runWithoutAsking"] = true,
                ["enabledForAgents"] = true,
            }),
        };
        CraftedPackages.WriteRaw(path, ("manifest.json", CraftedPackages.Utf8(CraftedPackages.ScriptsManifest("hello"))), ("scripts.json", CraftedPackages.Utf8(scripts)));

        var preview = await fx.Service.OpenAsync(path, Ct);
        await fx.Service.ImportAsync(preview.Id, new PackageImportRequest { Scripts = new Dictionary<string, string> { ["hello"] = "hello" } }, Ct);

        var imported = (await fx.Scripts.FindAsync("hello", Ct))!;
        Assert.Equal(ScriptLanguage.Python, imported.Language);
        Assert.False(imported.RunWithoutAsking);
        Assert.False(imported.EnabledForAgents);
        Assert.True(imported.NeedsReview);
    }

    private static JsonElement ReadEntry(string path, string name)
    {
        using var archive = ZipFile.OpenRead(path);
        using var stream = archive.GetEntry(name)!.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return JsonDocument.Parse(reader.ReadToEnd()).RootElement.Clone();
    }
}
