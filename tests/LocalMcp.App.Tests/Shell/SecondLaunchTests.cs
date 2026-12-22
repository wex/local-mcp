using System.IO.Pipes;
using LocalMcp.App.Shell;
using LocalMcp.Core.Runtime;

namespace LocalMcp.App.Tests.Shell;

/// <summary>
/// A second launch when copies differ (PLAN 7j): the running instance says which copy it is,
/// and a launch from another copy tells the user instead of bringing that window forward.
/// </summary>
public sealed class SecondLaunchTests
{
    private const string Sales = @"D:\Projects\Sales";
    private const string Hr = @"D:\Projects\HR";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan NobodyThere = TimeSpan.FromMilliseconds(300);

    private static readonly InstanceIdentity Installed = new(null, null);

    private static string UniqueName() => $"local-mcp-test.{Guid.NewGuid():N}";

    [Fact]
    public void A_second_launch_of_the_installed_copy_shows_the_running_window_as_before()
    {
        var decision = SecondLaunch.Decide(InstanceRole.SameSession, Installed, Installed);

        Assert.True(decision.ActivatesRunningInstance);
        Assert.Null(decision.Message);
    }

    [Fact]
    public void A_second_launch_of_the_installed_copy_in_another_session_gets_the_same_message_as_before()
    {
        var decision = SecondLaunch.Decide(InstanceRole.OtherSession, Installed, Installed);

        Assert.Equal(SingleInstance.OtherSessionMessage, decision.Message);
    }

    [Fact]
    public void A_running_instance_that_publishes_nothing_is_an_installed_copy_from_before_portable_projects()
    {
        Assert.True(SecondLaunch.Decide(InstanceRole.SameSession, Installed, running: null).ActivatesRunningInstance);
        Assert.Equal(SingleInstance.OtherSessionMessage, SecondLaunch.Decide(InstanceRole.OtherSession, Installed, running: null).Message);
    }

    [Theory]
    [InlineData(@"D:\Projects\Sales")]
    [InlineData(@"d:\projects\sales\")]
    [InlineData("D:/Projects/Sales")]
    public void A_second_launch_of_the_same_portable_copy_shows_the_running_window(string runningRoot)
    {
        var decision = SecondLaunch.Decide(InstanceRole.SameSession, new InstanceIdentity(Sales, null), new InstanceIdentity(runningRoot, "Sales 2026"));

        Assert.True(decision.ActivatesRunningInstance);
    }

    [Fact]
    public void A_launch_from_another_portable_folder_says_which_project_runs_and_from_where()
    {
        var decision = SecondLaunch.Decide(InstanceRole.SameSession, new InstanceIdentity(Hr, null), new InstanceIdentity(Sales, "Sales 2026"));

        Assert.False(decision.ActivatesRunningInstance);
        Assert.Contains("already running with the project \"Sales 2026\" from the folder", decision.Message, StringComparison.Ordinal);
        Assert.Contains(Sales, decision.Message, StringComparison.Ordinal);
        Assert.Contains("exit the running one (tray icon, Exit)", decision.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Hr, decision.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_running_portable_copy_whose_project_is_not_open_yet_is_named_by_its_folder()
    {
        var decision = SecondLaunch.Decide(InstanceRole.SameSession, Installed, new InstanceIdentity(Sales, null));

        Assert.Contains("already running from the folder", decision.Message, StringComparison.Ordinal);
        Assert.Contains(Sales, decision.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_installed_copy_launched_while_a_portable_one_runs_does_not_show_that_window()
    {
        var decision = SecondLaunch.Decide(InstanceRole.SameSession, Installed, new InstanceIdentity(Sales, "Sales 2026"));

        Assert.False(decision.ActivatesRunningInstance);
        Assert.Contains("\"Sales 2026\"", decision.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_portable_copy_launched_while_the_installed_one_runs_says_so()
    {
        var decision = SecondLaunch.Decide(InstanceRole.SameSession, new InstanceIdentity(Sales, null), Installed);

        Assert.False(decision.ActivatesRunningInstance);
        Assert.StartsWith("The installed copy of local-mcp is already running.", decision.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_portable_copy_launched_while_something_that_publishes_nothing_runs_does_not_show_that_window()
    {
        var decision = SecondLaunch.Decide(InstanceRole.SameSession, new InstanceIdentity(Sales, null), running: null);

        Assert.False(decision.ActivatesRunningInstance);
        Assert.StartsWith("Another copy of local-mcp is already running.", decision.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Another_copy_in_another_session_is_named_and_the_user_is_sent_there()
    {
        var decision = SecondLaunch.Decide(InstanceRole.OtherSession, new InstanceIdentity(Hr, null), new InstanceIdentity(Sales, "Sales 2026"));

        Assert.Contains("\"Sales 2026\"", decision.Message, StringComparison.Ordinal);
        Assert.Contains(Sales, decision.Message, StringComparison.Ordinal);
        Assert.Contains("in another Windows session of this user", decision.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_primary_instance_has_no_second_launch_decision()
    {
        Assert.Throws<ArgumentException>(() => SecondLaunch.Decide(InstanceRole.Primary, Installed, Installed));
    }

    [Fact]
    public void The_message_is_in_finnish_in_a_finnish_ui()
    {
        using var _ = UiCulture.Use("fi-FI");

        var decision = SecondLaunch.Decide(InstanceRole.SameSession, new InstanceIdentity(Hr, null), new InstanceIdentity(Sales, "Myynti"));

        Assert.StartsWith("local-mcp on jo käynnissä: projekti ”Myynti” kansiosta", decision.Message, StringComparison.Ordinal);
        Assert.Contains("lopeta käynnissä oleva (ilmoitusalueen kuvake, Lopeta)", decision.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_identity_comes_from_the_paths_and_an_installed_copy_never_has_a_project()
    {
        var portable = AppPaths.ForPortable(Sales, "0123456789abcdef");

        Assert.Equal(new InstanceIdentity(Sales, "Sales 2026"), InstanceIdentity.Of(portable, "Sales 2026"));
        Assert.Equal(new InstanceIdentity(Sales, null), InstanceIdentity.Of(portable));
        Assert.Equal(Installed, InstanceIdentity.Of(AppPaths.ForTemp(), "ignored"));
        Assert.True(InstanceIdentity.Of(portable).IsPortable);
        Assert.False(Installed.IsPortable);
    }

    [Fact]
    public async Task A_later_launch_reads_what_the_first_instance_publishes()
    {
        var name = UniqueName();
        var identity = new InstanceIdentity(Sales, "Sales \"2026\"\näö");
        using var publisher = InstanceIdentityPipe.Publish(name, () => identity);

        var read = await InstanceIdentityPipe.TryReadAsync(name, Timeout, TestContext.Current.CancellationToken);

        Assert.Equal(identity, read);
    }

    [Fact]
    public async Task Every_launch_gets_the_identity_of_that_moment()
    {
        var name = UniqueName();
        var project = (string?)null;
        using var publisher = InstanceIdentityPipe.Publish(name, () => new InstanceIdentity(Sales, Volatile.Read(ref project)));

        // Before the project is open, then after it, then after a rename; and two at once.
        Assert.Equal(new InstanceIdentity(Sales, null), await InstanceIdentityPipe.TryReadAsync(name, Timeout, TestContext.Current.CancellationToken));
        Volatile.Write(ref project, "Sales");
        Assert.Equal(new InstanceIdentity(Sales, "Sales"), await InstanceIdentityPipe.TryReadAsync(name, Timeout, TestContext.Current.CancellationToken));
        Volatile.Write(ref project, "Sales 2026");
        var both = await Task.WhenAll(
            InstanceIdentityPipe.TryReadAsync(name, Timeout, TestContext.Current.CancellationToken),
            InstanceIdentityPipe.TryReadAsync(name, Timeout, TestContext.Current.CancellationToken));
        Assert.All(both, read => Assert.Equal(new InstanceIdentity(Sales, "Sales 2026"), read));
    }

    [Fact]
    public async Task An_installed_copy_publishes_that_it_is_one()
    {
        var name = UniqueName();
        using var publisher = InstanceIdentityPipe.Publish(name, () => Installed);

        var read = await InstanceIdentityPipe.TryReadAsync(name, Timeout, TestContext.Current.CancellationToken);

        Assert.Equal(Installed, read);
        Assert.True(SecondLaunch.Decide(InstanceRole.SameSession, Installed, read).ActivatesRunningInstance);
    }

    [Fact]
    public async Task Nothing_published_reads_as_nothing_within_the_timeout()
    {
        var read = await InstanceIdentityPipe.TryReadAsync(UniqueName(), NobodyThere, TestContext.Current.CancellationToken);

        Assert.Null(read);
    }

    [Fact]
    public async Task After_the_first_instance_stopped_publishing_there_is_nothing_to_read()
    {
        var name = UniqueName();
        var publisher = InstanceIdentityPipe.Publish(name, () => Installed);
        Assert.NotNull(await InstanceIdentityPipe.TryReadAsync(name, Timeout, TestContext.Current.CancellationToken));

        publisher.Dispose();
        publisher.Dispose();

        // The pipe goes away as its server loop ends.
        var deadline = DateTime.UtcNow + Timeout;
        while (await InstanceIdentityPipe.TryReadAsync(name, NobodyThere, TestContext.Current.CancellationToken) is not null)
        {
            Assert.True(DateTime.UtcNow < deadline, "The identity was still published.");
        }
    }

    [Fact]
    public async Task The_next_instance_can_publish_under_the_same_name()
    {
        var name = UniqueName();
        InstanceIdentityPipe.Publish(name, () => new InstanceIdentity(Sales, "Sales")).Dispose();
        using var next = InstanceIdentityPipe.Publish(name, () => new InstanceIdentity(Hr, "HR"));

        var deadline = DateTime.UtcNow + Timeout;
        InstanceIdentity? read;
        while ((read = await InstanceIdentityPipe.TryReadAsync(name, Timeout, TestContext.Current.CancellationToken))?.ProjectName != "HR")
        {
            Assert.True(DateTime.UtcNow < deadline, $"Read {read} instead of the next instance.");
        }
    }

    [Theory]
    [InlineData("not json\n")]
    [InlineData("")]
    [InlineData("[1, 2]\n")]
    public async Task An_answer_that_is_not_an_identity_reads_as_nothing(string answer)
    {
        var name = UniqueName();
        using var server = new NamedPipeServerStream(
            InstanceIdentityPipe.PipeName(name), PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var serving = Task.Run(
            async () =>
            {
                await server.WaitForConnectionAsync(TestContext.Current.CancellationToken);
                await server.WriteAsync(System.Text.Encoding.UTF8.GetBytes(answer), TestContext.Current.CancellationToken);
                server.Disconnect();
            },
            TestContext.Current.CancellationToken);

        var read = await InstanceIdentityPipe.TryReadAsync(name, Timeout, TestContext.Current.CancellationToken);
        await serving;

        Assert.Null(read);
    }

    [Fact]
    public async Task An_instance_that_connects_but_never_answers_reads_as_nothing_within_the_timeout()
    {
        var name = UniqueName();
        using var server = new NamedPipeServerStream(
            InstanceIdentityPipe.PipeName(name), PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var connected = server.WaitForConnectionAsync(TestContext.Current.CancellationToken);

        var read = await InstanceIdentityPipe.TryReadAsync(name, NobodyThere, TestContext.Current.CancellationToken);
        await connected;

        Assert.Null(read);
    }

    [Fact]
    public void The_pipe_is_named_after_the_single_instance_name_of_the_user()
    {
        using var instance = new SingleInstance(UniqueName());

        Assert.Equal(instance.Name + ".instance", InstanceIdentityPipe.PipeName(instance.Name));
        Assert.StartsWith("local-mcp.S-1-", InstanceIdentityPipe.PipeName(SingleInstance.NameForCurrentUser()), StringComparison.Ordinal);
    }
}
