using System.Security.Principal;

namespace LocalMcp.App.Shell;

/// <summary>
/// Single instance per user (SPEC 4.2). The first process holds a named mutex; a later one
/// finds the mutex, sets a named event and exits, and the first process reacts by showing its
/// window. The names carry the user's SID and live in the session namespace (<c>Local\</c>),
/// so two users never collide and one user cannot claim another user's names.
/// </summary>
/// <remarks>
/// Only the existence of the mutex matters (it lives as long as the first process holds its
/// handle), so there is no thread affinity: the instance can be disposed on any thread.
/// </remarks>
public sealed class SingleInstance : IDisposable
{
    private readonly EventWaitHandle _activate;
    private readonly Mutex _mutex;
    private RegisteredWaitHandle? _wait;

    /// <param name="name">Base name of the kernel objects. Tests pass a unique one.</param>
    public SingleInstance(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        // The event exists before the mutex, so a second process that finds the mutex can
        // always signal, and an early signal waits in the (auto-reset) event until Listen.
        _activate = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}.activate");
        _mutex = new Mutex(initiallyOwned: false, $@"Local\{name}.instance", out var createdNew);
        IsPrimary = createdNew;
    }

    /// <summary>True for the first process of this user; false if another one is running.</summary>
    public bool IsPrimary { get; }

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
    /// time a later process signals. A signal sent before this call is delivered right away.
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

        _wait = ThreadPool.RegisterWaitForSingleObject(
            _activate,
            (_, _) => onActivationRequested(),
            state: null,
            Timeout.Infinite,
            executeOnlyOnce: false);
    }

    /// <summary>Secondary only: asks the primary process to show its window.</summary>
    public void SignalPrimary()
    {
        if (IsPrimary)
        {
            throw new InvalidOperationException("The primary instance has no one to signal.");
        }

        _activate.Set();
    }

    public void Dispose()
    {
        _wait?.Unregister(null);
        _wait = null;
        _mutex.Dispose();
        _activate.Dispose();
    }
}
