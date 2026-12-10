using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Workspace.Loading;

/// <summary>
/// <c>workspace_load</c> (WP 2C): streams a read-only query from a profile into a workspace
/// table. The rows go from the source reader straight into DuckDB's appender and never reach
/// the model.
/// </summary>
/// <remarks>
/// <para>Limits: the profile's <see cref="Profile.LoadCeiling"/> lowered by the request. The
/// timeout covers the whole load (it is the stream's timeout); pause and cancellation come
/// through <see cref="IQueryRunner.StreamAsync{T}"/>. When <see cref="LoadLimits.MaxRows"/> or
/// <see cref="LoadLimits.MaxBytes"/> is reached the rows so far are kept and the result is
/// truncated. MaxBytes counts the loaded values' size (text as UTF-8, binary by length,
/// numbers and dates 8 or 16 bytes), not the size of the DuckDB file, which compresses.</para>
/// <para>The workspace size cap fails the load with <see cref="ErrorCode.LimitExceeded"/>, and
/// the new table is dropped; an existing table of the same name is replaced only when the
/// load succeeds.</para>
/// </remarks>
internal sealed class WorkspaceLoader : IWorkspaceLoader
{
    private readonly IQueryRunner _runner;
    private readonly IProfileStore _profiles;
    private readonly TimeProvider _time;

    public WorkspaceLoader(IQueryRunner runner, IProfileStore profiles, TimeProvider time)
    {
        _runner = runner;
        _profiles = profiles;
        _time = time;
    }

    public async Task<LoadResult> LoadAsync(IWorkspace workspace, LoadRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(request);
        if (!WorkspaceNames.IsValidTable(request.Table))
        {
            throw new LocalMcpException(
                ErrorCode.Usage,
                $"'{request.Table}' is not a valid workspace table name: use 1-{WorkspaceNames.MaxLength} letters, digits and underscores, starting with a letter or underscore.");
        }

        var started = _time.GetTimestamp();
        var profile = string.IsNullOrWhiteSpace(request.Profile)
            ? null
            : await _profiles.FindAsync(request.Profile, cancellationToken).ConfigureAwait(false);
        if (profile is null || !profile.EnabledForAgents)
        {
            throw new LocalMcpException(
                ErrorCode.UnknownProfile,
                $"Unknown profile '{request.Profile}'. Call list_profiles to see the available profiles.");
        }

        var limits = profile.LoadCeiling.LowerTo(request.Limits);
        var (table, truncated) = await _runner.StreamAsync(
            new StreamRequest(request.Profile, request.Sql, request.Parameters ?? [], limits.Timeout),
            (context, token) => CopyAsync(workspace, request, limits, context, token),
            cancellationToken).ConfigureAwait(false);

        return new LoadResult(table, truncated, (long)_time.GetElapsedTime(started).TotalMilliseconds);
    }

    private async Task<(WorkspaceTableInfo Table, bool Truncated)> CopyAsync(
        IWorkspace workspace,
        LoadRequest request,
        LoadLimits limits,
        StreamContext context,
        CancellationToken token)
    {
        var reader = context.Reader;
        var columns = await ResolveDeclaredTypesAsync(context.Profile.Name, SourceColumns.Map(context.Driver, reader), token).ConfigureAwait(false);
        // The table records the profile its rows come from (kept by workspace_save, SPEC 7.4).
        var source = new SourceProfile(context.Profile.Id, context.Profile.Name);
        var writer = await workspace.CreateTableAsync(request.Table, columns.Select(c => c.Column).ToList(), request.Replace, source, token).ConfigureAwait(false);
        await using (writer.ConfigureAwait(false))
        {
            var values = new object?[columns.Count];
            long rows = 0;
            long bytes = 0;
            var truncated = false;
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                if (limits.MaxRows is { } maxRows && rows >= maxRows)
                {
                    truncated = true;
                    break;
                }

                long rowBytes = 0;
                for (var i = 0; i < columns.Count; i++)
                {
                    values[i] = ReadValue(columns[i], context.Driver, reader, i);
                    rowBytes += SourceColumns.SizeOf(values[i]);
                }

                if (bytes + rowBytes > limits.MaxBytes)
                {
                    truncated = true;
                    break;
                }

                writer.AppendRow(values);
                rows++;
                bytes += rowBytes;
            }

            var table = await writer.CompleteAsync(token).ConfigureAwait(false);
            return (table, truncated);
        }
    }

    /// <summary>
    /// SQLite DECIMAL/NUMERIC columns: Microsoft.Data.Sqlite reports the declared type without
    /// "(p,s)", so the precision is read from the table's declaration (db_describe's view of it).
    /// </summary>
    private async Task<IReadOnlyList<SourceColumn>> ResolveDeclaredTypesAsync(string profile, IReadOnlyList<SourceColumn> columns, CancellationToken token)
    {
        if (!columns.Any(c => c.DeclaredIn is not null))
        {
            return columns;
        }

        var tables = new Dictionary<string, TableDescription?>(StringComparer.OrdinalIgnoreCase);
        var result = new List<SourceColumn>(columns.Count);
        foreach (var column in columns)
        {
            if (column.DeclaredIn is not { } declared)
            {
                result.Add(column);
                continue;
            }

            if (!tables.TryGetValue(declared.Table, out var description))
            {
                try
                {
                    description = await _runner.DescribeAsync(profile, "\"" + declared.Table.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"", token).ConfigureAwait(false);
                }
                catch (LocalMcpException)
                {
                    description = null;
                }

                tables[declared.Table] = description;
            }

            var type = description?.Columns.FirstOrDefault(c => string.Equals(c.Name, declared.Column, StringComparison.OrdinalIgnoreCase))?.Type;
            result.Add(type is null ? column : SourceColumns.WithDeclaredType(column, type));
        }

        return result;
    }

    private static object? ReadValue(SourceColumn column, IDatabaseDriver driver, System.Data.Common.DbDataReader reader, int ordinal)
    {
        try
        {
            return column.Read(driver, reader, ordinal);
        }
        catch (Exception e) when (e is InvalidCastException or FormatException or OverflowException or NotSupportedException)
        {
            throw new LocalMcpException(
                ErrorCode.QueryError,
                $"Column '{column.Column.Name}': the source value cannot be read ({e.Message}).",
                e);
        }
    }
}
