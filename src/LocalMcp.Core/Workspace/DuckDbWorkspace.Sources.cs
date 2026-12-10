using DuckDB.NET.Data;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Workspace;

/// <summary>Which profiles each table's rows came from (WP 6B): kept with saved workspaces, checked for remote clients.</summary>
/// <remarks>
/// <para>The app's own operations record a table's origin when they publish it: a load its
/// profile, an import or a file open <see cref="TableOrigin.Unknown"/>, an open of a saved
/// workspace what that workspace recorded.</para>
/// <para>Agent SQL can move rows between tables, so after every statement that is not a plain
/// read (<see cref="StatementEffects"/>) the tables are matched to what they were before by
/// DuckDB's table oid, which stays across a rename and an <c>ALTER</c> (checked on 1.5.6; oids
/// change when the database is reopened, so they are only compared around one statement). A
/// table the statement created is <see cref="TableOrigin.Created"/>; every table may have
/// received rows from anything the workspace ever held (temporary tables and views included),
/// so it absorbs the origin of everything recorded in this workspace so far. That keeps the
/// recorded profiles a superset of where a table's rows came from, even after the source
/// tables are dropped. <c>CREATE</c> and <c>DROP</c> write no rows into existing tables, which
/// keep their origin; a table they create is still <see cref="TableOrigin.Created"/>.</para>
/// <para>Values an agent writes into SQL text itself (an <c>INSERT ... VALUES</c>) are not
/// tracked: they come from the agent, which could equally have written them anywhere.</para>
/// </remarks>
internal sealed partial class DuckDbWorkspace
{
    // All guarded by the gate (_gate), like the connection.
    private readonly Dictionary<string, TableOrigin> _origins = new(StringComparer.OrdinalIgnoreCase);
    private TableOrigin _everything = TableOrigin.None;
    private bool _originsLost;

    /// <summary>The source of every table of the workspace, for tests and the Sharing page.</summary>
    internal Task<IReadOnlyList<TableSource>> ListSourcesAsync(CancellationToken cancellationToken) =>
        RunAsync(
            _options.QueryLimits.Timeout,
            "listing the tables",
            _ =>
            {
                var connection = AgentConnection();
                return (IReadOnlyList<TableSource>)BaseTables(connection, DuckDbSql.Catalog)
                    .Select(t => OriginOf(t.Schema, t.Name).ToSource(TableDisplay(t.Schema, t.Name)))
                    .ToList();
            },
            cancellationToken);

    /// <summary>Records where a table the app just published came from. Caller holds the gate.</summary>
    internal void RecordOrigin(string schema, string table, TableOrigin origin)
    {
        _origins[Key(schema, table)] = origin;
        _everything = _everything.Absorb(origin);
    }

    /// <summary>Where a table's rows came from; unknown when nothing was recorded. Caller holds the gate.</summary>
    internal TableOrigin OriginOf(string schema, string table)
    {
        if (_originsLost)
        {
            return TableOrigin.Unknown.Absorb(_everything);
        }

        return _origins.TryGetValue(Key(schema, table), out var origin) ? origin : TableOrigin.Unknown;
    }

    /// <summary>The tables by oid before an agent statement that may change them, or null for a read.</summary>
    private Dictionary<long, string>? BeforeAgentStatement(DuckDBConnection connection, StatementEffect effect)
    {
        if (effect == StatementEffect.Read || _originsLost)
        {
            return null;
        }

        try
        {
            return TablesByOid(connection);
        }
        catch (DuckDBException)
        {
            _originsLost = true;
            return null;
        }
    }

    /// <summary>Updates the origins after an agent statement (see the remarks). Never throws.</summary>
    private void AfterAgentStatement(Dictionary<long, string>? before, StatementEffect effect)
    {
        if (before is null)
        {
            return;
        }

        if (_connection is not { } connection || _fileMode)
        {
            _originsLost = true;
            return;
        }

        Dictionary<long, string> after;
        try
        {
            after = TablesByOid(connection);
        }
        catch (DuckDBException)
        {
            _originsLost = true;
            return;
        }

        var updated = new Dictionary<string, TableOrigin>(StringComparer.OrdinalIgnoreCase);
        foreach (var (oid, key) in after)
        {
            TableOrigin origin;
            if (before.TryGetValue(oid, out var previous))
            {
                origin = _origins.TryGetValue(previous, out var known) ? known : TableOrigin.Unknown;
                if (effect == StatementEffect.Other)
                {
                    origin = origin.Absorb(_everything);
                }
            }
            else
            {
                // Created by this statement, from anything in the workspace or the statement's text.
                origin = (TableOrigin.None with { Created = true }).Absorb(_everything);
            }

            updated[key] = origin;
        }

        _origins.Clear();
        foreach (var (key, origin) in updated)
        {
            _origins[key] = origin;
            _everything = _everything.Absorb(origin);
        }
    }

    /// <summary>Every persistent table of the workspace (staging tables included) by its oid.</summary>
    private static Dictionary<long, string> TablesByOid(DuckDBConnection connection)
    {
        var tables = new Dictionary<long, string>();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT schema_name, table_name, table_oid FROM {DuckDbSql.System}duckdb_tables() WHERE database_name = $1 AND NOT temporary";
        command.Parameters.Add(new DuckDBParameter(DuckDbSql.Catalog));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            tables[Convert.ToInt64(reader.GetValue(2), System.Globalization.CultureInfo.InvariantCulture)] = Key(reader.GetString(0), reader.GetString(1));
        }

        return tables;
    }

    private static string Key(string schema, string table) => schema + "\u001f" + table;
}
