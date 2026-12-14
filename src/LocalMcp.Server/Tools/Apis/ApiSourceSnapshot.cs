using LocalMcp.Core.Contracts;
using Microsoft.Extensions.Logging;

namespace LocalMcp.Server.Tools.Apis;

/// <summary>
/// The API sources as tool visibility needs them (PLAN 7i): synchronously, and current. The
/// list is read from <see cref="IApiSourceStore"/> when first asked and again after each
/// <see cref="IApiSourceStore.Changed"/>, which this raises as <see cref="Changed"/> so open
/// sessions' tool lists follow. A store that cannot be read gives no sources (fail closed: a
/// remote client then gets no API tools).
/// </summary>
internal sealed partial class ApiSourceSnapshot : IDisposable
{
    private readonly IApiSourceStore? _store;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private IReadOnlyList<ApiSource>? _sources;
    private int _version;

    public ApiSourceSnapshot(IEnumerable<IApiSourceStore> stores, ILogger<ApiSourceSnapshot> logger)
    {
        ArgumentNullException.ThrowIfNull(stores);
        _store = stores.LastOrDefault();
        _logger = logger;
        if (_store is not null)
        {
            _store.Changed += OnStoreChanged;
        }
    }

    /// <summary>Raised after the store changed; the next read of <see cref="Current"/> sees the change.</summary>
    public event EventHandler? Changed;

    /// <summary>Every API source, enabled or not.</summary>
    public IReadOnlyList<ApiSource> Current
    {
        get
        {
            int version;
            lock (_lock)
            {
                if (_sources is { } cached)
                {
                    return cached;
                }

                version = _version;
            }

            var loaded = Load();
            lock (_lock)
            {
                // A change while loading wins: the next read loads again.
                if (_version == version)
                {
                    _sources = loaded;
                }
            }

            return loaded;
        }
    }

    public void Dispose()
    {
        if (_store is not null)
        {
            _store.Changed -= OnStoreChanged;
        }
    }

    private void OnStoreChanged(object? sender, EventArgs e)
    {
        lock (_lock)
        {
            _sources = null;
            _version++;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private List<ApiSource> Load()
    {
        if (_store is null)
        {
            return [];
        }

        try
        {
            // Visibility is decided synchronously (a session's options are filled in a
            // synchronous hook). The store keeps its sources in memory after the first read, and
            // this runs on a transport or timer thread without a synchronization context.
            return [.. _store.ListAsync().GetAwaiter().GetResult()];
        }
#pragma warning disable CA1031 // Any failure to read the sources hides the API tools from remote clients, never shows them.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogLoadFailed(ex);
            return [];
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read the API sources for the tool lists; remote clients get no API tools until they can be read.")]
    private partial void LogLoadFailed(Exception exception);
}
