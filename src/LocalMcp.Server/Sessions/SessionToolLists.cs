using LocalMcp.Server.Tools;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Sessions;

/// <summary>
/// The tool lists of open sessions (PLAN 7i). <see cref="Create"/> builds a session's tool
/// collection from every <see cref="IToolVisibility"/> and keeps track of it; when a visibility
/// raises <see cref="IToolVisibility.Changed"/> (Python turned on or off or its runtime state,
/// the API sources, the client policies, the remote access settings), every tracked collection
/// is recomputed after <see cref="Debounce"/> of quiet, so a burst of changes is one update.
/// </summary>
/// <remarks>
/// <para>How the client hears of it: the MCP SDK (2.4.1) subscribes each session's server to
/// its <see cref="McpServerOptions.ToolCollection"/>'s <c>Changed</c> event and answers every
/// change with <c>notifications/tools/list_changed</c> (it advertises <c>tools.listChanged</c>
/// when a collection is given). A session on an <c>initialize</c>-era protocol revision gets it
/// on its session channel (the pipe, or the HTTP session's GET stream); a 2026-07-28 client gets
/// it on a <c>subscriptions/listen</c> stream it opened for <c>toolsListChanged</c>. So a
/// session's collection is changed in place, never replaced: tools are added and removed inside
/// one <see cref="McpServerPrimitiveCollection{T}.DeferChangedEvents"/> scope, which raises one
/// event (one notification) per session and none when nothing changed. A sessionless request
/// (a remote 2026-07-28 client) builds its list afresh anyway.</para>
/// <para>A tool removed while one of its calls runs does not stop that call: the SDK found the
/// tool when the call started. The server instructions are sent once, at <c>initialize</c>,
/// and do not change; tool descriptions carry what an agent needs.</para>
/// <para>Collections are held weakly, so a session whose server is gone (and a sessionless
/// request's server) drops out by itself; <see cref="Forget"/> drops one at once.</para>
/// </remarks>
internal sealed partial class SessionToolLists : IDisposable
{
    /// <summary>How long changes must stop before the lists are recomputed.</summary>
    public static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(250);

    private readonly ToolCatalog _catalog;
    private readonly IReadOnlyList<IToolVisibility> _visibility;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly Lock _refresh = new();
    private readonly List<Entry> _entries = [];
    private readonly ITimer _timer;
    private bool _subscribed;
    private bool _disposed;

    public SessionToolLists(ToolCatalog catalog, IEnumerable<IToolVisibility> visibility, TimeProvider time, ILogger<SessionToolLists> logger)
    {
        ArgumentNullException.ThrowIfNull(visibility);
        ArgumentNullException.ThrowIfNull(time);
        _catalog = catalog;
        _visibility = visibility.ToList();
        _logger = logger;
        _timer = time.CreateTimer(_ => OnTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Raised after the lists were recomputed (for tests). Never throws to the caller.</summary>
    internal event EventHandler? Refreshed;

    /// <summary>Sessions whose tool list is tracked (for tests).</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                Prune();
                return _entries.Count;
            }
        }
    }

    /// <summary>Whether <paramref name="identity"/>'s session shows <paramref name="toolName"/> now: every visibility must show it.</summary>
    public bool IsVisible(SessionIdentity identity, string toolName) => _visibility.All(v => v.IsVisible(identity, toolName));

    /// <summary>A new session's tool collection, holding the tools it may see now, kept up to date from here on.</summary>
    public McpServerPrimitiveCollection<McpServerTool> Create(SessionIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var collection = _catalog.CreateCollection(name => IsVisible(identity, name));
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Prune();
            _entries.Add(new Entry(identity, new WeakReference<McpServerPrimitiveCollection<McpServerTool>>(collection)));
            if (!_subscribed)
            {
                // Subscribed with the first session, so the visibilities' sources are looked up
                // only once the container is built and something listens.
                _subscribed = true;
                foreach (var visibility in _visibility)
                {
                    visibility.Changed += OnVisibilityChanged;
                }
            }
        }

        return collection;
    }

    /// <summary>Stops updating <paramref name="collection"/> (its session ended).</summary>
    public void Forget(McpServerPrimitiveCollection<McpServerTool>? collection)
    {
        if (collection is null)
        {
            return;
        }

        lock (_lock)
        {
            _entries.RemoveAll(e => !e.Collection.TryGetTarget(out var held) || ReferenceEquals(held, collection));
        }
    }

    /// <summary>
    /// Recomputes every tracked session's tool list now: tools it may now see are added, tools it
    /// may no longer see are removed, in one change per session.
    /// </summary>
    public void Refresh()
    {
        List<(SessionIdentity Identity, McpServerPrimitiveCollection<McpServerTool> Collection)> live;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            Prune();
            live = [];
            foreach (var entry in _entries)
            {
                if (entry.Collection.TryGetTarget(out var collection))
                {
                    live.Add((entry.Identity, collection));
                }
            }
        }

        // One refresh at a time, so two bursts never interleave their changes to a collection.
        lock (_refresh)
        {
            foreach (var (identity, collection) in live)
            {
                try
                {
                    Update(identity, collection);
                }
#pragma warning disable CA1031 // One session's failure must not keep the others' lists stale; it is logged.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    LogRefreshFailed(ex, identity.ClientLabel);
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _entries.Clear();
            if (_subscribed)
            {
                foreach (var visibility in _visibility)
                {
                    visibility.Changed -= OnVisibilityChanged;
                }
            }
        }

        _timer.Dispose();
    }

    private void Update(SessionIdentity identity, McpServerPrimitiveCollection<McpServerTool> collection)
    {
        // Decide first, then change: a visibility that throws leaves the list as it was.
        var wanted = _catalog.Tools.Select(t => (Tool: t, Visible: IsVisible(identity, t.ProtocolTool.Name))).ToList();
        using (collection.DeferChangedEvents())
        {
            foreach (var (tool, visible) in wanted)
            {
                var present = collection.TryGetPrimitive(tool.ProtocolTool.Name, out _);
                if (visible && !present)
                {
                    collection.TryAdd(tool);
                }
                else if (!visible && present)
                {
                    collection.Remove(tool);
                }
            }
        }
    }

    private void OnVisibilityChanged(object? sender, EventArgs e)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            // Every change pushes the update back, so a burst ends in one update.
            _timer.Change(Debounce, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnTimer()
    {
        try
        {
            Refresh();
        }
#pragma warning disable CA1031 // A timer callback must not crash the app; the failure is logged.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogRefreshFailed(ex, "*");
        }

        Refreshed?.Invoke(this, EventArgs.Empty);
    }

    private void Prune() => _entries.RemoveAll(e => !e.Collection.TryGetTarget(out _));

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not update the tool list of a session of client {Client}.")]
    private partial void LogRefreshFailed(Exception exception, string client);

    private sealed record Entry(SessionIdentity Identity, WeakReference<McpServerPrimitiveCollection<McpServerTool>> Collection);
}
