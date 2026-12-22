using System.Text.Json.Nodes;
using LocalMcp.Core.Runtime;
using LocalMcp.Scripting.Python;

namespace LocalMcp.Scripting.Tests.Python;

/// <summary>The install record (<c>install.json</c>): old records load, and the place is kept (PLAN 7j).</summary>
public sealed class PythonInstallationTests : IDisposable
{
    private readonly AppPaths _paths = AppPaths.ForTemp();

    public void Dispose()
    {
        var root = Path.GetDirectoryName(_paths.DataDirectory)!;
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private PythonFolders Folders => PythonFolders.For(_paths);

    private PythonInstallation ReadRecord(string json)
    {
        Directory.CreateDirectory(Folders.Root);
        File.WriteAllText(Folders.InstallRecord, json);
        return PythonInstallation.Read(Folders);
    }

    [Fact]
    public void A_record_from_before_Wave_12_loads_without_a_place()
    {
        // As v0.9.0 wrote it.
        var installed = ReadRecord("{\n  \"schemaVersion\": 1,\n  \"uv\": \"0.13.14\",\n  \"python\": \"3.14.10\"\n}");

        Assert.Equal(("0.13.14", "3.14.10"), (installed.UvVersion, installed.RecordedPython));
        Assert.Null(installed.Place);
    }

    [Fact]
    public void The_place_is_written_and_read_back()
    {
        var place = new PythonPlace(@"D:\My projects\demo\project\python", "0123456789abcdef");

        PythonInstallation.Write(Folders, "0.13.14", "3.14.10", place);

        var installed = PythonInstallation.Read(Folders);
        Assert.Equal(("0.13.14", "3.14.10"), (installed.UvVersion, installed.RecordedPython));
        Assert.Equal(place, installed.Place);
        var json = JsonNode.Parse(File.ReadAllText(Folders.InstallRecord))!.AsObject();
        Assert.Equal(["schemaVersion", "uv", "python", "folder", "machine"], json.Select(p => p.Key));
        Assert.Equal(1, (int)json["schemaVersion"]!);
    }

    [Fact]
    public void A_record_written_without_a_place_has_no_place_fields()
    {
        PythonInstallation.Write(Folders, "0.13.14", null);

        var json = JsonNode.Parse(File.ReadAllText(Folders.InstallRecord))!.AsObject();
        Assert.Equal(["schemaVersion", "uv", "python"], json.Select(p => p.Key));
        Assert.Null(PythonInstallation.Read(Folders).Place);
    }

    [Theory]
    [InlineData("""{"uv": "0.13.14", "python": "3.14.10", "folder": "C:\\x\\python"}""")]
    [InlineData("""{"uv": "0.13.14", "python": "3.14.10", "machine": "0123456789abcdef"}""")]
    [InlineData("""{"uv": "0.13.14", "python": "3.14.10", "folder": "", "machine": "0123456789abcdef"}""")]
    [InlineData("""{"uv": "0.13.14", "python": "3.14.10", "folder": 5, "machine": ["x"]}""")]
    public void Half_a_place_is_no_place(string json)
    {
        var installed = ReadRecord(json);

        Assert.Equal("0.13.14", installed.UvVersion);
        Assert.Null(installed.Place);
    }

    [Fact]
    public void A_damaged_record_has_no_versions_and_no_place()
    {
        var installed = ReadRecord("{ not json");

        Assert.Null(installed.UvVersion);
        Assert.Null(installed.Place);
    }

    [Fact]
    public void The_same_place_ignores_the_case_of_the_folder_but_not_the_machine()
    {
        var place = new PythonPlace(@"C:\Demo\project\python", "0123456789abcdef");

        Assert.True(place.IsSameAs(new PythonPlace(@"c:\demo\PROJECT\python", "0123456789abcdef")));
        Assert.False(place.IsSameAs(new PythonPlace(@"C:\Demo2\project\python", "0123456789abcdef")));
        Assert.False(place.IsSameAs(new PythonPlace(@"C:\Demo\project\python", "fedcba9876543210")));
    }

    [Fact]
    public void The_place_of_this_process_is_the_python_folder_and_the_machine_id()
    {
        var place = PythonPlace.Of(new PythonFolders(Folders.Root + Path.DirectorySeparatorChar), MachineIdentity.Current());

        Assert.Equal(Folders.Root, place.Folder);
        Assert.Equal(MachineIdentity.Current(), place.Machine);
    }
}
