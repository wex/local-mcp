using System.Security.AccessControl;
using System.Security.Principal;
using LocalMcp.App.Shell;

namespace LocalMcp.App.Tests.Shell;

public sealed class SingleInstanceTests
{
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    private static string UniqueName() => $"local-mcp-test.{Guid.NewGuid():N}";

    [Fact]
    public void First_instance_is_primary_and_second_is_not()
    {
        var name = UniqueName();
        using var first = new SingleInstance(name);
        using var second = new SingleInstance(name);

        Assert.True(first.IsPrimary);
        Assert.False(second.IsPrimary);
    }

    [Fact]
    public void Instances_with_different_names_are_independent()
    {
        using var a = new SingleInstance(UniqueName());
        using var b = new SingleInstance(UniqueName());

        Assert.True(a.IsPrimary);
        Assert.True(b.IsPrimary);
    }

    [Fact]
    public void After_the_primary_exits_the_next_launch_is_primary()
    {
        var name = UniqueName();
        var first = new SingleInstance(name);
        Assert.True(first.IsPrimary);
        first.Dispose();

        using var next = new SingleInstance(name);
        Assert.True(next.IsPrimary);
    }

    [Fact]
    public async Task Second_launch_signals_the_primary()
    {
        var name = UniqueName();
        using var primary = new SingleInstance(name);
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        primary.Listen(() => activated.TrySetResult());

        using (var second = new SingleInstance(name))
        {
            Assert.Equal(InstanceRole.SameSession, second.Role);
            Assert.True(second.SignalPrimary());
        }

        await activated.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Each_later_launch_signals_again()
    {
        var name = UniqueName();
        using var primary = new SingleInstance(name);
        var count = 0;
        var twice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        primary.Listen(() =>
        {
            if (Interlocked.Increment(ref count) == 2)
            {
                twice.TrySetResult();
            }
        });

        using (var second = new SingleInstance(name))
        {
            second.SignalPrimary();
        }

        // The event is auto-reset: wait until the first signal was consumed before sending the next.
        await WaitUntilAsync(() => Volatile.Read(ref count) == 1);
        using (var third = new SingleInstance(name))
        {
            third.SignalPrimary();
        }

        await twice.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_signal_sent_before_the_primary_listens_is_not_lost()
    {
        var name = UniqueName();
        using var primary = new SingleInstance(name);
        using (var second = new SingleInstance(name))
        {
            second.SignalPrimary();
        }

        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        primary.Listen(() => activated.TrySetResult());

        await activated.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public void Roles_are_enforced()
    {
        var name = UniqueName();
        using var primary = new SingleInstance(name);
        using var second = new SingleInstance(name);

        Assert.Throws<InvalidOperationException>(() => primary.SignalPrimary());
        Assert.Throws<InvalidOperationException>(() => second.Listen(() => { }));
    }

    [Fact]
    public void Name_for_current_user_contains_the_user_sid()
    {
        var name = SingleInstance.NameForCurrentUser();
        Assert.StartsWith("local-mcp.S-1-", name, StringComparison.Ordinal);
    }

    [Fact]
    public void The_user_mutex_is_global_and_admits_only_this_user()
    {
        var name = UniqueName();
        using var primary = new SingleInstance(name);
        Assert.Equal(InstanceRole.Primary, primary.Role);
        Assert.Null(primary.Warning);

        // Visible to every session of the user, while the session mutex and event are not.
        Assert.True(Mutex.TryOpenExisting($@"Global\{name}.user", out var global));
        Assert.False(Mutex.TryOpenExisting($@"Global\{name}.session", out _));
        Assert.True(Mutex.TryOpenExisting($@"Local\{name}.session", out var local));
        Assert.True(EventWaitHandle.TryOpenExisting($@"Local\{name}.activate", out var activate));
        using (global)
        using (local)
        using (activate)
        {
            using var identity = WindowsIdentity.GetCurrent();
            foreach (var security in new CommonObjectSecurity[] { global!.GetAccessControl(), local!.GetAccessControl(), activate!.GetAccessControl() })
            {
                Assert.Equal(identity.User, security.GetOwner(typeof(SecurityIdentifier)));
                var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<AccessRule>().ToList();
                Assert.All(rules, r => Assert.Equal(AccessControlType.Allow, r.AccessControlType));

                // Full access for the user only; administrators may read the security descriptor.
                var others = rules.Where(r => r.IdentityReference != identity.User).ToList();
                Assert.All(others, r => Assert.Equal(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), r.IdentityReference));
                Assert.Contains(rules, r => r.IdentityReference == identity.User);
            }
        }
    }

    [Fact]
    public void A_global_name_squatted_by_a_foreign_object_is_never_opened()
    {
        // Someone created our user mutex first, with a DACL that lets everyone in.
        var name = UniqueName();
        var everyone = new MutexSecurity();
        everyone.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), MutexRights.FullControl, AccessControlType.Allow));
        using var squatter = MutexAcl.Create(false, $@"Global\{name}.user", out var created, everyone);
        Assert.True(created);

        using var instance = new SingleInstance(name);

        // Falls back to the per-session check instead of trusting the foreign object.
        Assert.Equal(InstanceRole.Primary, instance.Role);
        Assert.Contains("other Windows sessions", instance.Warning, StringComparison.Ordinal);
        using var second = new SingleInstance(name);
        Assert.Equal(InstanceRole.SameSession, second.Role);
    }

    [Fact]
    public async Task A_launch_in_another_session_of_the_user_does_not_run_and_does_not_signal()
    {
        var name = UniqueName();
        using var primary = new SingleInstance(name, new SimulatedSession(1));
        Assert.Equal(InstanceRole.Primary, primary.Role);
        var activations = 0;
        primary.Listen(() => Interlocked.Increment(ref activations));

        using (var elsewhere = new SingleInstance(name, new SimulatedSession(2)))
        {
            Assert.Equal(InstanceRole.OtherSession, elsewhere.Role);
            Assert.False(elsewhere.IsPrimary);
            Assert.False(elsewhere.SignalPrimary());
            Assert.Throws<InvalidOperationException>(() => elsewhere.Listen(() => { }));

            // A second launch there finds the same, because the first released what it took.
            using var again = new SingleInstance(name, new SimulatedSession(2));
            Assert.Equal(InstanceRole.OtherSession, again.Role);
        }

        // A launch in the primary's own session still brings its window forward.
        using (var here = new SingleInstance(name, new SimulatedSession(1)))
        {
            Assert.Equal(InstanceRole.SameSession, here.Role);
            Assert.True(here.SignalPrimary());
        }

        await WaitUntilAsync(() => Volatile.Read(ref activations) == 1);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(1, Volatile.Read(ref activations));
    }

    [Fact]
    public void After_the_primary_exits_a_launch_in_another_session_is_primary()
    {
        var name = UniqueName();
        var first = new SingleInstance(name, new SimulatedSession(1));
        using (var blocked = new SingleInstance(name, new SimulatedSession(2)))
        {
            Assert.Equal(InstanceRole.OtherSession, blocked.Role);
        }

        first.Dispose();

        using var next = new SingleInstance(name, new SimulatedSession(2));
        Assert.Equal(InstanceRole.Primary, next.Role);
        using var back = new SingleInstance(name, new SimulatedSession(1));
        Assert.Equal(InstanceRole.OtherSession, back.Role);
    }

    [Fact]
    public void A_squatted_session_name_falls_back_to_running()
    {
        var name = UniqueName();
        using var instance = new SingleInstance(name, new SimulatedSession(1) { ForeignScope = InstanceScope.Session });

        Assert.Equal(InstanceRole.Primary, instance.Role);
        Assert.Contains("this Windows session", instance.Warning, StringComparison.Ordinal);
        instance.Listen(() => { }); // Nothing to listen on; must not throw.
    }

    /// <summary>
    /// One simulated Windows session of the user, inside the real one: session-scoped names get
    /// the session's number, user-scoped names are shared by every simulated session.
    /// </summary>
    private sealed class SimulatedSession(int id) : IInstanceNamespace
    {
        /// <summary>Objects of this scope belong to someone else.</summary>
        public InstanceScope? ForeignScope { get; init; }

        public Mutex CreateMutex(string name, InstanceScope scope, out bool createdNew)
        {
            ThrowIfForeign(name, scope);
            return WindowsInstanceNamespace.Instance.CreateMutex(Map(name, scope), InstanceScope.Session, out createdNew);
        }

        public EventWaitHandle CreateEvent(string name, InstanceScope scope)
        {
            ThrowIfForeign(name, scope);
            return WindowsInstanceNamespace.Instance.CreateEvent(Map(name, scope), InstanceScope.Session);
        }

        private string Map(string name, InstanceScope scope) =>
            scope == InstanceScope.Session ? $"{name}.simulated-session-{id}" : $"{name}.simulated-user";

        private void ThrowIfForeign(string name, InstanceScope scope)
        {
            if (scope == ForeignScope)
            {
                throw new WaitHandleCannotBeOpenedException($"An object named '{name}' exists and belongs to someone else.");
            }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + SignalTimeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition not met in time.");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }
}
