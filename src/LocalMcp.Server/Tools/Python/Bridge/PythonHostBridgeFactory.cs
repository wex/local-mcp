using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Transport;
using Microsoft.Extensions.Logging;

namespace LocalMcp.Server.Tools.Python.Bridge;

/// <summary>
/// Starts a <see cref="PythonHostBridge"/> for one run (PLAN 7h, WP 10B): writes the
/// <c>localmcp</c> package into <c>&lt;run folder&gt;\.localmcp</c> (<see cref="IPythonHostBridge.ModuleDirectory"/>),
/// and creates a pipe named <c>local-mcp-py-&lt;guid&gt;</c> with one instance, owned by and open
/// to the current user only (NETWORK denied, as the app's own pipe), and a 32-byte random token.
/// </summary>
/// <remarks>
/// The token passed to <see cref="StartAsync"/> covers starting only; the bridge then lives
/// until it is disposed, which the runtime does when the run ends, and which also cancels a
/// host call still in progress.
/// </remarks>
internal sealed class PythonHostBridgeFactory : IPythonHostBridgeFactory
{
    /// <summary>The folder inside the run folder that holds the package.</summary>
    public const string ModuleFolderName = ".localmcp";

    public const string PipeNamePrefix = "local-mcp-py-";

    private readonly ScriptLimits _limits;
    private readonly TimeProvider _time;
    private readonly ILogger<PythonHostBridge> _logger;

    public PythonHostBridgeFactory(ScriptLimits limits, TimeProvider time, ILogger<PythonHostBridge> logger)
    {
        _limits = limits;
        _time = time;
        _logger = logger;
    }

    /// <summary>How long a connected client has to send the token.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public async Task<IPythonHostBridge> StartAsync(IScriptHost host, string runFolder, IReadOnlyList<JsonNode?> args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentException.ThrowIfNullOrWhiteSpace(runFolder);
        ArgumentNullException.ThrowIfNull(args);
        if (!OperatingSystem.IsWindows())
        {
            throw new LocalMcpException(ErrorCode.Usage, "Python scripts run only on Windows.");
        }

        var folder = Path.GetFullPath(runFolder);
        if (!Directory.Exists(folder))
        {
            throw new ArgumentException("The run folder does not exist.", nameof(runFolder));
        }

        var moduleDirectory = Path.Combine(folder, ModuleFolderName);
        await PythonModule.WriteAsync(moduleDirectory, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var pipeName = PipeNamePrefix + Guid.NewGuid().ToString("N");
        var token = RandomNumberGenerator.GetHexString(64, lowercase: true);
        var pipe = NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
            inBufferSize: 0,
            outBufferSize: 0,
            PipeAccess.ForCurrentUser());

        var bridge = new PythonHostBridge(
            pipe,
            pipeName,
            token,
            moduleDirectory,
            args,
            new BridgeDispatcher(host, folder, _limits),
            HandshakeTimeout,
            _time,
            _logger);
        bridge.Start();
        return bridge;
    }
}
