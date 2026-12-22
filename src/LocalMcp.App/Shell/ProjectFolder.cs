using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalMcp.App.Shell;

/// <summary>Who holds a project's lock file: a Windows account on a computer.</summary>
/// <param name="Computer">The computer's name.</param>
/// <param name="User">The account, as <c>DOMAIN\name</c>.</param>
public sealed record ProjectLockOwner(
    [property: JsonPropertyName("computer")] string Computer,
    [property: JsonPropertyName("user")] string User)
{
    /// <summary>When the lock was taken (UTC). For a person who opens the file; the app does not use it.</summary>
    [JsonPropertyName("since")]
    public DateTimeOffset? Since { get; init; }

    /// <summary>The current account on this computer.</summary>
    public static ProjectLockOwner Current() => new(Environment.MachineName, Environment.UserDomainName + "\\" + Environment.UserName);
}

/// <summary>The answer of <see cref="IProjectFolder.TryLock"/>.</summary>
/// <param name="Lock">The lock, held until it is disposed; null when someone else holds it.</param>
/// <param name="HeldBy">Without a lock: who holds it, or null when the file did not say.</param>
public sealed record ProjectLockAttempt(IDisposable? Lock, ProjectLockOwner? HeldBy);

/// <summary>
/// What the start-up check of a portable project (<see cref="ProjectStartupStep"/>) asks of the
/// file system. The real one is <see cref="ProjectFolder"/>; tests substitute read-only folders
/// and locks held by another computer.
/// </summary>
public interface IProjectFolder
{
    /// <summary>
    /// Creates and deletes a file in <paramref name="projectDirectory"/>. Throws
    /// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when it cannot.
    /// </summary>
    void ProbeWritable(string projectDirectory);

    /// <summary>
    /// Takes the lock file for <paramref name="owner"/>. While the lock is held, nobody else can
    /// take it, on this computer or through a network share, and everybody can read who holds
    /// it. Throws <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when the
    /// file cannot be written for another reason than being held.
    /// </summary>
    ProjectLockAttempt TryLock(string lockFile, ProjectLockOwner owner);
}

/// <summary>The real <see cref="IProjectFolder"/>.</summary>
/// <remarks>
/// The lock is an open handle, not the file's existence: the file is opened for writing with
/// read sharing only, so a second open for writing fails with a sharing violation. An SMB server
/// enforces the same share modes between computers, and the handle closes with the process
/// however it ends, so a crash leaves no stale lock (only the file, which the next start
/// overwrites). Delete sharing is deliberately not given: a deleted lock file would let a
/// second process create a new one beside the open handle.
/// </remarks>
public sealed class ProjectFolder : IProjectFolder
{
    /// <summary>A lock file is a few lines of JSON; more than this is not read.</summary>
    private const int MaxLockFileBytes = 4096;

    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly TimeProvider _time;

    public ProjectFolder(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    public void ProbeWritable(string projectDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectDirectory);
        var probe = Path.Combine(projectDirectory, $".write-test-{Guid.NewGuid():N}.tmp");
        using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.WriteByte(0);
        }

        File.Delete(probe);
    }

    public ProjectLockAttempt TryLock(string lockFile, ProjectLockOwner owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lockFile);
        ArgumentNullException.ThrowIfNull(owner);

        FileStream stream;
        try
        {
            stream = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        }
        catch (IOException ex) when (ex.HResult is SharingViolation or LockViolation)
        {
            return new ProjectLockAttempt(null, ReadOwner(lockFile));
        }

        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(owner with { Since = _time.GetUtcNow() }, JsonOptions);
            stream.Write(bytes);
            stream.SetLength(bytes.Length);
            stream.Flush(flushToDisk: true);
        }
        catch
        {
            stream.Dispose();
            throw;
        }

        return new ProjectLockAttempt(new HeldLock(stream, lockFile), null);
    }

    /// <summary>
    /// Who the lock file names, or null when it cannot be read or names nobody. The holder may be
    /// between opening the file and writing its name, so an unreadable file is read again a few
    /// times before giving up.
    /// </summary>
    public static ProjectLockOwner? ReadOwner(string lockFile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lockFile);
        for (var attempt = 0; ; attempt++)
        {
            if (TryReadOwner(lockFile) is { } owner)
            {
                return owner;
            }

            if (attempt == 3)
            {
                return null;
            }

            Thread.Sleep(50);
        }
    }

    private static ProjectLockOwner? TryReadOwner(string lockFile)
    {
        try
        {
            // The holder has the file open for writing, so its write access must be shared.
            using var stream = new FileStream(lockFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[MaxLockFileBytes];
            var length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            var owner = JsonSerializer.Deserialize<ProjectLockOwner>(Encoding.UTF8.GetString(buffer, 0, length));
            return owner is { Computer.Length: > 0, User.Length: > 0 } ? owner : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private sealed class HeldLock(FileStream stream, string path) : IDisposable
    {
        private FileStream? _stream = stream;

        public void Dispose()
        {
            var held = Interlocked.Exchange(ref _stream, null);
            if (held is null)
            {
                return;
            }

            held.Dispose();
            try
            {
                // So that a folder zipped after the app closed does not carry the names. If
                // someone took the lock in between, their open handle makes this fail, as it should.
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
