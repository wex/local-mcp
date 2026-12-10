using System.IO.Pipes;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Scripting.Ipc;
using LocalMcp.Scripting.Worker;

namespace LocalMcp.Scripting.Tests.Worker;

/// <summary>The worker's side of the protocol, run in-process over a pair of pipes, with the test playing the app.</summary>
public sealed class WorkerSessionTests
{
    private sealed class Harness : IAsyncDisposable
    {
        private readonly AnonymousPipeServerStream _toWorker = new(PipeDirection.Out);
        private readonly AnonymousPipeServerStream _fromWorker = new(PipeDirection.In);
        private readonly AnonymousPipeClientStream _workerIn;
        private readonly AnonymousPipeClientStream _workerOut;

        public Harness(Func<string, IScriptEngine?> engines)
        {
            _workerIn = new AnonymousPipeClientStream(PipeDirection.In, _toWorker.ClientSafePipeHandle);
            _workerOut = new AnonymousPipeClientStream(PipeDirection.Out, _fromWorker.ClientSafePipeHandle);
            App = new IpcChannel(_fromWorker, _toWorker, IpcProtocol.MaxWorkerFrameBytes);
            var session = new WorkerSession(_workerIn, _workerOut, engines);
            Worker = Task.Run(() =>
            {
                try
                {
                    return session.Run();
                }
                finally
                {
                    _workerOut.Dispose();
                }
            });
        }

        public IpcChannel App { get; }

        public Task<int> Worker { get; }

        public void CloseAppSide() => _toWorker.Dispose();

        public async ValueTask DisposeAsync()
        {
            _toWorker.Dispose();
            await Worker.WaitAsync(TimeSpan.FromSeconds(10));
            _fromWorker.Dispose();
            _workerIn.Dispose();
        }
    }

    private static JsonObject RunMessage(string engine, string source, JsonObject? limits = null)
    {
        var run = IpcMessage.Create(IpcProtocol.Run);
        run["engine"] = engine;
        run["source"] = source;
        run["args"] = new JsonArray("a");
        run["limits"] = limits ?? IpcValues.EncodeLimits(ScriptLimits.Default);
        return run;
    }

    [Fact]
    public async Task Hello_run_and_done()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var h = new Harness(WorkerEngines.Create);

        Assert.Equal(IpcProtocol.Hello, IpcMessage.TypeOf((await h.App.ReadAsync(ct))!));
        await h.App.WriteAsync(RunMessage(WorkerEngines.Probe, """[{"op":"echo"},{"op":"log","text":"hi"}]"""), ct);

        var done = (await h.App.ReadAsync(ct))!;
        Assert.Equal("""{"v":2,"type":"done","output":[{"args":["a"]}],"console":"hi\n","console_truncated":false}""", done.ToJsonString());
        Assert.Equal(WorkerSession.ExitCompleted, await h.Worker);
    }

    [Fact]
    public async Task A_host_call_waits_for_its_reply_and_an_error_reply_reaches_the_engine()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var h = new Harness(WorkerEngines.Create);
        await h.App.ReadAsync(ct);
        await h.App.WriteAsync(RunMessage(WorkerEngines.Probe, """[{"op":"tables","profile":"p","catch":true}]"""), ct);

        var call = (await h.App.ReadAsync(ct))!;
        Assert.Equal("""{"v":2,"type":"call","method":"tables","profile":"p","schema":null,"id":1}""", call.ToJsonString());
        await h.App.WriteAsync(HostCallDispatcher.Error(1, ErrorCode.UnknownProfile, "no p"), ct);

        var done = (await h.App.ReadAsync(ct))!;
        Assert.Equal("""[{"error":{"code":"UNKNOWN_PROFILE","message":"no p"}}]""", done["output"]!.ToJsonString());
    }

    [Fact]
    public async Task A_reply_for_another_call_ends_the_worker_without_a_result()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var h = new Harness(WorkerEngines.Create);
        await h.App.ReadAsync(ct);
        await h.App.WriteAsync(RunMessage(WorkerEngines.Probe, """[{"op":"tables","profile":"p"}]"""), ct);
        await h.App.ReadAsync(ct);

        await h.App.WriteAsync(HostCallDispatcher.Result(9, new JsonArray()), ct);

        Assert.Equal(WorkerSession.ExitProtocolError, await h.Worker);
        Assert.Null(await h.App.ReadAsync(ct));
    }

    [Fact]
    public async Task A_bad_run_message_is_reported_as_INTERNAL()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var h = new Harness(WorkerEngines.Create);
        await h.App.ReadAsync(ct);
        var limits = IpcValues.EncodeLimits(ScriptLimits.Default);
        limits["timeout_ms"] = -1;

        await h.App.WriteAsync(RunMessage(WorkerEngines.Probe, "[]", limits), ct);

        var failed = (await h.App.ReadAsync(ct))!;
        Assert.Equal(IpcProtocol.Failed, IpcMessage.TypeOf(failed));
        Assert.Equal("INTERNAL", (string?)failed["code"]);
        Assert.Equal(WorkerSession.ExitProtocolError, await h.Worker);
    }

    [Fact]
    public async Task The_worker_exits_quietly_when_the_app_goes_away()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var h = new Harness(WorkerEngines.Create);
        await h.App.ReadAsync(ct);

        h.CloseAppSide();

        Assert.Equal(WorkerSession.ExitAppGone, await h.Worker.WaitAsync(TimeSpan.FromSeconds(10), ct));
    }

    [Fact]
    public async Task Output_and_console_caps_are_enforced_in_the_worker_too()
    {
        var ct = TestContext.Current.CancellationToken;
        var engine = new FixedEngine(new ScriptResult(JsonValue.Create(new string('x', 100)), "0123456789", false, 1));
        await using var h = new Harness(_ => engine);
        await h.App.ReadAsync(ct);
        var limits = IpcValues.EncodeLimits(ScriptLimits.Default with { MaxOutputBytes = 50 });

        await h.App.WriteAsync(RunMessage("any", "", limits), ct);

        var failed = (await h.App.ReadAsync(ct))!;
        Assert.Equal("LIMIT_EXCEEDED", (string?)failed["code"]);
        Assert.Equal("0123456789", (string?)failed["console"]); // the run's console still reaches the agent
        Assert.False((bool)failed["console_truncated"]!);
    }

    [Fact]
    public async Task A_failure_carries_its_console_capped_and_one_without_console_carries_none()
    {
        var ct = TestContext.Current.CancellationToken;
        var withConsole = new LocalMcpException(ErrorCode.ScriptError, "Error: boom") { Details = new JsonObject { ["console"] = "0123456789", ["console_truncated"] = false } };
        await using (var h = new Harness(_ => new FailingEngine(withConsole)))
        {
            await h.App.ReadAsync(ct);
            await h.App.WriteAsync(RunMessage("any", "", IpcValues.EncodeLimits(ScriptLimits.Default with { MaxConsoleBytes = 4 })), ct);

            var failed = (await h.App.ReadAsync(ct))!;
            Assert.Equal("""{"v":2,"type":"failed","code":"SCRIPT_ERROR","message":"Error: boom","console":"0123","console_truncated":true}""", failed.ToJsonString());
            Assert.Equal(WorkerSession.ExitCompleted, await h.Worker);
        }

        await using (var h = new Harness(_ => new FailingEngine(new LocalMcpException(ErrorCode.Timeout, "too slow"))))
        {
            await h.App.ReadAsync(ct);
            await h.App.WriteAsync(RunMessage("any", ""), ct);

            var failed = (await h.App.ReadAsync(ct))!;
            Assert.Equal("""{"v":2,"type":"failed","code":"TIMEOUT","message":"too slow"}""", failed.ToJsonString());
        }
    }

    private sealed class FixedEngine(ScriptResult result) : IScriptEngine
    {
        public Task<ScriptResult> RunAsync(ScriptRequest request, IScriptHost host, CancellationToken cancellationToken) => Task.FromResult(result);
    }

    private sealed class FailingEngine(LocalMcpException error) : IScriptEngine
    {
        public Task<ScriptResult> RunAsync(ScriptRequest request, IScriptHost host, CancellationToken cancellationToken) => Task.FromException<ScriptResult>(error);
    }
}
