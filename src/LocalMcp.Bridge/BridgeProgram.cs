using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Bridge;

/// <summary>
/// The stdio bridge an MCP client launches (SPEC 4.1). It connects to the desktop app's named
/// pipe, starting the app when the pipe does not exist, sends the handshake line with the
/// client label, and then copies stdin to the pipe and the pipe to stdout until either side
/// closes. It carries no tools, profiles or secrets. Nothing but MCP traffic is written to
/// stdout; diagnostics go to stderr.
/// </summary>
/// <remarks>
/// <para>Usage: <c>local-mcp-bridge --client &lt;label&gt;</c> (also <c>--client=&lt;label&gt;</c>).</para>
/// <para>Environment overrides, used by tests so they never start the real app:</para>
/// <list type="bullet">
/// <item><c>LOCALMCP_PIPE</c>: pipe name instead of <see cref="WellKnownNames.PipeNameForCurrentUser"/>.</item>
/// <item><c>LOCALMCP_APP</c>: full path of the app executable to start when the pipe is missing.
/// When it is set, no other location is tried.</item>
/// </list>
/// <para>Without <c>LOCALMCP_APP</c> the app (<see cref="WellKnownNames.AppExecutable"/>) is looked
/// for, in order: next to the bridge; in the bridge's parent directory (installed layout
/// <c>&lt;install&gt;\LocalMcp.exe</c> with <c>&lt;install&gt;\bridge\local-mcp-bridge.exe</c>); and in the
/// repository build layout (<c>src\LocalMcp.Bridge\bin\&lt;cfg&gt;\&lt;tfm&gt;\</c> next to
/// <c>src\LocalMcp.App\bin\&lt;cfg&gt;\&lt;tfm&gt;-windows\</c>).</para>
/// <para>Exit codes: 0 when either side closed the connection; 2 when the app refused the
/// handshake; 3 when the app could not be reached or started; 4 on an I/O failure after
/// connecting.</para>
/// </remarks>
internal static class BridgeProgram
{
    public const string PipeEnvironmentVariable = "LOCALMCP_PIPE";
    public const string AppEnvironmentVariable = "LOCALMCP_APP";

    public const int ExitOk = 0;
    public const int ExitRefused = 2;
    public const int ExitUnreachable = 3;
    public const int ExitIoError = 4;

    /// <summary>How long to wait for an existing app's pipe before trying to start the app.</summary>
    private static readonly TimeSpan FirstConnectTimeout = TimeSpan.FromSeconds(1);

    /// <summary>How long to wait for the pipe after starting the app.</summary>
    private static readonly TimeSpan StartedAppConnectTimeout = TimeSpan.FromSeconds(15);

    private const int CopyBufferSize = 64 * 1024;

    public static async Task<int> RunAsync(string[] args)
    {
        var label = ParseClientLabel(args);
        var pipeName = Environment.GetEnvironmentVariable(PipeEnvironmentVariable) is { Length: > 0 } p
            ? p
            : WellKnownNames.PipeNameForCurrentUser();

        var pipe = await ConnectOrStartAppAsync(pipeName).ConfigureAwait(false);
        if (pipe is null)
        {
            return ExitUnreachable;
        }

        await using (pipe.ConfigureAwait(false))
        {
            try
            {
                var refusal = await HandshakeAsync(pipe, label).ConfigureAwait(false);
                if (refusal is not null)
                {
                    await Console.Error.WriteLineAsync($"local-mcp bridge: the local-mcp app refused the connection: {refusal}").ConfigureAwait(false);
                    return ExitRefused;
                }

                return await PumpAsync(pipe).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                await Console.Error.WriteLineAsync($"local-mcp bridge: connection to the local-mcp app failed: {ex.Message}").ConfigureAwait(false);
                return ExitIoError;
            }
        }
    }

    internal static string? ParseClientLabel(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == WellKnownNames.ClientArgument && i + 1 < args.Length)
            {
                return args[i + 1];
            }

            if (arg.StartsWith(WellKnownNames.ClientArgument + "=", StringComparison.Ordinal))
            {
                return arg[(WellKnownNames.ClientArgument.Length + 1)..];
            }
        }

        return null;
    }

    private static async Task<NamedPipeClientStream?> ConnectOrStartAppAsync(string pipeName)
    {
        var pipe = await TryConnectAsync(pipeName, FirstConnectTimeout).ConfigureAwait(false);
        if (pipe is not null)
        {
            return pipe;
        }

        var app = FindApp();
        if (app is null)
        {
            await Console.Error.WriteLineAsync(
                $"local-mcp bridge: the local-mcp app is not running and {WellKnownNames.AppExecutable} was not found. Start the app and try again.").ConfigureAwait(false);
            return null;
        }

        try
        {
            // Shell execute: the app must not inherit this process's stdin/stdout, which belong
            // to the MCP client.
            // StartMinimizedArgument: an agent connecting must not pop up the window.
            using var process = Process.Start(new ProcessStartInfo(app, WellKnownNames.StartMinimizedArgument)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(app) ?? string.Empty,
            });
        }
#pragma warning disable CA1031 // Any failure to start the app is reported the same way.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            await Console.Error.WriteLineAsync($"local-mcp bridge: could not start the local-mcp app ({app}): {ex.Message}").ConfigureAwait(false);
            return null;
        }

        pipe = await TryConnectAsync(pipeName, StartedAppConnectTimeout).ConfigureAwait(false);
        if (pipe is null)
        {
            await Console.Error.WriteLineAsync(
                $"local-mcp bridge: started the local-mcp app ({app}) but it did not accept connections within {StartedAppConnectTimeout.TotalSeconds:0} seconds.").ConfigureAwait(false);
        }

        return pipe;
    }

    private static async Task<NamedPipeClientStream?> TryConnectAsync(string pipeName, TimeSpan timeout)
    {
        // CurrentUserOnly also checks that the pipe's server runs as the current user.
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(timeout, CancellationToken.None).ConfigureAwait(false);
            return pipe;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }

    internal static string? FindApp()
    {
        if (Environment.GetEnvironmentVariable(AppEnvironmentVariable) is { Length: > 0 } configured)
        {
            return File.Exists(configured) ? Path.GetFullPath(configured) : null;
        }

        return CandidateAppPaths(AppContext.BaseDirectory).FirstOrDefault(File.Exists);
    }

    internal static IEnumerable<string> CandidateAppPaths(string bridgeDirectory)
    {
        var dir = new DirectoryInfo(bridgeDirectory);
        yield return Path.Combine(dir.FullName, WellKnownNames.AppExecutable);

        if (dir.Parent is { } parent)
        {
            yield return Path.Combine(parent.FullName, WellKnownNames.AppExecutable);
        }

        // Repository build layout: src/LocalMcp.Bridge/bin/<cfg>/<tfm>/ -> src/LocalMcp.App/bin/<cfg>/<tfm>-windows/
        var tfm = dir.Name;
        var configuration = dir.Parent?.Name;
        var src = dir.Parent?.Parent?.Parent?.Parent;
        if (configuration is not null && src is not null)
        {
            yield return Path.Combine(src.FullName, "LocalMcp.App", "bin", configuration, tfm + "-windows", WellKnownNames.AppExecutable);
        }
    }

    /// <summary>Sends the hello line; returns null on <c>OK</c>, otherwise the reason for the refusal.</summary>
    private static async Task<string?> HandshakeAsync(Stream pipe, string? label)
    {
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(BridgeHandshake.FormatHello(label))).ConfigureAwait(false);
        await pipe.FlushAsync().ConfigureAwait(false);

        var reply = await ReadLineAsync(pipe).ConfigureAwait(false);
        if (reply == BridgeHandshake.Ok)
        {
            return null;
        }

        if (reply is null)
        {
            return "it closed the connection without answering.";
        }

        return reply.StartsWith(BridgeHandshake.ErrorPrefix + " ", StringComparison.Ordinal)
            ? reply[(BridgeHandshake.ErrorPrefix.Length + 1)..]
            : $"unexpected answer '{reply}'.";
    }

    /// <summary>Reads one '\n'-terminated line byte by byte so no MCP traffic after it is consumed.</summary>
    private static async Task<string?> ReadLineAsync(Stream stream)
    {
        var buffer = new byte[BridgeHandshake.MaxLineBytes];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length, 1)).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            if (buffer[length] == (byte)'\n')
            {
                return Encoding.UTF8.GetString(buffer, 0, length).TrimEnd('\r');
            }

            length++;
        }

        return Encoding.UTF8.GetString(buffer, 0, length);
    }

    /// <summary>Copies stdin to the pipe and the pipe to stdout until either side closes.</summary>
    private static async Task<int> PumpAsync(Stream pipe)
    {
        var stdin = Console.OpenStandardInput();
        var stdout = Console.OpenStandardOutput();

        var toApp = CopyAsync(stdin, pipe);
        var fromApp = CopyAsync(pipe, stdout);

        // Either side closing ends the bridge. A read still blocked on stdin does not keep the
        // process alive once Main returns.
        var first = await Task.WhenAny(toApp, fromApp).ConfigureAwait(false);
        if (first == fromApp)
        {
            await stdout.FlushAsync().ConfigureAwait(false);
        }

        await first.ConfigureAwait(false); // surfaces an IOException from the side that failed
        return ExitOk;
    }

    private static async Task CopyAsync(Stream source, Stream destination)
    {
        var buffer = new byte[CopyBufferSize];
        while (true)
        {
            var read = await source.ReadAsync(buffer).ConfigureAwait(false);
            if (read == 0)
            {
                return;
            }

            await destination.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
            await destination.FlushAsync().ConfigureAwait(false);
        }
    }
}
