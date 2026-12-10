using System.Globalization;
using DuckDB.NET.Data;
using LocalMcp.Core.Contracts;
using ColumnInfo = LocalMcp.Core.Contracts.ColumnInfo;

namespace LocalMcp.Core.Workspace;

/// <summary>What project packages (WP 6B) need from the saved workspaces.</summary>
internal sealed partial class WorkspaceManager
{
    /// <summary>
    /// Copies the file of the saved workspace <paramref name="name"/> to
    /// <paramref name="destination"/> under the name's lock, and returns its listing entry with the
    /// sources it recorded. A saved workspace whose file cannot be read fails with
    /// <see cref="ErrorCode.Usage"/>.
    /// </summary>
    internal async Task<SavedWorkspaceInfo> CopySavedAsync(string name, Stream destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        SavedWorkspaceStore.RequireName(name);
        using var lease = await _saved.AcquireAsync(name, _settings.Current.FileTimeout, cancellationToken).ConfigureAwait(false);
        var path = _saved.ExistingPath(name) ?? throw new LocalMcpException(ErrorCode.Usage, $"There is no saved workspace named '{name}'.");
        var info = await _saved.DescribeHeldAsync(path, cancellationToken).ConfigureAwait(false);
        if (info.Problem is { } problem)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"The saved workspace '{info.Name}' cannot be read: {problem}");
        }

        var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (input.ConfigureAwait(false))
        {
            await input.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
        }

        return info;
    }

    /// <summary>
    /// The tables of an untrusted DuckDB file (a private copy the caller made), with their
    /// columns and exact row counts, read without opening it in a workspace: header-checked, then
    /// attached read-only to an in-memory instance in file mode that allows only that file. Only
    /// base tables are read (counted, never selected from); a file with a generated column, from
    /// another DuckDB storage version or that is not a DuckDB database fails with
    /// <see cref="ErrorCode.Usage"/>. <paramref name="display"/> names the file in messages.
    /// </summary>
    internal static Task<IReadOnlyList<WorkspaceTableInfo>> DescribeUntrustedFileAsync(string path, string display, CancellationToken cancellationToken) =>
        Task.Run<IReadOnlyList<WorkspaceTableInfo>>(() => DescribeUntrustedFile(path, display, cancellationToken), cancellationToken);

    /// <summary>
    /// Creates the saved workspace <paramref name="name"/> (which must not exist) from the tables
    /// of an untrusted DuckDB file, exactly as <c>workspace_open</c> of a file followed by
    /// <c>workspace_save</c> would, in a throwaway workspace: only the tables' rows arrive, in a
    /// new file the app writes, and every table is of unknown origin. The size caps apply.
    /// </summary>
    internal async Task<WorkspaceSaveResult> CreateSavedFromFileAsync(string path, string display, string name, CancellationToken cancellationToken)
    {
        SavedWorkspaceStore.RequireName(name);
        var session = "package-import-" + Guid.NewGuid().ToString("N");
        try
        {
            var workspace = await GetWorkspaceAsync(session, cancellationToken).ConfigureAwait(false);
            RequireFits(DuckDbWorkspace.FileSize(path), display, workspace);
            DuckDbFile.CheckHeader(path, display);
            await workspace.OpenFromFileAsync(path, display, replace: false, _ => TableOrigin.Unknown, cancellationToken).ConfigureAwait(false);
            return await SaveAsync(session, SavedWorkspaceLocation.Saved(name), overwrite: false, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await CloseAsync(session).ConfigureAwait(false);
        }
    }

    private static List<WorkspaceTableInfo> DescribeUntrustedFile(string path, string display, CancellationToken cancellationToken)
    {
        DuckDbFile.CheckHeader(path, display);
        var settings = new WorkspaceEngineSettings { MemoryLimit = DuckDbSql.Memory(256L * 1024 * 1024), Threads = 1 };
        var tempDirectory = Path.Combine(Path.GetDirectoryName(path)!, ".probe-" + Guid.NewGuid().ToString("N"));
        DuckDBConnection? connection = null;
        try
        {
            connection = DuckDbEngine.OpenFileMode(":memory:", tempDirectory, 64L * 1024 * 1024, settings, DuckDbEngine.AllowedFor(path));
            var alias = "local_mcp_package_" + Guid.NewGuid().ToString("N");
            DuckDbSql.Execute(connection, $"ATTACH {DuckDbSql.Literal(path)} AS {DuckDbSql.Identifier(alias)} (READ_ONLY)");
            var tables = DuckDbWorkspace.BaseTables(connection, alias);
            if (tables.Count == 0)
            {
                throw new LocalMcpException(ErrorCode.Usage, $"'{display}' has no tables.");
            }

            var generated = tables.FirstOrDefault(t => t.Sql is not null && t.Sql.Contains(" GENERATED ALWAYS AS", StringComparison.OrdinalIgnoreCase));
            if (generated.Name is not null)
            {
                throw new LocalMcpException(ErrorCode.Usage, $"Table '{Display(generated.Schema, generated.Name)}' in '{display}' has a generated column. Files with generated columns are not imported, because the column's expression would run.");
            }

            var result = new List<WorkspaceTableInfo>();
            foreach (var (schema, name, _) in tables)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var columns = new List<ColumnInfo>();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = $"SELECT column_name, data_type FROM {DuckDbSql.System}duckdb_columns() WHERE database_name = $1 AND schema_name = $2 AND table_name = $3 ORDER BY column_index";
                    command.Parameters.Add(new DuckDBParameter(alias));
                    command.Parameters.Add(new DuckDBParameter(schema));
                    command.Parameters.Add(new DuckDBParameter(name));
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        columns.Add(new ColumnInfo(reader.GetString(0), reader.GetString(1).ToUpperInvariant()));
                    }
                }

                var rows = DuckDbSql.ScalarLong(connection, $"SELECT {DuckDbSql.System}count_star() FROM {DuckDbSql.Identifier(alias)}.{DuckDbSql.Identifier(schema)}.{DuckDbSql.Identifier(name)}");
                result.Add(new WorkspaceTableInfo(Display(schema, name), columns, rows));
            }

            DuckDbSql.Execute(connection, $"DETACH {DuckDbSql.Identifier(alias)}");
            return result;
        }
        catch (DuckDBException ex)
        {
            var message = ex.Message.Replace(path, display, StringComparison.OrdinalIgnoreCase)
                .Replace(Path.GetDirectoryName(path)!, "<package>", StringComparison.OrdinalIgnoreCase);
            throw new LocalMcpException(ErrorCode.Usage, string.Create(CultureInfo.InvariantCulture, $"'{display}' could not be read as a DuckDB database: {message}"), ex);
        }
        finally
        {
            if (connection is not null)
            {
                DuckDbEngine.CloseSafely(connection);
            }

            try
            {
                if (Directory.Exists(tempDirectory))
                {
                    Directory.Delete(tempDirectory, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Goes with the package's staging folder.
            }
        }
    }

    private static string Display(string schema, string name) =>
        string.Equals(schema, "main", StringComparison.Ordinal) ? name : schema + "." + name;
}
