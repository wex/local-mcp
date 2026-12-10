using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Threading.Channels;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Tunnels;
using Microsoft.Extensions.Logging;

namespace LocalMcp.Core.Tests.Tunnels;

internal sealed class InMemoryTunnelSettings : ITunnelSettings
{
    public TunnelOptions Current { get; private set; } = new();

    public string? Problem { get; set; }

    public event EventHandler? Changed;

    public Task SaveAsync(TunnelOptions options, CancellationToken cancellationToken = default)
    {
        if (options.Check() is { Count: > 0 } errors)
        {
            throw new LocalMcpException(ErrorCode.Usage, string.Join(" ", errors));
        }

        Current = options;
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }
}

internal sealed class InMemoryTunnelSecrets : ITunnelSecrets
{
    private readonly ConcurrentDictionary<TunnelSecretKind, string> _values = new();

    public event EventHandler? Changed;

    public Task<bool> HasAsync(TunnelSecretKind kind, CancellationToken cancellationToken = default) => Task.FromResult(_values.ContainsKey(kind));

    public Task<string?> GetAsync(TunnelSecretKind kind, CancellationToken cancellationToken = default) =>
        Task.FromResult(_values.TryGetValue(kind, out var v) ? v : null);

    public Task SetAsync(TunnelSecretKind kind, string value, CancellationToken cancellationToken = default)
    {
        _values[kind] = value.Trim();
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task RemoveAsync(TunnelSecretKind kind, CancellationToken cancellationToken = default)
    {
        if (_values.TryRemove(kind, out _))
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return Task.CompletedTask;
    }
}

internal sealed class FakeListener : IRemoteListenerState
{
    public bool IsListening { get; private set; }

    public bool HasFailed { get; private set; }

    public event EventHandler? Changed;

    public void Set(bool listening, bool failed = false)
    {
        IsListening = listening;
        HasFailed = failed;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

internal sealed class FakeVerifier : IAuthenticodeVerifier
{
    public bool Trusted { get; set; } = true;

    public ConcurrentQueue<(string Path, string Signer)> Checked { get; } = new();

    public SignatureCheck Verify(string path, string expectedSigner)
    {
        Checked.Enqueue((path, expectedSigner));
        return Trusted ? SignatureCheck.Trusted(expectedSigner) : SignatureCheck.Refused($"{path} has no Authenticode signature. It was not started.");
    }
}

/// <summary>An agent the test drives: it writes lines and exits when told.</summary>
internal sealed class FakeAgent : IAgentProcess
{
    private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();
    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FakeAgent(AgentLaunch launch) => Launch = launch;

    public AgentLaunch Launch { get; }

    public ChannelReader<string> Lines => _lines.Reader;

    public Task<int> Exited => _exit.Task;

    public bool Killed { get; private set; }

    public void Write(string line) => _lines.Writer.TryWrite(line);

    public void Exit(int code = 1)
    {
        _lines.Writer.TryComplete();
        _exit.TrySetResult(code);
    }

    public void Kill()
    {
        Killed = true;
        Exit(-1);
    }

    public ValueTask DisposeAsync()
    {
        Kill();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Records every start; <see cref="OnStart"/> scripts what each agent says.</summary>
internal sealed class FakeLauncher : IAgentLauncher
{
    private readonly ConcurrentQueue<FakeAgent> _started = new();
    private readonly Channel<FakeAgent> _starts = Channel.CreateUnbounded<FakeAgent>();

    public Action<FakeAgent>? OnStart { get; set; }

    public IReadOnlyList<FakeAgent> Started => _started.ToArray();

    public IAgentProcess Start(AgentLaunch launch)
    {
        var agent = new FakeAgent(launch);
        _started.Enqueue(agent);
        OnStart?.Invoke(agent);
        _starts.Writer.TryWrite(agent);
        return agent;
    }

    public async Task<FakeAgent> NextStartAsync(TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        return await _starts.Reader.ReadAsync(cts.Token);
    }
}

/// <summary>Collects every log message, formatted, with its exception.</summary>
internal sealed class ListLogger<T> : ILogger<T>
{
    private readonly ConcurrentQueue<string> _lines = new();

    public IReadOnlyList<string> Lines => _lines.ToArray();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        _lines.Enqueue($"{logLevel}: {formatter(state, exception)} {exception}");
}

/// <summary>A fake HTTP server: each request goes to <see cref="Handle"/>; every request is recorded with its body.</summary>
internal sealed class FakeHttpHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> handle) : HttpMessageHandler
{
    public ConcurrentQueue<(HttpRequestMessage Request, string? Body)> Requests { get; } = new();

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Enqueue((request, body));
        return handle(request, body);
    }
}

internal static class Eventually
{
    public static async Task TrueAsync(Func<bool> condition, string? because = null, int timeoutMs = 10_000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                Assert.Fail(because ?? "The condition did not become true in time.");
            }

            await Task.Delay(10);
        }
    }
}
