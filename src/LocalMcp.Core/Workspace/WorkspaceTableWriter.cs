using System.Globalization;
using System.Numerics;
using DuckDB.NET.Data;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Workspace;

/// <summary>
/// Streams rows into a staging table with DuckDB's appender (WP 2A). The target table appears
/// (or replaces the old one) only in <see cref="CompleteAsync"/>; disposing without completing
/// drops the staging table. Holds the workspace's gate for its whole life: released when it
/// completes or is disposed, unless it was started by a call that already holds the gate
/// (an Excel import), which releases it itself.
/// </summary>
internal sealed class WorkspaceTableWriter : IWorkspaceTableWriter
{
    private readonly DuckDbWorkspace _workspace;
    private readonly DuckDBConnection _connection;
    private readonly string _table;
    private readonly string _staging;
    private readonly IReadOnlyList<AppendColumn> _columns;
    private readonly bool _replace;
    private readonly TableOrigin _origin;
    private readonly SizeGuard _guard;
    private readonly object?[] _converted;
    private readonly bool _ownsGate;
    private DuckDBAppender? _appender;
    private bool _finished;

    private WorkspaceTableWriter(DuckDbWorkspace workspace, DuckDBConnection connection, string table, string staging, IReadOnlyList<AppendColumn> columns, bool replace, TableOrigin origin, SizeGuard guard, bool ownsGate)
    {
        _ownsGate = ownsGate;
        _workspace = workspace;
        _connection = connection;
        _table = table;
        _staging = staging;
        _columns = columns;
        _replace = replace;
        _origin = origin;
        _guard = guard;
        _converted = new object?[columns.Count];
    }

    public long RowCount { get; private set; }

    /// <summary>
    /// Creates the staging table and its appender. The caller holds the gate and has checked the
    /// replace rule. The table is recorded with <paramref name="origin"/> when it is published.
    /// With <paramref name="ownsGate"/> the writer releases the gate when it finishes; without, the
    /// caller does.
    /// </summary>
    public static WorkspaceTableWriter Start(DuckDbWorkspace workspace, DuckDBConnection connection, string table, IReadOnlyList<AppendColumn> columns, bool replace, TableOrigin origin, bool ownsGate = true)
    {
        var staging = DuckDbSql.NewStagingName("load");
        var definition = string.Join(", ", columns.Select(c => DuckDbSql.Identifier(c.Name) + " " + c.StagingType));
        DuckDbSql.Execute(connection, $"CREATE TABLE {DuckDbSql.MainTable(staging)} ({definition})");
        var writer = new WorkspaceTableWriter(workspace, connection, table, staging, columns, replace, origin, workspace.CreateSizeGuard(connection), ownsGate);
        try
        {
            writer._appender = connection.CreateAppender(DuckDbSql.Catalog, "main", staging);
            return writer;
        }
        catch
        {
            DuckDbWorkspace.DropQuietly(connection, staging);
            throw;
        }
    }

    public void AppendRow(ReadOnlySpan<object?> values)
    {
        if (_finished || _appender is null)
        {
            throw new InvalidOperationException("The table writer has already completed or failed.");
        }

        if (values.Length != _columns.Count)
        {
            throw new ArgumentException(
                string.Create(CultureInfo.InvariantCulture, $"Expected {_columns.Count} values, got {values.Length}."),
                nameof(values));
        }

        if (_workspace.Lifetime.IsCancellationRequested)
        {
            throw DuckDbWorkspace.Closed(null);
        }

        // Convert the whole row first, so a value that does not fit leaves no half-written row.
        for (var i = 0; i < _columns.Count; i++)
        {
            try
            {
                _converted[i] = _columns[i].Convert(values[i]);
            }
            catch (Exception e) when (e is FormatException or OverflowException or InvalidCastException or ArgumentException)
            {
                throw new LocalMcpException(
                    ErrorCode.QueryError,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Row {RowCount + 1}, column '{_columns[i].Name}': the {values[i]!.GetType().Name} value {Preview(values[i])} cannot be stored as {_columns[i].Type} ({e.Message})."),
                    e);
            }
        }

        try
        {
            var row = _appender.CreateRow();
            foreach (var value in _converted)
            {
                Append(row, value);
            }

            row.EndRow();
        }
        catch (DuckDBException e)
        {
            throw new LocalMcpException(ErrorCode.QueryError, e.Message, e);
        }

        RowCount++;
        if (RowCount % _workspace.Settings.SizeCheckRows == 0 && _guard.Exceeded(_workspace.SizeBytes))
        {
            throw DuckDbWorkspace.LimitExceeded();
        }
    }

    public async Task<WorkspaceTableInfo> CompleteAsync(CancellationToken cancellationToken)
    {
        if (_finished || _appender is null)
        {
            throw new InvalidOperationException("The table writer has already completed or failed.");
        }

        try
        {
            return await Task.Run(() => Complete(cancellationToken), CancellationToken.None).ConfigureAwait(false);
        }
        catch (DuckDBException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LocalMcpException(ErrorCode.QueryError, e.Message, e);
        }
        finally
        {
            Finish(dropStaging: true);
        }
    }

    public ValueTask DisposeAsync()
    {
        Finish(dropStaging: true);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// <see cref="CompleteAsync"/> on the calling thread, for a caller that already runs on the
    /// thread pool under the gate (an Excel import).
    /// </summary>
    public WorkspaceTableInfo CompleteOnThisThread(CancellationToken cancellationToken)
    {
        if (_finished || _appender is null)
        {
            throw new InvalidOperationException("The table writer has already completed or failed.");
        }

        try
        {
            return Complete(cancellationToken);
        }
        finally
        {
            Finish(dropStaging: true);
        }
    }

    private WorkspaceTableInfo Complete(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var appender = _appender!;
        _appender = null;
        appender.Close();
        appender.Dispose();
        CheckSize();

        foreach (var column in _columns.Where(c => c.Kind == AppendKind.Staged))
        {
            var name = DuckDbSql.Identifier(column.Name);
            using var command = _connection.CreateCommand();
#pragma warning disable CA2100 // App-built SQL: identifiers quoted, type validated by AppendColumn.
            command.CommandText = $"ALTER TABLE {DuckDbSql.MainTable(_staging)} ALTER {name} SET DATA TYPE {column.Type} USING CAST({name} AS {column.Type})";
#pragma warning restore CA2100
            using var registration = cancellationToken.Register(command.Cancel);
            try
            {
                command.ExecuteNonQuery();
            }
            catch (DuckDBException e) when (!cancellationToken.IsCancellationRequested)
            {
                throw new LocalMcpException(ErrorCode.QueryError, $"Column '{column.Name}' could not be converted to {column.Type}: {e.Message}", e);
            }

            CheckSize();
        }

        cancellationToken.ThrowIfCancellationRequested();
        DuckDbWorkspace.Publish(_connection, _staging, _table, _replace);
        _workspace.RecordOrigin("main", _table, _origin);
        return DuckDbWorkspace.DescribeTable(_connection, "main", _table, cancellationToken);
    }

    private void CheckSize()
    {
        if (_guard.Exceeded(_workspace.SizeBytes))
        {
            throw DuckDbWorkspace.LimitExceeded();
        }
    }

    /// <summary>Drops what is left of the staging table and releases the gate, once.</summary>
    private void Finish(bool dropStaging)
    {
        if (_finished)
        {
            return;
        }

        _finished = true;
        try
        {
            if (_appender is { } appender)
            {
                _appender = null;
                try
                {
                    appender.Dispose();
                }
                catch (DuckDBException)
                {
                    // Flushing the rest failed; the staging table goes anyway.
                }
            }

            if (dropStaging)
            {
                DuckDbWorkspace.DropQuietly(_connection, _staging);
            }
        }
        finally
        {
            if (_ownsGate)
            {
                _workspace.ReleaseWriter();
            }
        }
    }

    private static void Append(IDuckDBAppenderRow row, object? value)
    {
        switch (value)
        {
            case null:
                row.AppendNullValue();
                break;
            case bool v:
                row.AppendValue((bool?)v);
                break;
            case sbyte v:
                row.AppendValue((sbyte?)v);
                break;
            case short v:
                row.AppendValue((short?)v);
                break;
            case int v:
                row.AppendValue((int?)v);
                break;
            case long v:
                row.AppendValue((long?)v);
                break;
            case byte v:
                row.AppendValue((byte?)v);
                break;
            case ushort v:
                row.AppendValue((ushort?)v);
                break;
            case uint v:
                row.AppendValue((uint?)v);
                break;
            case ulong v:
                row.AppendValue((ulong?)v);
                break;
            case BigInteger v:
                row.AppendValue((BigInteger?)v);
                break;
            case float v:
                row.AppendValue((float?)v);
                break;
            case double v:
                row.AppendValue((double?)v);
                break;
            case decimal v:
                row.AppendValue((decimal?)v);
                break;
            case string v:
                row.AppendValue(v);
                break;
            case byte[] v:
                row.AppendValue(v);
                break;
            case Guid v:
                row.AppendValue((Guid?)v);
                break;
            case DateOnly v:
                row.AppendValue((DateOnly?)v);
                break;
            case TimeOnly v:
                row.AppendValue((TimeOnly?)v);
                break;
            case DateTime v:
                row.AppendValue((DateTime?)v);
                break;
            case DateTimeOffset v:
                row.AppendValue((DateTimeOffset?)v);
                break;
            default:
                throw new InvalidOperationException($"No appender overload for {value.GetType().Name}.");
        }
    }

    private static string Preview(object? value)
    {
        var text = value switch
        {
            string s => s,
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value?.ToString() ?? "null",
        };

        return "'" + (text.Length > 40 ? text[..40] + "..." : text) + "'";
    }
}
