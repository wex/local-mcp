using System.Diagnostics;
using System.Text;

namespace LocalMcp.Server.Tests.Tools.Python;

/// <summary>
/// A Python 3.10+ on this machine for the real-Python tests (<c>py -3</c>, then <c>python</c>,
/// then <c>python3</c> on PATH), or the reason there is none. The tests run the module with it
/// the way the runtime will: the run folder as working directory, the package on PYTHONPATH,
/// the pipe name and token in the environment, stdin closed.
/// </summary>
internal sealed class PythonInterpreter
{
    private static readonly Lazy<(PythonInterpreter? Found, string Reason)> Lookup = new(Find);

    private readonly string _fileName;
    private readonly string[] _prefix;

    private PythonInterpreter(string fileName, string[] prefix, string version)
    {
        _fileName = fileName;
        _prefix = prefix;
        Version = version;
    }

    public string Version { get; }

    /// <summary>The interpreter, or skips the test with the reason.</summary>
    public static PythonInterpreter Require()
    {
        var (found, reason) = Lookup.Value;
        Assert.SkipWhen(found is null, reason);
        return found!;
    }

    public sealed record Run(int ExitCode, string Stdout, string Stderr)
    {
        public override string ToString() => $"exit {ExitCode}\n--- stdout\n{Stdout}\n--- stderr\n{Stderr}";
    }

    /// <summary>Writes <paramref name="source"/> as main.py in <paramref name="runFolder"/> and runs it.</summary>
    public async Task<Run> RunAsync(string runFolder, string source, IReadOnlyDictionary<string, string?> environment, CancellationToken cancellationToken)
    {
        var script = Path.Combine(runFolder, "main.py");
        await File.WriteAllTextAsync(script, source, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken);
        var info = Start([.. _prefix, script]);
        info.WorkingDirectory = runFolder;
        info.Environment["PYTHONNOUSERSITE"] = "1";
        info.Environment["PYTHONUTF8"] = "1";
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        info.Environment.Remove("PYTHONHOME");
        info.Environment.Remove("PYTHONSTARTUP");
        foreach (var (name, value) in environment)
        {
            info.Environment[name] = value;
        }

        return await RunProcessAsync(info, TimeSpan.FromSeconds(120), cancellationToken);
    }

    private static (PythonInterpreter?, string) Find()
    {
        (string File, string[] Prefix)[] candidates = [("py", ["-3"]), ("python", []), ("python3", [])];
        var tried = new List<string>();
        foreach (var (file, prefix) in candidates)
        {
            try
            {
                var run = RunProcessAsync(
                    Start([.. prefix, "-c", "import sys; print(sys.version_info >= (3, 10), sys.version.split()[0])"], file),
                    TimeSpan.FromSeconds(30),
                    CancellationToken.None).GetAwaiter().GetResult();
                var words = run.Stdout.Trim().Split(' ');
                if (run.ExitCode == 0 && words is ["True", var version])
                {
                    return (new PythonInterpreter(file, prefix, version), string.Empty);
                }

                tried.Add($"{file}: {(words.Length == 2 ? $"Python {words[1]} is older than 3.10" : $"exit {run.ExitCode}")}");
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or TimeoutException)
            {
                tried.Add($"{file}: {e.Message}");
            }
        }

        return (null, $"No Python 3.10 or later found for the real-Python tests ({string.Join("; ", tried)}).");
    }

    private ProcessStartInfo Start(string[] arguments) => Start(arguments, _fileName);

    private static ProcessStartInfo Start(string[] arguments, string fileName)
    {
        var info = new ProcessStartInfo(fileName, arguments)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        info.Environment.Remove("LOCALMCP_PIPE");
        info.Environment.Remove("LOCALMCP_TOKEN");
        return info;
    }

    private static async Task<Run> RunProcessAsync(ProcessStartInfo info, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"{info.FileName} did not start.");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(wait.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{info.FileName} did not finish within {timeout.TotalSeconds} s.");
        }

        return new Run(process.ExitCode, await stdout, await stderr);
    }
}
