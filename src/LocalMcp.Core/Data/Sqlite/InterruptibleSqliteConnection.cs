using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace LocalMcp.Core.Data.Sqlite;

/// <summary>
/// A <see cref="SqliteConnection"/> whose running statement is interrupted when a token is
/// cancelled. Microsoft.Data.Sqlite runs commands synchronously and its
/// <see cref="SqliteCommand.Cancel"/> does nothing, so without this a timeout, a cancelled call
/// or a pause could not stop a long query.
/// </summary>
internal sealed class InterruptibleSqliteConnection(string connectionString) : SqliteConnection(connectionString)
{
    private CancellationTokenRegistration _registration;

    /// <summary>Calls <c>sqlite3_interrupt</c> when <paramref name="token"/> is cancelled, until the connection closes.</summary>
    public void InterruptOn(CancellationToken token)
    {
        _registration.Dispose();
        _registration = token.UnsafeRegister(static state => ((InterruptibleSqliteConnection)state!).Interrupt(), this);
    }

    public override void Close()
    {
        // Disposing the registration waits for a running callback, so the native handle is
        // never interrupted after it has been closed.
        _registration.Dispose();
        _registration = default;
        base.Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _registration.Dispose();
            _registration = default;
        }

        base.Dispose(disposing);
    }

    private void Interrupt()
    {
        var handle = Handle;
        if (handle is not null && !handle.IsInvalid)
        {
            raw.sqlite3_interrupt(handle);
        }
    }
}
