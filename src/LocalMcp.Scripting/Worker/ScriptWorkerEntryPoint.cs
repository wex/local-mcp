namespace LocalMcp.Scripting.Worker;

/// <summary>
/// Entry point of <c>LocalMcp.ScriptWorker.exe</c>. The app starts it with a pipe as standard
/// input and output (<see cref="Ipc.IpcProtocol"/>) and a diagnostics pipe as standard error.
/// </summary>
public static class ScriptWorkerEntryPoint
{
    public static int Run()
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected)
        {
            Console.Error.WriteLine("local-mcp script worker: started by the local-mcp app only.");
            return 1;
        }

        var input = Console.OpenStandardInput();
        var output = Console.OpenStandardOutput();

        // The protocol owns standard output: nothing else in the process may write to it.
        Console.SetOut(TextWriter.Null);
        Console.SetIn(TextReader.Null);

        return new WorkerSession(input, output, WorkerEngines.Create).Run();
    }
}
