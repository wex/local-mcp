using System.Buffers;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalMcp.App.Localization;
using LocalMcp.Core.Runtime;

namespace LocalMcp.App.Shell;

/// <summary>
/// Which copy of the app a process is (PLAN 7j): the folder of a portable copy and the name of
/// its project, or neither for an installed copy. The first instance publishes it, so that a
/// later launch from another copy can say what is running instead of silently bringing a
/// different project's window forward.
/// </summary>
/// <param name="PortableRoot">The folder that holds <c>current\</c> and <c>project\</c>; null for an installed copy.</param>
/// <param name="ProjectName">The project's name; null for an installed copy and before the project has been opened.</param>
public sealed record InstanceIdentity(
    [property: JsonPropertyName("root")] string? PortableRoot,
    [property: JsonPropertyName("project")] string? ProjectName)
{
    [JsonIgnore]
    public bool IsPortable => PortableRoot is not null;

    public static InstanceIdentity Of(AppPaths paths, string? projectName = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return new InstanceIdentity(paths.PortableRoot, paths.IsPortable ? projectName : null);
    }

    /// <summary>Two installed copies are one copy (as before portable projects); two portable ones when their folders are the same.</summary>
    public bool IsSameCopyAs(InstanceIdentity other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (PortableRoot is null || other.PortableRoot is null)
        {
            return PortableRoot is null && other.PortableRoot is null;
        }

        return string.Equals(Normalize(PortableRoot), Normalize(other.PortableRoot), StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string root) =>
        Path.TrimEndingDirectorySeparator(root.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar));
}

/// <summary>What a launch does when another instance of the user is already running.</summary>
/// <param name="Message">
/// Null: ask the running instance to show its window, as a second launch always did. Otherwise
/// the running instance is not touched and the user is told this.
/// </param>
public sealed record SecondLaunchDecision(string? Message)
{
    public bool ActivatesRunningInstance => Message is null;
}

/// <summary>The decision of a second launch (SPEC 4.2, PLAN 7j).</summary>
public static class SecondLaunch
{
    /// <param name="role">What <see cref="SingleInstance"/> found; not <see cref="InstanceRole.Primary"/>.</param>
    /// <param name="own">This process.</param>
    /// <param name="running">
    /// What the running instance published, or null when it published nothing: a version from
    /// before portable projects, or one that cannot be reached.
    /// </param>
    public static SecondLaunchDecision Decide(InstanceRole role, InstanceIdentity own, InstanceIdentity? running)
    {
        ArgumentNullException.ThrowIfNull(own);
        if (role == InstanceRole.Primary)
        {
            throw new ArgumentException("The primary instance is not a second launch.", nameof(role));
        }

        // An instance that says nothing is an installed copy as far as anyone can tell: versions
        // before portable projects kept their data in the user's profile wherever they ran from.
        var sameCopy = running is null ? !own.IsPortable : own.IsSameCopyAs(running);
        if (sameCopy)
        {
            return new SecondLaunchDecision(role == InstanceRole.OtherSession ? SingleInstance.OtherSessionMessage : null);
        }

        var what = running switch
        {
            { PortableRoot: { } root, ProjectName: { } name } => T.Format("Shell.OtherCopyProject", name, root),
            { PortableRoot: { } root } => T.Format("Shell.OtherCopyFolder", root),
            not null => T.Get("Shell.OtherCopyInstalled"),
            null => T.Get("Shell.OtherCopyUnknown"),
        };
        var how = T.Get(role == InstanceRole.OtherSession ? "Shell.OtherCopyExitOtherSession" : "Shell.OtherCopyExit");
        return new SecondLaunchDecision(what + Environment.NewLine + Environment.NewLine + how);
    }
}

/// <summary>
/// Carries the <see cref="InstanceIdentity"/> of the running instance to later launches through
/// a named pipe of the current user.
/// </summary>
/// <remarks>
/// A pipe rather than shared memory: a file mapping every Windows session can see needs
/// <c>SeCreateGlobalPrivilege</c>, and a pipe is visible to every session of the computer as it
/// is. <see cref="PipeOptions.CurrentUserOnly"/> gives the pipe a DACL that admits only the
/// current user, and makes the reader refuse a pipe someone else owns, like the kernel objects
/// of <see cref="SingleInstance"/>. The exchange is one line of JSON from the publisher; the
/// reader closes first, so nothing is lost in the pipe's buffer.
/// </remarks>
public static class InstanceIdentityPipe
{
    /// <summary>How long a launch waits for the running instance's answer.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(2);

    private const int MaxBytes = 16 * 1024;
    private const byte EndOfMessage = (byte)'\n';

    private static readonly TimeSpan ReaderCloseTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(200);

    /// <summary>The pipe's name for the base name of <see cref="SingleInstance"/>.</summary>
    public static string PipeName(string name) => $"{name}.instance";

    /// <summary>
    /// Starts answering later launches with what <paramref name="identity"/> returns at that
    /// moment (the project's name can change). Dispose to stop.
    /// </summary>
    /// <param name="name">The base name <see cref="SingleInstance"/> was created with.</param>
    /// <param name="identity">Called on a thread-pool thread for each launch that asks.</param>
    public static IDisposable Publish(string name, Func<InstanceIdentity> identity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(identity);
        return new Publisher(PipeName(name), identity);
    }

    /// <summary>
    /// What the running instance publishes, or null when nothing answers within
    /// <paramref name="timeout"/>, the pipe belongs to someone else, or the answer is not an identity.
    /// </summary>
    public static async Task<InstanceIdentity?> TryReadAsync(string name, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            var client = new NamedPipeClientStream(".", PipeName(name), PipeDirection.In, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await using (client.ConfigureAwait(false))
            {
                await client.ConnectAsync(deadline.Token).ConfigureAwait(false);
                var buffer = ArrayPool<byte>.Shared.Rent(MaxBytes);
                try
                {
                    var length = 0;
                    while (length < MaxBytes)
                    {
                        var read = await client.ReadAsync(buffer.AsMemory(length, MaxBytes - length), deadline.Token).ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }

                        var end = Array.IndexOf(buffer, EndOfMessage, length, read);
                        length += read;
                        if (end >= 0)
                        {
                            length = end;
                            break;
                        }
                    }

                    return JsonSerializer.Deserialize<InstanceIdentity>(buffer.AsSpan(0, length));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private sealed class Publisher : IDisposable
    {
        private readonly string _pipeName;
        private readonly Func<InstanceIdentity> _identity;
        private readonly CancellationTokenSource _stop = new();

        public Publisher(string pipeName, Func<InstanceIdentity> identity)
        {
            _pipeName = pipeName;
            _identity = identity;
            _ = Task.Run(() => ServeAsync(_stop.Token));
        }

        public void Dispose()
        {
            if (!_stop.IsCancellationRequested)
            {
                _stop.Cancel();
            }
        }

        private async Task ServeAsync(CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                NamedPipeServerStream server;
                try
                {
                    server = new NamedPipeServerStream(
                        _pipeName,
                        PipeDirection.InOut,
                        maxNumberOfServerInstances: 1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                }
                catch (UnauthorizedAccessException)
                {
                    // The name belongs to someone else: this instance cannot publish. Later
                    // launches then see an instance that says nothing.
                    return;
                }
                catch (IOException)
                {
                    // The previous instance of the user is still letting go of the pipe.
                    try
                    {
                        await Task.Delay(RetryDelay, stop).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    continue;
                }

                try
                {
                    await using (server.ConfigureAwait(false))
                    {
                        await server.WaitForConnectionAsync(stop).ConfigureAwait(false);
                        await AnswerAsync(server, stop).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException)
                {
                    // The reader went away, or never closed its end: serve the next one.
                }
            }
        }

        private async Task AnswerAsync(NamedPipeServerStream server, CancellationToken stop)
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(_identity());
            var message = new byte[json.Length + 1];
            json.CopyTo(message, 0);
            message[^1] = EndOfMessage;
            await server.WriteAsync(message, stop).ConfigureAwait(false);

            // Wait for the reader to close its end, so the answer is not dropped with the pipe.
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(stop);
            patience.CancelAfter(ReaderCloseTimeout);
            var rest = new byte[1];
            while (await server.ReadAsync(rest, patience.Token).ConfigureAwait(false) > 0)
            {
            }
        }
    }
}
