using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Server.Approval;

/// <summary>
/// The answers "Allow for this session" (PLAN 7h, <see cref="ApprovalDecision.AllowForSession"/>):
/// per MCP session, the keys of the requests the user allowed to run again without asking.
/// Forgotten when the session ends (<see cref="ISessionObserver"/>), so a new session asks
/// again. Thread-safe.
/// </summary>
/// <remarks>
/// A key is a SHA-256 (<see cref="PythonKey"/>) over what the user saw and approved, so changed
/// code, packages or a different Python version is a different key. Each session keeps at most
/// <see cref="MaxKeysPerSession"/> keys; past that the oldest is dropped (it then asks again).
/// </remarks>
internal sealed class SessionApprovals : ISessionObserver
{
    public const int MaxKeysPerSession = 256;

    private readonly ConcurrentDictionary<string, SessionKeys> _sessions = new(StringComparer.Ordinal);

    /// <summary>
    /// The key of a Python run (PLAN 7h): the source as the runtime writes it, the declared
    /// packages and the Python version, each length-prefixed so no two different inputs give
    /// the same text to hash.
    /// </summary>
    public static string PythonKey(string normalizedSource, IReadOnlyList<string> packages, string pythonVersion)
    {
        ArgumentNullException.ThrowIfNull(normalizedSource);
        ArgumentNullException.ThrowIfNull(packages);
        ArgumentNullException.ThrowIfNull(pythonVersion);
        var text = new StringBuilder("python\n");
        Append(text, normalizedSource);
        text.Append(packages.Count).Append('\n');
        foreach (var package in packages)
        {
            Append(text, package);
        }

        Append(text, pythonVersion);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>Whether the user allowed <paramref name="key"/> for the rest of <paramref name="sessionId"/>.</summary>
    public bool Covers(string sessionId, string key) =>
        _sessions.TryGetValue(sessionId, out var keys) && keys.Contains(key);

    /// <summary>Records that the user allowed <paramref name="key"/> for the rest of <paramref name="sessionId"/>.</summary>
    public void Allow(string sessionId, string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentException.ThrowIfNullOrEmpty(key);
        _sessions.GetOrAdd(sessionId, _ => new SessionKeys()).Add(key);
    }

    /// <summary>How many sessions hold approvals (for tests).</summary>
    public int SessionCount => _sessions.Count;

    public ValueTask SessionEndedAsync(string sessionId)
    {
        _sessions.TryRemove(sessionId, out _);
        return ValueTask.CompletedTask;
    }

    private static void Append(StringBuilder text, string value) =>
        text.Append(value.Length).Append(':').Append(value).Append('\n');

    private sealed class SessionKeys
    {
        private readonly Lock _lock = new();
        private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
        private readonly Queue<string> _order = new();

        public bool Contains(string key)
        {
            lock (_lock)
            {
                return _keys.Contains(key);
            }
        }

        public void Add(string key)
        {
            lock (_lock)
            {
                if (!_keys.Add(key))
                {
                    return;
                }

                _order.Enqueue(key);
                while (_order.Count > MaxKeysPerSession)
                {
                    _keys.Remove(_order.Dequeue());
                }
            }
        }
    }
}
