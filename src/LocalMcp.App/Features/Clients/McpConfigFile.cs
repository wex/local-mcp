using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.App.Localization;

namespace LocalMcp.App.Features.Clients;

internal enum ConfigState
{
    /// <summary>The file does not exist yet.</summary>
    NoFile,

    /// <summary>The file exists but has no entry for this server.</summary>
    NotConfigured,

    /// <summary>The entry exists and matches exactly.</summary>
    Configured,

    /// <summary>An entry with this name exists but launches something else (e.g. an old path).</summary>
    Different,

    /// <summary>The file could not be read or is not a JSON object.</summary>
    Unreadable,
}

/// <summary>What is wrong with the bridge an existing entry launches (PLAN 7j).</summary>
internal enum BridgeProblem
{
    /// <summary>Nothing known: the entry launches this copy's bridge, or something that is not a full path.</summary>
    None,

    /// <summary>The entry launches a bridge in another folder: another copy of local-mcp, or this one before it was moved.</summary>
    OtherCopy,

    /// <summary>The entry launches a file that does not exist, so the client cannot start local-mcp at all.</summary>
    Missing,
}

/// <summary>Result of <see cref="McpConfigFile.Examine"/>.</summary>
/// <param name="State">What the file holds for this server.</param>
/// <param name="Error">Why the file is <see cref="ConfigState.Unreadable"/>.</param>
/// <param name="Problem">For <see cref="ConfigState.Different"/>: what is wrong with the bridge the entry names.</param>
/// <param name="ConfiguredBridge">The bridge path the entry names, as written in the file, when <paramref name="Problem"/> is not <see cref="BridgeProblem.None"/>.</param>
internal sealed record ConfigInspection(
    ConfigState State,
    string? Error = null,
    BridgeProblem Problem = BridgeProblem.None,
    string? ConfiguredBridge = null);

/// <summary>Result of <see cref="McpConfigFile.Write"/>.</summary>
/// <param name="Changed">False when the entry was already there and nothing was written.</param>
/// <param name="BackupPath">Copy of the previous file, or null when there was none to keep.</param>
internal sealed record ConfigWriteResult(bool Changed, string? BackupPath);

/// <summary>
/// Reads and merges the <c>mcpServers</c> object of a client's JSON configuration (Claude
/// Desktop, Claude Code and GitHub Copilot's portable file use the same shape). Every other
/// key in the file is kept.
/// </summary>
internal static class McpConfigFile
{
    public const string ServersKey = "mcpServers";

    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,

        // Keep non-ASCII text (user names in paths, other tools' settings) readable instead
        // of turning it into \u escapes.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The key of VS Code's own <c>mcp.json</c> (<c>.vscode/mcp.json</c>, the user profile's <c>mcp.json</c>).</summary>
    public const string VsCodeServersKey = "servers";

    /// <summary>The snippet shown to the user: <c>{"mcpServers": {name: entry}}</c>, or another top-level key.</summary>
    public static string FormatSnippet(string serverName, JsonObject entry, string serversKey = ServersKey) =>
        new JsonObject { [serversKey] = new JsonObject { [serverName] = entry.DeepClone() } }.ToJsonString(WriteOptions);

    /// <summary>The key of an entry's executable, in every format the app writes.</summary>
    public const string CommandKey = "command";

    public static (ConfigState State, string? Error) Inspect(string path, string serverName, JsonObject entry)
    {
        var inspection = Examine(path, serverName, entry);
        return (inspection.State, inspection.Error);
    }

    /// <summary>
    /// Reads the client's file (never writes it) and says what it holds for <paramref name="serverName"/>.
    /// An entry that differs from <paramref name="entry"/> is looked at more closely: when its
    /// <c>command</c> is a full path to another file than the entry's, it points to another copy
    /// of local-mcp (<see cref="BridgeProblem.OtherCopy"/>) or to a file that is gone
    /// (<see cref="BridgeProblem.Missing"/>). Paths are compared without regard to case and
    /// separators, so an entry that differs only in those counts as configured.
    /// </summary>
    public static ConfigInspection Examine(string path, string serverName, JsonObject entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!File.Exists(path))
        {
            return new ConfigInspection(ConfigState.NoFile);
        }

        try
        {
            var root = Parse(File.ReadAllText(path));
            if (root[ServersKey] is not JsonObject servers || servers[serverName] is not { } existing)
            {
                return new ConfigInspection(ConfigState.NotConfigured);
            }

            return JsonNode.DeepEquals(existing, entry) ? new ConfigInspection(ConfigState.Configured) : Compare(existing, entry);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new ConfigInspection(ConfigState.Unreadable, ex.Message);
        }
    }

    /// <summary>Whether two paths name the same file, without regard to case, separators and <c>.</c> or <c>..</c> parts.</summary>
    public static bool SamePath(string? first, string? second)
    {
        var a = NormalizePath(first);
        return a is not null && string.Equals(a, NormalizePath(second), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What an entry that is not exactly <paramref name="wanted"/> launches instead.</summary>
    private static ConfigInspection Compare(JsonNode existing, JsonObject wanted)
    {
        var different = new ConfigInspection(ConfigState.Different);
        if (existing is not JsonObject found
            || AsText(found[CommandKey]) is not { } command
            || AsText(wanted[CommandKey]) is not { } bridge)
        {
            return different;
        }

        if (SamePath(command, bridge))
        {
            // The same bridge, written another way (C:/Apps/... or another case)?
            var normalized = (JsonObject)found.DeepClone();
            normalized[CommandKey] = bridge;
            return JsonNode.DeepEquals(normalized, wanted) ? new ConfigInspection(ConfigState.Configured) : different;
        }

        var full = NormalizePath(command);
        if (full is null || !Path.IsPathFullyQualified(full))
        {
            return different; // "npx", "cmd", a relative path: not a bridge the app can say anything about
        }

        return CanCheckExistence(full) && !File.Exists(full)
            ? new ConfigInspection(ConfigState.Different, null, BridgeProblem.Missing, command)
            : new ConfigInspection(ConfigState.Different, null, BridgeProblem.OtherCopy, command);
    }

    private static string? AsText(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    /// <summary>
    /// False for a network path, where asking whether a file exists can take many seconds when the
    /// server or the mapped drive is away; the page reads the files on the UI thread. Such an entry
    /// is reported as another copy, without a word on whether its file exists.
    /// </summary>
    internal static bool CanCheckExistence(string fullPath)
    {
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return false; // \\server\share, and \\?\ or \\.\ device paths
        }

        try
        {
            return Path.GetPathRoot(fullPath) is { Length: > 0 } root && new DriveInfo(root).DriveType != DriveType.Network;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var text = path.Trim().Replace('/', '\\');
        try
        {
            return Path.IsPathFullyQualified(text) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(text)) : text;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return text;
        }
    }

    /// <summary>
    /// Sets <c>mcpServers[serverName]</c> to <paramref name="entry"/>, keeping everything else.
    /// Writes nothing when the entry is already identical. Before changing an existing file,
    /// copies it next to itself as <c>&lt;name&gt;.local-mcp-backup-&lt;time&gt;</c>.
    /// </summary>
    /// <exception cref="InvalidDataException">The file is not a JSON object, or its <c>mcpServers</c> is not an object.</exception>
    /// <exception cref="IOException">The file could not be read or written, or changed while it was being updated.</exception>
    public static ConfigWriteResult Write(string path, string serverName, JsonObject entry, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(entry);

        string? original = File.Exists(path) ? File.ReadAllText(path) : null;
        var root = original is null ? [] : Parse(original);

        JsonObject servers;
        switch (root[ServersKey])
        {
            case null:
                servers = [];
                root[ServersKey] = servers;
                break;
            case JsonObject existing:
                servers = existing;
                break;
            default:
                throw new InvalidDataException(T.Format("Clients.ConfigServersNotObject", ServersKey, path));
        }

        if (servers[serverName] is { } current && JsonNode.DeepEquals(current, entry))
        {
            return new ConfigWriteResult(false, null);
        }

        servers[serverName] = entry.DeepClone();
        var text = root.ToJsonString(WriteOptions) + Environment.NewLine;

        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);

        string? backup = null;
        if (original is not null)
        {
            backup = NewBackupPath(path, now);
            File.Copy(path, backup);
        }

        var temp = path + ".local-mcp-tmp";
        File.WriteAllText(temp, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        try
        {
            // The client may rewrite its file at any moment (Claude Code does while it runs).
            // Refuse rather than overwrite a change made since it was read.
            var now2 = File.Exists(path) ? File.ReadAllText(path) : null;
            if (!string.Equals(now2, original, StringComparison.Ordinal))
            {
                throw new IOException(T.Format("Clients.ConfigChanged", path));
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }

        return new ConfigWriteResult(true, backup);
    }

    private static JsonObject Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text, documentOptions: ReadOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(T.Format("Clients.ConfigNotJson", ex.Message), ex);
        }

        return node as JsonObject
            ?? throw new InvalidDataException(T.Get("Clients.ConfigNotObject"));
    }

    private static string NewBackupPath(string path, DateTimeOffset now)
    {
        var stamp = now.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var candidate = $"{path}.local-mcp-backup-{stamp}";
        for (var i = 2; File.Exists(candidate); i++)
        {
            candidate = string.Create(CultureInfo.InvariantCulture, $"{path}.local-mcp-backup-{stamp}-{i}");
        }

        return candidate;
    }
}
