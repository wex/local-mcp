using System.Security.Principal;
using LocalMcp.App.Localization;

namespace LocalMcp.App.Shell;

/// <summary>What this process is, as decided by <see cref="SingleInstance"/>.</summary>
public enum InstanceRole
{
    /// <summary>The only instance of this user: run.</summary>
    Primary,

    /// <summary>Another instance runs in this Windows session: ask it to show its window, then exit.</summary>
    SameSession,

    /// <summary>
    /// Another instance of this user runs in a different Windows session (console and remote
    /// desktop at once). Its window cannot be shown here: tell the user and exit.
    /// </summary>
    OtherSession,
}

/// <summary>Whether a named object is visible in this Windows session only or in all sessions of the user.</summary>
public enum InstanceScope
{
    Session,
    User,
}

/// <summary>
/// Creates the named kernel objects behind <see cref="SingleInstance"/>. The real one is
/// <see cref="WindowsInstanceNamespace"/>; tests substitute one that simulates a second
/// Windows session, which cannot be created in a test.
/// </summary>
public interface IInstanceNamespace
{
    /// <summary>
    /// Creates or opens a named mutex of the current user. Throws
    /// <see cref="WaitHandleCannotBeOpenedException"/> or <see cref="UnauthorizedAccessException"/>
    /// if an object of that name exists but belongs to someone else.
    /// </summary>
    Mutex CreateMutex(string name, InstanceScope scope, out bool createdNew);

    /// <summary>Creates or opens a named auto-reset event of the current user; same exceptions.</summary>
    EventWaitHandle CreateEvent(string name, InstanceScope scope);
}

/// <summary>
/// The real kernel objects, through .NET 10's <see cref="NamedWaitHandleOptions"/>:
/// <c>CurrentUserOnly</c> creates the object with a DACL that admits only the current user
/// (and lets administrators read its security descriptor), and refuses to open an existing object
/// another user created or created with a different DACL. <see cref="InstanceScope.User"/>
/// objects live in the <c>Global\</c> namespace (<c>CurrentSessionOnly = false</c>), which every
/// session of the user sees; <see cref="InstanceScope.Session"/> objects in <c>Local\</c>.
/// </summary>
/// <remarks>
/// Creating mutexes and events in <c>Global\</c> needs no privilege: <c>SeCreateGlobalPrivilege</c>
/// is required only for file mappings and symbolic links. Checked on Windows 11 from a
/// medium-integrity process whose token lacks that privilege.
/// </remarks>
public sealed class WindowsInstanceNamespace : IInstanceNamespace
{
    public static WindowsInstanceNamespace Instance { get; } = new();

    public Mutex CreateMutex(string name, InstanceScope scope, out bool createdNew) =>
        new(initiallyOwned: false, name, Options(scope), out createdNew);

    public EventWaitHandle CreateEvent(string name, InstanceScope scope) =>
        new(false, EventResetMode.AutoReset, name, Options(scope));

    private static NamedWaitHandleOptions Options(InstanceScope scope) => new()
    {
        CurrentUserOnly = true,
        CurrentSessionOnly = scope == InstanceScope.Session,
    };
}

/// <summary>
/// One instance per user, across Windows sessions (SPEC 4.2). The MCP pipe name is per user and
/// pipes are visible to every session, so a second instance in another session of the same user
/// would compete for the pipe.
/// </summary>
/// <remarks>
/// <para>Three objects, all admitting only the current user:</para>
/// <list type="bullet">
/// <item>a session mutex (<c>Local\</c>): the first process in this session holds it. A later
/// process that finds it is <see cref="InstanceRole.SameSession"/> and signals the activation
/// event, as before;</item>
/// <item>a user mutex (<c>Global\</c>): taken next by the first process of the session. If it
/// already exists, the instance that holds it runs in another session of this user
/// (<see cref="InstanceRole.OtherSession"/>): the process releases both mutexes and exits with a
/// message, because a window in another session cannot be shown here;</item>
/// <item>the activation event (<c>Local\</c>), created before the mutexes so that a later process
/// that finds the session mutex can always signal, and an early signal waits in the
/// (auto-reset) event until <see cref="Listen"/>.</item>
/// </list>
/// <para>The session mutex is taken first so that two launches in one session never both reach
/// the user mutex. The names carry the user's SID, and an existing object of another owner is
/// never opened: if someone else squats a name, the check falls back to what it can do
/// (<see cref="Warning"/>), and the pipe listener, which refuses a second server, still prevents
/// two working instances.</para>
/// <para>Only the existence of the mutexes matters (they live as long as the process holds the
/// handles), so there is no thread affinity: the instance can be disposed on any thread.</para>
/// </remarks>
public sealed class SingleInstance : IDisposable
{
    /// <summary>Shown by a launch in another Windows session of the same user.</summary>
    public static string OtherSessionMessage => T.Get("Shell.OtherSession");

    private readonly EventWaitHandle? _activate;
    private Mutex? _sessionMutex;
    private Mutex? _userMutex;
    private RegisteredWaitHandle? _wait;

    /// <param name="name">Base name of the kernel objects. Tests pass a unique one.</param>
    public SingleInstance(string name)
        : this(name, WindowsInstanceNamespace.Instance)
    {
    }

    /// <param name="name">Base name of the kernel objects.</param>
    /// <param name="objects">Where the objects are created; tests simulate sessions.</param>
    public SingleInstance(string name, IInstanceNamespace objects)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(objects);
        Name = name;

        try
        {
            _activate = objects.CreateEvent($"{name}.activate", InstanceScope.Session);
            _sessionMutex = objects.CreateMutex($"{name}.session", InstanceScope.Session, out var firstInSession);
            if (!firstInSession)
            {
                Role = InstanceRole.SameSession;
                return;
            }
        }
        catch (Exception ex) when (IsForeignObject(ex))
        {
            _activate?.Dispose();
            _activate = null;
            Role = InstanceRole.Primary;
            Warning = $"The single-instance check could not be made in this Windows session: {ex.Message}";
            return;
        }

        try
        {
            _userMutex = objects.CreateMutex($"{name}.user", InstanceScope.User, out var firstForUser);
            if (!firstForUser)
            {
                // Release at once, so that a launch racing us in this session finds out the same way.
                ReleaseMutexes();
                Role = InstanceRole.OtherSession;
                return;
            }
        }
        catch (Exception ex) when (IsForeignObject(ex))
        {
            Warning = $"The check for local-mcp in other Windows sessions could not be made: {ex.Message}";
        }

        Role = InstanceRole.Primary;
    }

    /// <summary>The base name the kernel objects were created with; <see cref="InstanceIdentityPipe"/> names its pipe after it.</summary>
    public string Name { get; }

    public InstanceRole Role { get; }

    /// <summary>True for the first process of this user; false if another one is running.</summary>
    public bool IsPrimary => Role == InstanceRole.Primary;

    /// <summary>
    /// Set when an object name was taken by someone else and part of the check could not be made;
    /// the process then runs as <see cref="InstanceRole.Primary"/>. For the log.
    /// </summary>
    public string? Warning { get; }

    /// <summary>Base name for the current user: <c>local-mcp.&lt;SID&gt;</c>.</summary>
    public static string NameForCurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value ?? Environment.UserName;
        return $"local-mcp.{sid}";
    }

    public static SingleInstance ForCurrentUser() => new(NameForCurrentUser());

    /// <summary>
    /// Primary only: calls <paramref name="onActivationRequested"/> on a thread-pool thread each
    /// time a later process in this session signals. A signal sent before this call is delivered
    /// right away.
    /// </summary>
    public void Listen(Action onActivationRequested)
    {
        ArgumentNullException.ThrowIfNull(onActivationRequested);
        if (!IsPrimary)
        {
            throw new InvalidOperationException("Only the primary instance listens for activation.");
        }

        if (_wait is not null)
        {
            throw new InvalidOperationException("Already listening.");
        }

        if (_activate is null)
        {
            // Degraded (see Warning): nobody can signal us.
            return;
        }

        _wait = ThreadPool.RegisterWaitForSingleObject(
            _activate,
            (_, _) => onActivationRequested(),
            state: null,
            Timeout.Infinite,
            executeOnlyOnce: false);
    }

    /// <summary>
    /// Not primary: asks the primary process to show its window. Returns false, without
    /// signalling, when the primary runs in another Windows session
    /// (<see cref="InstanceRole.OtherSession"/>); show <see cref="OtherSessionMessage"/> instead.
    /// </summary>
    public bool SignalPrimary()
    {
        switch (Role)
        {
            case InstanceRole.SameSession:
                _activate!.Set();
                return true;
            case InstanceRole.OtherSession:
                return false;
            default:
                throw new InvalidOperationException("The primary instance has no one to signal.");
        }
    }

    public void Dispose()
    {
        _wait?.Unregister(null);
        _wait = null;
        ReleaseMutexes();
        _activate?.Dispose();
    }

    private static bool IsForeignObject(Exception ex) => ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException;

    private void ReleaseMutexes()
    {
        _userMutex?.Dispose();
        _userMutex = null;
        _sessionMutex?.Dispose();
        _sessionMutex = null;
    }
}
