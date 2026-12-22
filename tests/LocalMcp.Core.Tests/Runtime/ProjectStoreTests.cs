using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Tests.Runtime;

public sealed class ProjectStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "local-mcp-tests", Guid.NewGuid().ToString("N"), "My project");
    private readonly AppPaths _paths;

    public ProjectStoreTests()
    {
        _paths = AppPaths.ForPortable(_root, "id");
        Directory.CreateDirectory(_paths.ProjectDirectory!);
    }

    public void Dispose() => Directory.Delete(Path.GetDirectoryName(_root)!, recursive: true);

    private void Write(string json) => File.WriteAllText(_paths.ProjectFilePath!, json);

    private JsonObject ReadFile() => (JsonObject)JsonNode.Parse(File.ReadAllText(_paths.ProjectFilePath!))!;

    [Fact]
    public void An_installed_copy_has_no_project()
    {
        var store = new ProjectStore(new AppPaths("settings", "data"));

        Assert.Null(store.Current);
        Assert.Throws<InvalidOperationException>(() => store.Rename("x"));
        Assert.Throws<InvalidOperationException>(() => store.MarkOpened("1.0.0"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{\"format\":1}")]
    public void A_fresh_project_file_gets_an_id_and_the_folders_name(string json)
    {
        Write(json);

        var project = new ProjectStore(_paths).Current!;

        Assert.Equal("My project", project.Name);
        Assert.NotEqual(Guid.Empty, project.Id);
        Assert.Equal(1, project.Format);
        Assert.Null(project.LastOpenedBy);

        var again = new ProjectStore(_paths).Current!;
        Assert.Equal(project.Id, again.Id);
        Assert.Equal("My project", again.Name);
    }

    [Fact]
    public void A_complete_file_is_read_and_not_rewritten()
    {
        var id = Guid.NewGuid();
        Write($$"""{"format":1,"id":"{{id}}","name":" Sales ","last_opened_by":"0.10.0","future":true}""");
        var before = File.GetLastWriteTimeUtc(_paths.ProjectFilePath!);

        var project = new ProjectStore(_paths).Current!;

        Assert.Equal(id, project.Id);
        Assert.Equal("Sales", project.Name);
        Assert.Equal("0.10.0", project.LastOpenedBy);
        Assert.Equal(before, File.GetLastWriteTimeUtc(_paths.ProjectFilePath!));
    }

    [Fact]
    public void Renaming_and_marking_save_and_keep_unknown_properties()
    {
        Write("""{"format":1,"future":{"a":1}}""");
        var store = new ProjectStore(_paths);
        var changes = 0;
        store.Changed += (_, _) => changes++;

        store.Rename("  Sales 2026  ");
        store.MarkOpened("0.10.0");
        store.MarkOpened("0.10.0");

        Assert.Equal(2, changes);
        Assert.Equal("Sales 2026", store.Current!.Name);
        var file = ReadFile();
        Assert.Equal("Sales 2026", (string?)file["name"]);
        Assert.Equal("0.10.0", (string?)file["last_opened_by"]);
        Assert.Equal(1, (int?)file["future"]!["a"]);
        Assert.Equal(store.Current.Id.ToString(), (string?)file["id"]);
        Assert.False(File.Exists(_paths.ProjectFilePath + ".tmp"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a\tb")]
    public void A_bad_name_is_refused(string name)
    {
        Write("{}");
        var store = new ProjectStore(_paths);

        var error = Assert.Throws<LocalMcpException>(() => store.Rename(name));

        Assert.Equal(ErrorCode.Usage, error.Code);
        Assert.Equal("My project", store.Current!.Name);
    }

    [Fact]
    public void A_name_longer_than_the_limit_is_refused()
    {
        Write("{}");
        var store = new ProjectStore(_paths);

        Assert.Throws<LocalMcpException>(() => store.Rename(new string('a', PortableLayout.MaxNameLength + 1)));
        store.Rename(new string('a', PortableLayout.MaxNameLength));
    }

    [Fact]
    public void A_newer_format_is_refused_and_the_file_is_left_alone()
    {
        const string Json = """{"format":2,"id":"not read"}""";
        Write(Json);

        var error = Assert.Throws<LocalMcpException>(() => new ProjectStore(_paths).Current);

        Assert.Equal(ErrorCode.Usage, error.Code);
        Assert.Contains("format 2", error.Message, StringComparison.Ordinal);
        Assert.Equal(Json, File.ReadAllText(_paths.ProjectFilePath!));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1]")]
    [InlineData("{\"format\":\"one\"}")]
    [InlineData("{\"format\":0}")]
    public void An_unreadable_file_is_refused_and_left_alone(string json)
    {
        Write(json);

        var error = Assert.Throws<LocalMcpException>(() => new ProjectStore(_paths).Current);

        Assert.Equal(ErrorCode.Usage, error.Code);
        Assert.Equal(json, File.ReadAllText(_paths.ProjectFilePath!));
    }

    [Theory]
    [InlineData("C:\\", "local-mcp")]
    [InlineData("C:\\Projects\\Sales\\", "Sales")]
    public void The_default_name_comes_from_the_folder(string root, string expected)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows paths.");
        Assert.Equal(expected, ProjectStore.DefaultName(root));
    }
}
