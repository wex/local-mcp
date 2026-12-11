using LocalMcp.Core.Contracts;
using LocalMcp.Core.Python;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace LocalMcp.Server.Tests.Tools.Python;

/// <summary>
/// A <see cref="TestServer"/> with Python (WP 10D): <see cref="FakePythonRuntime"/> runs nothing,
/// but scripts are inspected by the real PEP 723 reader and allow-list
/// (<see cref="RealInspectRuntime"/>), and the settings are in memory, on by default.
/// </summary>
internal static class PythonToolServer
{
    public static async Task<(TestServer Server, FakePythonRuntime Runtime, InMemoryPythonSettings Settings)> StartAsync(
        bool enabled = true,
        PythonRuntimeState state = PythonRuntimeState.Ready,
        IReadOnlyList<string>? allowedPackages = null,
        Action<IServiceCollection>? configure = null)
    {
        var runtime = new FakePythonRuntime();
        runtime.Status = runtime.Status with { State = state };
        var settings = new InMemoryPythonSettings(new PythonSettings { Enabled = enabled, AllowedPackages = allowedPackages ?? [] });
        var server = await TestServer.StartAsync(configure: services =>
        {
            configure?.Invoke(services);
            services.AddSingleton<IPythonSettings>(settings);
            services.AddSingleton<IPythonRuntime>(new RealInspectRuntime(runtime, settings));
        });
        return (server, runtime, settings);
    }

    /// <summary>A pipe session the test ends itself: dispose the client, then the pipe, and the server ends the session.</summary>
    public static async Task<(McpClient Client, Stream Pipe)> ConnectEndableAsync(TestServer server, string label, CancellationToken ct)
    {
        var pipe = await server.ConnectPipeAsync(label, ct);
        var client = await McpClient.CreateAsync(
            new StreamClientTransport(serverInput: pipe, serverOutput: pipe, NullLoggerFactory.Instance),
            new McpClientOptions { ClientInfo = new Implementation { Name = "test-mcp-client", Version = "1.0" } },
            cancellationToken: ct);
        return (client, pipe);
    }

    /// <summary>A Python run's result as the fake returns it.</summary>
    public static PythonRunResult Result(System.Text.Json.Nodes.JsonNode? output = null, string console = "", int exitCode = 0, bool packagesInstalled = false) =>
        new(output, console, false, exitCode, "3.14.0", packagesInstalled, 7);
}

/// <summary><see cref="FakePythonRuntime"/> with the runtime's own <see cref="IPythonRuntime.Inspect"/> (PEP 723 block and allow-list).</summary>
internal sealed class RealInspectRuntime(FakePythonRuntime fake, IPythonSettings settings) : IPythonRuntime
{
    public PythonRuntimeStatus Status => fake.Status;

    public event EventHandler? StatusChanged
    {
        add => fake.StatusChanged += value;
        remove => fake.StatusChanged -= value;
    }

    public Task InstallAsync(CancellationToken cancellationToken) => fake.InstallAsync(cancellationToken);

    public Task RepairAsync(CancellationToken cancellationToken) => fake.RepairAsync(cancellationToken);

    public Task ClearCacheAsync(CancellationToken cancellationToken) => fake.ClearCacheAsync(cancellationToken);

    public PythonScriptInfo Inspect(string source)
    {
        var info = Pep723.Parse(source);
        Pep723.CheckAllowed(info, settings.Current.AllowedPackages);
        return info;
    }

    public Task<PythonRunResult> RunAsync(PythonRunRequest request, IScriptHost host, CancellationToken cancellationToken) =>
        fake.RunAsync(request, host, cancellationToken);
}
