using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using LocalMcp.Core.Apis;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Packages;
using LocalMcp.Core.Tests.Workspace;
using LocalMcp.Testing;

namespace LocalMcp.Core.Tests.Packages;

/// <summary>
/// One user's app for package tests: a real workspace manager, package service and API source
/// store (so imported APIs meet the store's own rules), in-memory profiles and scripts.
/// </summary>
internal sealed class PackageFixture : IAsyncDisposable
{
    public PackageFixture(ProjectPackageLimits? limits = null)
    {
        Workspace = new WorkspaceFixture();
        Apis = new JsonApiSourceStore(Workspace.Paths, Profiles);
        Service = new ProjectPackageService(Workspace.Manager, Profiles, Scripts, Apis, Workspace.Paths, TimeProvider.System, limits ?? new ProjectPackageLimits());
        Directory.CreateDirectory(Files);
    }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public WorkspaceFixture Workspace { get; }

    public InMemoryProfileStore Profiles { get; } = new();

    public InMemoryScriptLibrary Scripts { get; } = new();

    public InMemorySecretStore Secrets { get; } = new();

    public JsonApiSourceStore Apis { get; }

    public ProjectPackageService Service { get; }

    /// <summary>A folder for package files, outside the app's folders.</summary>
    public string Files => Path.Combine(Path.GetDirectoryName(Workspace.Paths.DataDirectory)!, "files");

    /// <summary>The folder opened packages are unpacked into.</summary>
    public string ImportRoot => Path.Combine(Workspace.Paths.DataDirectory, ProjectPackageService.ImportFolderName);

    public string File(string name) => Path.Combine(Files, name);

    /// <summary>A saved workspace with a table loaded from <paramref name="source"/>.</summary>
    public async Task SaveWorkspaceAsync(string name, SourceProfile source, string table = "orders", int rows = 5, string session = "s1")
    {
        var ws = await Workspace.GetAsync(session);
        var writer = await ws.CreateTableAsync(table, [new WorkspaceColumn("id", "BIGINT"), new WorkspaceColumn("amount", "DECIMAL(18,4)")], true, source, Ct);
        await using (writer)
        {
            for (var i = 0; i < rows; i++)
            {
                writer.AppendRow([(long)i, 10.5m + i]);
            }

            await writer.CompleteAsync(Ct);
        }

        await Workspace.Manager.SaveAsync(session, SavedWorkspaceLocation.Saved(name), false, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        Apis.Dispose();
        await Workspace.DisposeAsync();
    }
}

/// <summary>Builds package files by hand, the way someone crafting one would.</summary>
internal static class CraftedPackages
{
    public static JsonObject Manifest(int version = 1, string format = "local-mcp-package") => new()
    {
        ["format"] = format,
        ["formatVersion"] = version,
        ["appVersion"] = "9.9.9",
        ["createdAt"] = "2026-12-10T10:00:00Z",
        ["createdBy"] = "Someone",
        ["note"] = "Crafted.",
    };

    public static JsonObject ScriptsManifest(params string[] names)
    {
        var manifest = Manifest();
        manifest["scripts"] = new JsonArray(names.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
        return manifest;
    }

    public static byte[] ScriptsJson(params string[] names) => Encoding.UTF8.GetBytes(new JsonObject
    {
        ["scripts"] = new JsonArray(names.Select(n => (JsonNode?)new JsonObject { ["name"] = n, ["description"] = "d", ["source"] = "output(1)" }).ToArray()),
    }.ToJsonString());

    /// <summary>A valid package with one script, plus <paramref name="extra"/> entries.</summary>
    public static void Write(string path, params (string Name, byte[] Content)[] extra) =>
        WriteRaw(path, [("manifest.json", Encoding.UTF8.GetBytes(ScriptsManifest("hello").ToJsonString())), ("scripts.json", ScriptsJson("hello")), .. extra]);

    public static void WriteRaw(string path, params (string Name, byte[] Content)[] entries) =>
        WriteRaw(path, entries.Select(e => (e.Name, e.Content, 0)).ToArray());

    public static void WriteRaw(string path, (string Name, byte[] Content, int ExternalAttributes)[] entries)
    {
        using var stream = new FileStream(path, FileMode.Create);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (name, content, attributes) in entries)
        {
            var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
            entry.ExternalAttributes = attributes;
            using var output = entry.Open();
            output.Write(content);
        }
    }

    public static byte[] Utf8(JsonNode node) => Encoding.UTF8.GetBytes(node.ToJsonString());
}
