using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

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

    public static (ConfigState State, string? Error) Inspect(string path, string serverName, JsonObject entry)
    {
        if (!File.Exists(path))
        {
            return (ConfigState.NoFile, null);
        }

        try
        {
            var root = Parse(File.ReadAllText(path));
            if (root[ServersKey] is not JsonObject servers || servers[serverName] is not { } existing)
            {
                return (ConfigState.NotConfigured, null);
            }

            return JsonNode.DeepEquals(existing, entry) ? (ConfigState.Configured, null) : (ConfigState.Different, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return (ConfigState.Unreadable, ex.Message);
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
                throw new InvalidDataException($"'{ServersKey}' in {path} is not a JSON object, so it was left unchanged.");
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
                throw new IOException($"{path} changed while it was being updated. Nothing was written; try again.");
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
            throw new InvalidDataException($"The file is not valid JSON ({ex.Message}), so it was left unchanged.", ex);
        }

        return node as JsonObject
            ?? throw new InvalidDataException("The file does not contain a JSON object, so it was left unchanged.");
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
