using LocalMcp.Core.Contracts;
using LocalMcp.Core.Files;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Runtime;
using Microsoft.Data.Sqlite;

namespace LocalMcp.Core.Data.Sqlite;

/// <summary>
/// How a SQLite profile names its database (SPEC 8.1), in one place for the driver and the
/// Profiles page. The <c>Data Source</c> is <c>:memory:</c>, an absolute file path or, in a
/// portable copy only (PLAN 7j), a path relative to the project folder that
/// <see cref="ProjectPaths.TryResolve"/> accepts: <c>files\data\shop.db</c>. A relative path is
/// resolved against the project folder of the running copy each time a connection opens, so
/// the profile keeps working when the whole folder moves. Anything else is refused with
/// <see cref="ErrorCode.Usage"/>: another relative path, a <c>file:</c> URI (whose query
/// string could change the open mode), <c>..</c>, a drive-relative path.
/// </summary>
public static class SqliteDatabasePath
{
    public const string InMemory = ":memory:";

    /// <summary>The <c>Data Source</c> of a SQLite connection string. False when the text does not parse.</summary>
    public static bool TryGetDataSource(string? connectionString, out string dataSource)
    {
        dataSource = string.Empty;
        if (string.IsNullOrWhiteSpace(connectionString) || TryParse(connectionString) is not { } builder)
        {
            return false;
        }

        dataSource = builder.DataSource;
        return true;
    }

    /// <summary>
    /// <paramref name="connectionString"/> with <paramref name="dataSource"/> as its database.
    /// The other settings are kept when the text parses; otherwise the result has only the
    /// data source.
    /// </summary>
    public static string WithDataSource(string? connectionString, string dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        var builder = (string.IsNullOrWhiteSpace(connectionString) ? null : TryParse(connectionString)) ?? new SqliteConnectionStringBuilder();
        builder.DataSource = dataSource;
        return builder.ConnectionString;
    }

    /// <summary>
    /// Whether the connection string names its database by a valid path in the project's files
    /// folder, which travels with a portable project. Always false in an installed copy.
    /// </summary>
    public static bool IsInProject(AppPaths paths, string? connectionString)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return TryGetDataSource(connectionString, out var dataSource) && ProjectPaths.TryResolve(paths, dataSource, out _);
    }

    /// <summary>
    /// What to hand to SQLite for <paramref name="dataSource"/>: itself when it is
    /// <c>:memory:</c> or an absolute path, the file's path in this copy's project folder when
    /// it is project-relative. Throws <see cref="ErrorCode.Usage"/> for anything else, and for
    /// a relative path that a link takes out of the project's files folder. A file that does
    /// not exist is not an error here: opening it fails, and nothing is created.
    /// </summary>
    /// <param name="paths">This copy's paths; null behaves as an installed copy.</param>
    internal static string Resolve(AppPaths? paths, string profileName, string dataSource)
    {
        if (dataSource == InMemory || Path.IsPathFullyQualified(dataSource))
        {
            return dataSource;
        }

        if (paths is not { IsPortable: true })
        {
            throw new LocalMcpException(ErrorCode.Usage, $"Profile '{profileName}' must name the SQLite database by an absolute file path.");
        }

        if (!ProjectPaths.TryResolve(paths, dataSource, out var fullPath))
        {
            throw CoreText.Error(ErrorCode.Usage, "Sqlite.NotAbsoluteOrProject", profileName);
        }

        if (FileSystemPaths.TryResolve(fullPath, out var target))
        {
            if (FileSystemPaths.ProjectFilesFolder(paths) is not { } files
                || !FileSystemPaths.IsSameOrInside(target.FinalPath, files, FileSystemPaths.PolicyComparison))
            {
                throw CoreText.Error(ErrorCode.Usage, "Sqlite.LeavesProjectFiles", profileName);
            }

            // The file that was checked is the file that is opened.
            return target.FinalPath;
        }

        if (FileSystemPaths.EntryExists(fullPath))
        {
            // A link that cannot be followed answers like one that leads outside.
            throw CoreText.Error(ErrorCode.Usage, "Sqlite.LeavesProjectFiles", profileName);
        }

        return fullPath;
    }

    /// <summary>The driver's builder, or null when it refuses the text. Its message can quote the input, so it is dropped.</summary>
    private static SqliteConnectionStringBuilder? TryParse(string connectionString)
    {
        try
        {
            return new SqliteConnectionStringBuilder(connectionString);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidCastException or OverflowException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }
}
