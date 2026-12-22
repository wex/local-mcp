using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.Core.Runtime;

/// <summary>
/// <see cref="IProjectStore"/> on <c>project\project.json</c> (PLAN 7j). The file is small JSON:
/// <c>{"format": 1, "id": "...", "name": "...", "last_opened_by": "0.10.0"}</c>. Properties this
/// version does not know are kept when the file is written.
/// </summary>
public sealed class ProjectStore : IProjectStore
{
    private const string FormatProperty = "format";
    private const string IdProperty = "id";
    private const string NameProperty = "name";
    private const string LastOpenedByProperty = "last_opened_by";

    /// <summary>A project file is a few lines; anything larger is not one.</summary>
    private const long MaxFileBytes = 64 * 1024;

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private readonly AppPaths _paths;
    private readonly Lock _lock = new();
    private JsonObject? _document;
    private ProjectInfo? _current;

    public ProjectStore(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
    }

    public event EventHandler? Changed;

    public ProjectInfo? Current
    {
        get
        {
            if (!_paths.IsPortable)
            {
                return null;
            }

            lock (_lock)
            {
                EnsureLoaded();
                return _current;
            }
        }
    }

    public void Rename(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var trimmed = name.Trim();
        if (!IsValidName(trimmed))
        {
            throw CoreText.Error(ErrorCode.Usage, "Project.BadName", PortableLayout.MaxNameLength);
        }

        Update(info => info with { Name = trimmed });
    }

    public void MarkOpened(string appVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appVersion);
        Update(info => info with { LastOpenedBy = appVersion.Trim() });
    }

    /// <summary>Whether <paramref name="name"/> (already trimmed) can be a project's name.</summary>
    public static bool IsValidName(string? name) =>
        name is { Length: > 0 and <= PortableLayout.MaxNameLength } && !name.Any(char.IsControl);

    /// <summary>The name a project gets from its folder: the folder's name, or "local-mcp" when that cannot be a name (a drive root, for one).</summary>
    public static string DefaultName(string portableRoot)
    {
        ArgumentNullException.ThrowIfNull(portableRoot);
        var folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(portableRoot)).Trim();
        if (folder.Length > PortableLayout.MaxNameLength)
        {
            folder = folder[..PortableLayout.MaxNameLength].Trim();
        }

        return IsValidName(folder) ? folder : WellKnownNames.AppFolder;
    }

    private void Update(Func<ProjectInfo, ProjectInfo> change)
    {
        if (!_paths.IsPortable)
        {
            throw new InvalidOperationException("An installed copy has no project.");
        }

        lock (_lock)
        {
            EnsureLoaded();
            var updated = change(_current!);
            if (updated == _current)
            {
                return;
            }

            Save(updated);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void EnsureLoaded()
    {
        if (_current is not null)
        {
            return;
        }

        var path = _paths.ProjectFilePath!;
        var document = Read(path);
        var format = ReadFormat(document, path);
        var hasId = document[IdProperty] is JsonValue idValue
            && idValue.TryGetValue<string>(out var idText)
            && Guid.TryParse(idText, out var parsedId)
            && parsedId != Guid.Empty;
        var id = hasId ? Guid.Parse(document[IdProperty]!.GetValue<string>()) : Guid.NewGuid();
        var storedName = document[NameProperty] is JsonValue nameValue && nameValue.TryGetValue<string>(out var nameText) ? nameText.Trim() : null;
        var hasName = IsValidName(storedName);
        var lastOpenedBy = document[LastOpenedByProperty] is JsonValue openedValue && openedValue.TryGetValue<string>(out var openedText) ? openedText : null;

        var info = new ProjectInfo
        {
            Format = format,
            Id = id,
            Name = hasName ? storedName! : DefaultName(_paths.PortableRoot!),
            LastOpenedBy = string.IsNullOrWhiteSpace(lastOpenedBy) ? null : lastOpenedBy,
        };

        _document = document;
        if (hasId && hasName)
        {
            _current = info;
        }
        else
        {
            // A freshly unpacked release zip: complete the file once.
            Save(info);
        }
    }

    private static JsonObject Read(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (file.Length > MaxFileBytes)
            {
                throw CoreText.Error(ErrorCode.Usage, "Project.FileUnreadable", path, CoreText.Message("Project.TooLarge"));
            }

            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text))
            {
                return [];
            }

            return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                ?? throw CoreText.Error(ErrorCode.Usage, "Project.FileUnreadable", path, CoreText.Message("Project.NotAnObject"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new LocalMcpException(ErrorCode.Usage, CoreText.Message("Project.FileUnreadable", path, ex.Message), ex);
        }
    }

    private static int ReadFormat(JsonObject document, string path)
    {
        if (document[FormatProperty] is null)
        {
            return PortableLayout.FormatVersion;
        }

        if (document[FormatProperty] is not JsonValue value || !value.TryGetValue<int>(out var format) || format < 1)
        {
            throw CoreText.Error(ErrorCode.Usage, "Project.FileUnreadable", path, CoreText.Message("Project.BadFormat"));
        }

        if (format > PortableLayout.FormatVersion)
        {
            throw CoreText.Error(ErrorCode.Usage, "Project.NewerFormat", path, format, PortableLayout.FormatVersion);
        }

        return format;
    }

    private void Save(ProjectInfo info)
    {
        var document = _document ?? [];
        document[FormatProperty] = info.Format;
        document[IdProperty] = info.Id.ToString("D");
        document[NameProperty] = info.Name;
        if (info.LastOpenedBy is null)
        {
            document.Remove(LastOpenedByProperty);
        }
        else
        {
            document[LastOpenedByProperty] = info.LastOpenedBy;
        }

        var path = _paths.ProjectFilePath!;
        var temporary = path + ".tmp";
        try
        {
            File.WriteAllText(temporary, document.ToJsonString(WriteOptions));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LocalMcpException(ErrorCode.Usage, CoreText.Message("Project.FileNotSaved", path, ex.Message), ex);
        }

        _document = document;
        _current = info;
    }
}
