namespace LocalMcp.Server.Sessions;

/// <summary>
/// One <c>Changed</c> event fed by the change events of several sources, for an
/// <see cref="IToolVisibility"/>: it subscribes to the sources when its first handler is added
/// and unsubscribes when the last one is removed, so a visibility nobody listens to holds no
/// subscriptions. The sources are found when it first subscribes, so services resolved late
/// (Python's settings and runtime) are looked up only then. Thread-safe.
/// </summary>
internal sealed class ChangeRelay
{
    private readonly object _sender;
    private readonly Func<IEnumerable<ChangeSource>> _sources;
    private readonly Lock _lock = new();
    private EventHandler? _handlers;
    private List<ChangeSource>? _subscribed;

    /// <param name="sender">The object the relayed event names as its sender.</param>
    /// <param name="sources">The sources, asked each time the relay subscribes.</param>
    public ChangeRelay(object sender, Func<IEnumerable<ChangeSource>> sources)
    {
        _sender = sender;
        _sources = sources;
    }

    public void Add(EventHandler? handler)
    {
        if (handler is null)
        {
            return;
        }

        lock (_lock)
        {
            if (_subscribed is null)
            {
                _subscribed = _sources().ToList();
                foreach (var source in _subscribed)
                {
                    source.Subscribe(OnSourceChanged);
                }
            }

            _handlers += handler;
        }
    }

    public void Remove(EventHandler? handler)
    {
        if (handler is null)
        {
            return;
        }

        lock (_lock)
        {
            _handlers -= handler;
            if (_handlers is null && _subscribed is not null)
            {
                foreach (var source in _subscribed)
                {
                    source.Unsubscribe(OnSourceChanged);
                }

                _subscribed = null;
            }
        }
    }

    private void OnSourceChanged(object? sender, EventArgs e)
    {
        EventHandler? handlers;
        lock (_lock)
        {
            handlers = _handlers;
        }

        handlers?.Invoke(_sender, EventArgs.Empty);
    }
}

/// <summary>One change event a <see cref="ChangeRelay"/> listens to.</summary>
/// <param name="Subscribe">Adds a handler to the source's event.</param>
/// <param name="Unsubscribe">Removes it.</param>
internal sealed record ChangeSource(Action<EventHandler> Subscribe, Action<EventHandler> Unsubscribe);
