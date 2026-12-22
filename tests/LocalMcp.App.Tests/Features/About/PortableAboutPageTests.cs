using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using LocalMcp.App.Features.About;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Features.About;

/// <summary>
/// The About page of a portable copy (PLAN 7j): it says the copy does not check for updates and
/// how to update it by hand, and shows the project's folder and its name, which can be changed.
/// </summary>
public sealed class PortableAboutPageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "local-mcp-tests", "about-portable-" + Guid.NewGuid().ToString("N"), "Sales demo");
    private readonly AppPaths _paths;
    private readonly FakeUpdateClient _client = new();
    private readonly UpdateService _updates;

    public PortableAboutPageTests()
    {
        _paths = AppPaths.ForPortable(_root, "machine-a");
        _updates = UpdateTestSupport.NewService(_client, UpdateTestSupport.NewTime(), _paths);
    }

    public void Dispose()
    {
        _updates.Dispose();
        var parent = Path.GetDirectoryName(_root)!;
        if (Directory.Exists(parent))
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    [Fact]
    public void It_says_the_copy_is_portable_and_how_to_update_it_by_hand()
    {
        var vm = NewViewModel(FakeProjectStore.Named("Sales demo"));

        Assert.True(vm.IsPortable);
        Assert.StartsWith("Version ", vm.Version, StringComparison.Ordinal);
        Assert.EndsWith("(portable copy)", vm.Version, StringComparison.Ordinal);
        Assert.DoesNotContain("+", vm.Version, StringComparison.Ordinal);
        Assert.Equal("This is a portable copy of local-mcp. It does not check for updates and never downloads one.", vm.StatusText);
        Assert.False(vm.UpdatesAvailable);
        Assert.Null(vm.ErrorText);

        Assert.NotNull(vm.UpdateByHand);
        Assert.Contains("LocalMcp-win-Portable.zip", vm.UpdateByHand, StringComparison.Ordinal);
        Assert.Contains("unpack it", vm.UpdateByHand, StringComparison.Ordinal);
        Assert.Contains("move this copy's 'project' folder into the unpacked folder, replacing the empty 'project' folder there", vm.UpdateByHand, StringComparison.Ordinal);

        Assert.Equal(Path.Combine(_root, "project"), vm.ProjectFolder);
        Assert.True(vm.HasProject);
        Assert.Equal("Sales demo", vm.ProjectName);
        Assert.Equal("Sales demo", vm.ProjectNameInput);
        Assert.Null(vm.ProjectError);
        Assert.False(vm.RenameProjectCommand.CanExecute(null)); // nothing to change yet
        Assert.Equal(0, _client.Calls);
    }

    [Fact]
    public void The_name_can_be_changed()
    {
        var store = FakeProjectStore.Named("Sales demo");
        var vm = NewViewModel(store);

        vm.ProjectNameInput = "  Sales 2027  ";
        Assert.True(vm.RenameProjectCommand.CanExecute(null));
        vm.RenameProjectCommand.Execute(null);

        Assert.Equal("Sales 2027", store.Current!.Name);
        Assert.Equal("Sales 2027", vm.ProjectName);
        Assert.Equal("Sales 2027", vm.ProjectNameInput);
        Assert.Null(vm.ProjectError);
        Assert.Equal("The project is now named 'Sales 2027'.", vm.ProjectMessage);
        Assert.False(vm.RenameProjectCommand.CanExecute(null));

        vm.ProjectNameInput = "Sales 2028"; // typing again takes the old confirmation away
        Assert.Null(vm.ProjectMessage);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("two\nlines")]
    public void A_refused_name_shows_the_refusal_and_changes_nothing(string name)
    {
        var store = FakeProjectStore.Named("Sales demo");
        var vm = NewViewModel(store);

        vm.ProjectNameInput = name;
        vm.RenameProjectCommand.Execute(null);

        Assert.Equal("A project name has 1 to 100 characters and no control characters.", vm.ProjectError);
        Assert.Null(vm.ProjectMessage);
        Assert.Equal("Sales demo", store.Current!.Name);
        Assert.Equal("Sales demo", vm.ProjectName);
        Assert.Equal(name, vm.ProjectNameInput); // left for the user to correct

        vm.ProjectNameInput = "Sales 2027";
        vm.RenameProjectCommand.Execute(null);

        Assert.Null(vm.ProjectError);
        Assert.Equal("Sales 2027", store.Current!.Name);
    }

    [Fact]
    public void The_refusal_of_the_real_store_is_shown_in_the_ui_language()
    {
        Directory.CreateDirectory(_paths.ProjectDirectory!);
        File.WriteAllText(_paths.ProjectFilePath!, string.Empty); // as in a freshly unpacked release zip
        using var _ = UiCulture.Use("fi-FI");
        var store = new ProjectStore(_paths);
        var vm = NewViewModel(store);
        Assert.Equal("Sales demo", vm.ProjectName); // the folder's name until the user changes it

        vm.ProjectNameInput = new string('x', PortableLayout.MaxNameLength + 1);
        vm.RenameProjectCommand.Execute(null);

        Assert.Equal("Projektin nimessä on 1–100 merkkiä eikä ohjausmerkkejä.", vm.ProjectError);
        Assert.Equal("Sales demo", store.Current!.Name);

        vm.ProjectNameInput = "Myynti 2027";
        vm.RenameProjectCommand.Execute(null);

        Assert.Null(vm.ProjectError);
        Assert.Equal("Projektin nimi on nyt 'Myynti 2027'.", vm.ProjectMessage);
        Assert.Equal("Myynti 2027", new ProjectStore(_paths).Current!.Name); // saved in project.json
    }

    [Fact]
    public void A_name_changed_elsewhere_is_followed_while_the_page_is_shown()
    {
        var store = FakeProjectStore.Named("Sales demo");
        var vm = NewViewModel(store);
        vm.Attach();

        store.Rename("Renamed elsewhere");
        Assert.Equal("Renamed elsewhere", vm.ProjectName);
        Assert.Equal("Renamed elsewhere", vm.ProjectNameInput); // an untouched box follows

        vm.ProjectNameInput = "Half typed";
        store.Rename("Renamed again");
        Assert.Equal("Renamed again", vm.ProjectName);
        Assert.Equal("Half typed", vm.ProjectNameInput); // a box being edited is left alone

        vm.Detach();
        store.Rename("While the page was away");
        Assert.Equal("Renamed again", vm.ProjectName);

        vm.Attach(); // shown again: catches up
        Assert.Equal("While the page was away", vm.ProjectName);
    }

    [Fact]
    public void A_project_file_that_cannot_be_read_is_reported_and_left_alone()
    {
        Directory.CreateDirectory(_paths.ProjectDirectory!);
        File.WriteAllText(_paths.ProjectFilePath!, "{ \"format\": 99 }");
        var vm = NewViewModel(new ProjectStore(_paths));

        Assert.True(vm.IsPortable);
        Assert.Null(vm.ProjectName);
        Assert.Contains("has format 99", vm.ProjectError, StringComparison.Ordinal);
        Assert.False(vm.RenameProjectCommand.CanExecute(null));
        Assert.Equal("{ \"format\": 99 }", File.ReadAllText(_paths.ProjectFilePath!));
        Assert.Equal(AboutViewModel.PortableText, vm.StatusText); // the rest of the page still works
    }

    [Fact]
    public void Without_a_project_store_the_page_still_says_it_is_portable()
    {
        var vm = new AboutViewModel(_updates, new FakeShellCommands(), UpdateTestSupport.NewTime(), paths: _paths);

        Assert.True(vm.IsPortable);
        Assert.False(vm.HasProject);
        Assert.Null(vm.ProjectName);
        Assert.Equal(Path.Combine(_root, "project"), vm.ProjectFolder);
        Assert.False(vm.RenameProjectCommand.CanExecute(null));
    }

    [Fact]
    public void An_installed_copy_has_no_portable_section()
    {
        var installed = AppPaths.ForTemp();
        var client = new FakeUpdateClient { InstalledVersion = "1.4.2" };
        using var service = UpdateTestSupport.NewService(client, UpdateTestSupport.NewTime(), installed);
        var vm = new AboutViewModel(service, new FakeShellCommands(), UpdateTestSupport.NewTime(), paths: installed, project: new FakeProjectStore());

        Assert.False(vm.IsPortable);
        Assert.Equal("Version 1.4.2", vm.Version);
        Assert.Null(vm.UpdateByHand);
        Assert.Null(vm.ProjectFolder);
        Assert.False(vm.HasProject);
        Assert.Null(vm.ProjectName);
        Assert.True(vm.UpdatesAvailable);
        Assert.True(vm.CheckForUpdatesCommand.CanExecute(null));
        Assert.Equal("Updates are checked at start-up and once a day.", vm.StatusText);
    }

    [Fact]
    public void The_page_renders_the_portable_section_only_in_a_portable_copy()
    {
        string[] portable = [];
        string[] installed = [];
        string? nameBox = null;
        ShellTestSupport.RunOnSta(() =>
        {
            var view = Render(NewViewModel(FakeProjectStore.Named("Sales demo")));
            portable = Texts(view);
            nameBox = Descendants(view).OfType<TextBox>().Single().Text;

            using var service = UpdateTestSupport.NewService(new FakeUpdateClient(), UpdateTestSupport.NewTime());
            installed = Texts(Render(new AboutViewModel(service, new FakeShellCommands(), UpdateTestSupport.NewTime())));
        });

        Assert.Contains(AboutViewModel.PortableText, portable);
        Assert.Contains(AboutViewModel.UpdateByHandText, portable);
        Assert.Contains("Project", portable);
        Assert.Contains("Rename", portable);
        Assert.Contains(portable, t => t.Contains(Path.Combine(_root, "project"), StringComparison.Ordinal));
        Assert.Equal("Sales demo", nameBox);
        Assert.DoesNotContain("Check for updates", portable);

        Assert.Contains("Check for updates", installed);
        Assert.DoesNotContain("Project", installed);
        Assert.DoesNotContain("Rename", installed);
        Assert.DoesNotContain(AboutViewModel.UpdateByHandText, installed);
    }

    private AboutViewModel NewViewModel(IProjectStore store) =>
        new(_updates, new FakeShellCommands(), UpdateTestSupport.NewTime(), paths: _paths, project: store);

    private static AboutView Render(AboutViewModel viewModel)
    {
        var view = new AboutView(viewModel);
        view.Measure(new Size(800, 2000));
        view.Arrange(new Rect(0, 0, 800, 2000));
        view.UpdateLayout();
        return view;
    }

    /// <summary>The text of every visible TextBlock and button.</summary>
    private static string[] Texts(DependencyObject root) =>
    [
        .. Descendants(root).Select(d => d switch
        {
            TextBlock block => new TextRange(block.ContentStart, block.ContentEnd).Text,
            Button { Content: string text } => text,
            _ => null,
        }).OfType<string>(),
    ];

    /// <summary>Everything under <paramref name="root"/> that is not inside a collapsed part.</summary>
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is UIElement { Visibility: not Visibility.Visible })
            {
                continue;
            }

            yield return child;
            foreach (var grandchild in Descendants(child))
            {
                yield return grandchild;
            }
        }
    }
}
