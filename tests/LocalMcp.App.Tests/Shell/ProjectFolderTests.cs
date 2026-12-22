using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using LocalMcp.App.Shell;

namespace LocalMcp.App.Tests.Shell;

/// <summary>The writable check and the lock file of a portable project on the real file system (PLAN 7j).</summary>
public sealed class ProjectFolderTests : IDisposable
{
    private static readonly ProjectLockOwner Here = new("PC-HERE", @"CORP\anna");
    private static readonly ProjectLockOwner There = new("PC-THERE", @"CORP\ben");

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "local-mcp-tests", Guid.NewGuid().ToString("N"));
    private readonly ProjectFolder _folder = new();

    public ProjectFolderTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string LockFile => Path.Combine(_directory, "project.lock");

    [Fact]
    public void A_writable_folder_passes_and_nothing_is_left_in_it()
    {
        _folder.ProbeWritable(_directory);

        Assert.Empty(Directory.EnumerateFileSystemEntries(_directory));
    }

    [Fact]
    public void A_folder_that_refuses_new_files_fails_the_check()
    {
        // What a folder under Program Files, or a share mounted read-only, does to a normal user.
        var info = new DirectoryInfo(_directory);
        using var identity = WindowsIdentity.GetCurrent();
        var deny = new FileSystemAccessRule(identity.User!, FileSystemRights.CreateFiles, AccessControlType.Deny);
        var security = info.GetAccessControl();
        security.AddAccessRule(deny);
        info.SetAccessControl(security);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => _folder.ProbeWritable(_directory));
        }
        finally
        {
            security.RemoveAccessRule(deny);
            info.SetAccessControl(security);
        }
    }

    [Fact]
    public void A_missing_folder_fails_the_check()
    {
        Assert.ThrowsAny<IOException>(() => _folder.ProbeWritable(Path.Combine(_directory, "gone")));
    }

    [Fact]
    public void The_lock_names_its_holder_in_text_others_can_read_while_it_is_held()
    {
        var time = new FixedTime(new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero));
        var attempt = new ProjectFolder(time).TryLock(LockFile, Here);
        using (attempt.Lock)
        {
            Assert.NotNull(attempt.Lock);
            Assert.Null(attempt.HeldBy);

            // As another program (or a person with Notepad) reads it: without asking for write access.
            var text = ReadAsOthersDo();
            Assert.Contains("PC-HERE", text, StringComparison.Ordinal);
            Assert.Contains("anna", text, StringComparison.Ordinal);
            Assert.Contains("2026-12-22T10:00:00", text, StringComparison.Ordinal);

            Assert.Equal(Here, ProjectFolder.ReadOwner(LockFile)! with { Since = null });
        }
    }

    [Fact]
    public void A_second_opener_is_refused_and_told_who_holds_the_lock()
    {
        using var first = _folder.TryLock(LockFile, There).Lock;
        Assert.NotNull(first);

        // The second opener is another process or another computer on the same share: all that
        // connects the two is the file.
        var second = new ProjectFolder().TryLock(LockFile, Here);

        Assert.Null(second.Lock);
        Assert.Equal(There, second.HeldBy! with { Since = null });

        // The refused attempt changed nothing: the file still names the first holder.
        Assert.Equal(There, ProjectFolder.ReadOwner(LockFile)! with { Since = null });
    }

    [Fact]
    public void While_the_lock_is_held_the_file_cannot_be_written_or_deleted_by_others()
    {
        using var held = _folder.TryLock(LockFile, Here).Lock;

        Assert.Throws<IOException>(() => new FileStream(LockFile, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose());
        Assert.Throws<IOException>(() => File.Delete(LockFile));
        Assert.True(File.Exists(LockFile));
    }

    [Fact]
    public void Releasing_the_lock_removes_the_file_and_the_next_opener_gets_it()
    {
        var first = _folder.TryLock(LockFile, There).Lock!;
        first.Dispose();
        first.Dispose(); // Harmless twice.

        Assert.False(File.Exists(LockFile));

        var next = _folder.TryLock(LockFile, Here);
        using (next.Lock)
        {
            Assert.NotNull(next.Lock);
            Assert.Equal(Here, ProjectFolder.ReadOwner(LockFile)! with { Since = null });
        }
    }

    [Fact]
    public void A_file_left_by_a_crash_does_not_lock_anyone_out_and_is_overwritten()
    {
        // The process died: its handle is gone, the file stayed, with a longer text than the next holder writes.
        File.WriteAllText(LockFile, "{\"computer\":\"PC-CRASHED\",\"user\":\"CORP\\\\somebody-with-a-very-long-name\",\"note\":\"" + new string('x', 500) + "\"}");

        var attempt = _folder.TryLock(LockFile, Here);
        using (attempt.Lock)
        {
            Assert.NotNull(attempt.Lock);
            Assert.Equal(Here, ProjectFolder.ReadOwner(LockFile)! with { Since = null });
            Assert.DoesNotContain("PC-CRASHED", ReadAsOthersDo(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_held_lock_whose_file_names_nobody_is_still_refused()
    {
        // Something else has the file open for writing and has written nothing we can read.
        using var other = new FileStream(LockFile, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
        other.Write("garbage"u8);
        other.Flush();

        var attempt = _folder.TryLock(LockFile, Here);

        Assert.Null(attempt.Lock);
        Assert.Null(attempt.HeldBy);
    }

    [Fact]
    public void A_lock_file_that_cannot_be_written_for_another_reason_is_an_error_not_a_held_lock()
    {
        File.WriteAllText(LockFile, string.Empty);
        File.SetAttributes(LockFile, FileAttributes.ReadOnly);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => _folder.TryLock(LockFile, Here));
        }
        finally
        {
            File.SetAttributes(LockFile, FileAttributes.Normal);
        }
    }

    [Fact]
    public void The_current_owner_is_this_computer_and_account()
    {
        var owner = ProjectLockOwner.Current();

        Assert.Equal(Environment.MachineName, owner.Computer);
        Assert.EndsWith("\\" + Environment.UserName, owner.User, StringComparison.Ordinal);
    }

    /// <summary>Reads the lock file while it is held: the reader must let the holder keep its write access.</summary>
    private string ReadAsOthersDo()
    {
        using var stream = new FileStream(LockFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
