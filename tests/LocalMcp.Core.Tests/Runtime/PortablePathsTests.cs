using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Tests.Runtime;

public sealed class PortablePathsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "local-mcp-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void An_installed_copy_keeps_machine_files_in_the_settings_folder()
    {
        var paths = new AppPaths("settings", "data");

        Assert.False(paths.IsPortable);
        Assert.Equal("settings", paths.MachineDirectory);
        Assert.Null(paths.PortableRoot);
        Assert.Null(paths.ProjectDirectory);
        Assert.Null(paths.ProjectFilesDirectory);
        Assert.Null(paths.ProjectFilePath);
    }

    [Fact]
    public void The_current_users_paths_are_where_they_have_always_been()
    {
        var paths = AppPaths.ForCurrentUser();

        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "local-mcp"), paths.SettingsDirectory);
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "local-mcp"), paths.DataDirectory);
        Assert.Equal(paths.SettingsDirectory, paths.MachineDirectory);
        Assert.False(paths.IsPortable);
    }

    [Fact]
    public void A_portable_copy_keeps_everything_under_its_project_folder()
    {
        var paths = AppPaths.ForPortable(_root + Path.DirectorySeparatorChar, "abc123");
        var project = Path.Combine(_root, "project");

        Assert.True(paths.IsPortable);
        Assert.Equal(_root, paths.PortableRoot);
        Assert.Equal(project, paths.ProjectDirectory);
        Assert.Equal(project, paths.DataDirectory);
        Assert.Equal(Path.Combine(project, "settings"), paths.SettingsDirectory);
        Assert.Equal(Path.Combine(project, "machine", "abc123"), paths.MachineDirectory);
        Assert.Equal(Path.Combine(project, "files"), paths.ProjectFilesDirectory);
        Assert.Equal(Path.Combine(project, "project.json"), paths.ProjectFilePath);
        Assert.Equal(Path.Combine(project, "workspaces"), paths.WorkspacesDirectory);
        Assert.Equal(Path.Combine(project, "workspaces-saved"), paths.SavedWorkspacesDirectory);
    }

    [Fact]
    public void Portable_mode_is_found_from_the_project_file_next_to_the_program_folder()
    {
        var program = Path.Combine(_root, "current");
        Directory.CreateDirectory(program);
        Assert.Null(AppPaths.FindPortableRoot(program));
        Assert.False(AppPaths.Resolve(program, "id").IsPortable);

        Directory.CreateDirectory(Path.Combine(_root, "project"));
        Assert.Null(AppPaths.FindPortableRoot(program));

        File.WriteAllText(Path.Combine(_root, "project", "project.json"), "{}");
        Assert.Equal(_root, AppPaths.FindPortableRoot(program + Path.DirectorySeparatorChar));
        var paths = AppPaths.Resolve(program, "id");
        Assert.True(paths.IsPortable);
        Assert.Equal(Path.Combine(_root, "project", "machine", "id"), paths.MachineDirectory);
    }

    [Fact]
    public void The_machine_id_names_a_user_on_a_computer_whatever_the_case()
    {
        var id = MachineIdentity.From("S-1-5-21-1-2-3-1001", "DESKTOP-A");

        Assert.Matches("^[0-9a-f]{16}$", id);
        Assert.Equal(id, MachineIdentity.From("s-1-5-21-1-2-3-1001", "desktop-a"));
        Assert.NotEqual(id, MachineIdentity.From("S-1-5-21-1-2-3-1001", "DESKTOP-B"));
        Assert.NotEqual(id, MachineIdentity.From("S-1-5-21-1-2-3-1002", "DESKTOP-A"));
        Assert.Equal(MachineIdentity.Current(), MachineIdentity.Current());
    }

    [Theory]
    [InlineData("files", true)]
    [InlineData("FILES\\data", true)]
    [InlineData("files/data/shop.db", true)]
    [InlineData("settings\\profiles.json", false)]
    [InlineData("filesystem", false)]
    [InlineData("C:\\files", false)]
    [InlineData("\\files", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void A_project_relative_path_starts_with_the_files_folder(string? path, bool expected) =>
        Assert.Equal(expected, ProjectPaths.IsProjectRelative(path));

    [Fact]
    public void A_project_relative_path_resolves_under_the_files_folder()
    {
        var paths = AppPaths.ForPortable(_root, "id");
        var files = Path.Combine(_root, "project", "files");

        Assert.True(ProjectPaths.TryResolve(paths, "files", out var full));
        Assert.Equal(files, full);
        Assert.True(ProjectPaths.TryResolve(paths, "files/data\\shop.db", out full));
        Assert.Equal(Path.Combine(files, "data", "shop.db"), full);
    }

    [Theory]
    [InlineData("files\\..\\settings")]
    [InlineData("files\\..")]
    [InlineData("files\\.\\a")]
    [InlineData("files\\\\a")]
    [InlineData("files\\a\\")]
    [InlineData("files\\a.")]
    [InlineData("files\\a ")]
    [InlineData("files\\a:stream")]
    [InlineData("files\\a*")]
    [InlineData("settings")]
    [InlineData("C:\\elsewhere")]
    public void A_path_that_could_leave_the_files_folder_does_not_resolve(string path)
    {
        var paths = AppPaths.ForPortable(_root, "id");

        Assert.False(ProjectPaths.TryResolve(paths, path, out var full));
        Assert.Equal(string.Empty, full);
    }

    [Fact]
    public void An_installed_copy_has_no_project_relative_paths()
    {
        var paths = new AppPaths(Path.Combine(_root, "s"), Path.Combine(_root, "d"));

        Assert.False(ProjectPaths.TryResolve(paths, "files\\a", out _));
        Assert.False(ProjectPaths.TryMakeRelative(paths, Path.Combine(_root, "d", "files", "a"), out _));
    }

    [Fact]
    public void A_full_path_inside_the_files_folder_becomes_relative()
    {
        var paths = AppPaths.ForPortable(_root, "id");
        var files = Path.Combine(_root, "project", "files");

        Assert.True(ProjectPaths.TryMakeRelative(paths, files + Path.DirectorySeparatorChar, out var relative));
        Assert.Equal("files", relative);
        Assert.True(ProjectPaths.TryMakeRelative(paths, Path.Combine(files.ToUpperInvariant(), "Data", "shop.db"), out relative));
        Assert.Equal("files\\Data\\shop.db", relative);

        Assert.False(ProjectPaths.TryMakeRelative(paths, Path.Combine(_root, "project", "settings"), out _));
        Assert.False(ProjectPaths.TryMakeRelative(paths, files + "-other", out _));
        Assert.False(ProjectPaths.TryMakeRelative(paths, Path.Combine(files, "..", "settings"), out _));
        Assert.False(ProjectPaths.TryMakeRelative(paths, "files\\a", out _));
    }
}
