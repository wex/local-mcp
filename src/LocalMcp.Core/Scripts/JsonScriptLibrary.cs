using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Scripts;

/// <summary>
/// <see cref="IScriptLibrary"/> on a JSON file, <c>scripts.json</c> in
/// <see cref="AppPaths.SettingsDirectory"/> (SPEC 9.5).
/// </summary>
/// <remarks>
/// <para>The file is read on first use and kept in memory; every change rewrites it
/// atomically (temporary file, then rename). All access is serialised by one lock, and
/// <see cref="Changed"/> is raised after the lock is released.</para>
/// <para>A file that cannot be read, does not parse, comes from a newer schema version or
/// holds an invalid script is never overwritten: every call fails with
/// <see cref="ErrorCode.Internal"/> and a message naming the file and the problem, until the
/// user fixes or moves the file. Reading is retried on the next call.</para>
/// </remarks>
internal sealed class JsonScriptLibrary : IScriptLibrary, IDisposable
{
    public const string FileName = "scripts.json";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeProvider _time;
    private List<SavedScript>? _scripts;

    public JsonScriptLibrary(AppPaths paths, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(time);
        FilePath = Path.Combine(paths.SettingsDirectory, FileName);
        _time = time;
    }

    public event EventHandler? Changed;

    public string FilePath { get; }

    public async Task<IReadOnlyList<SavedScript>> ListAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return (await LoadAsync(cancellationToken).ConfigureAwait(false)).ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SavedScript?> FindAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var scripts = await LoadAsync(cancellationToken).ConfigureAwait(false);
            return scripts.Find(s => NamesEqual(s.Name, name));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(SavedScript script, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(script);
        ScriptValidator.ValidateForSave(script);
        script = Normalize(script);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await LoadAsync(cancellationToken).ConfigureAwait(false);
            if (current.Exists(s => s.Id != script.Id && NamesEqual(s.Name, script.Name)))
            {
                throw ScriptValidator.Usage($"A script named '{script.Name}' already exists.");
            }

            var saved = script with { Updated = _time.GetUtcNow() };
            var next = current.Where(s => s.Id != saved.Id).Append(saved).ToList();
            Sort(next);
            await WriteAsync(next, cancellationToken).ConfigureAwait(false);
            _scripts = next;
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task RemoveAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await LoadAsync(cancellationToken).ConfigureAwait(false);
            if (!current.Exists(s => s.Id == id))
            {
                return;
            }

            var next = current.Where(s => s.Id != id).ToList();
            await WriteAsync(next, cancellationToken).ConfigureAwait(false);
            _scripts = next;
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => _gate.Dispose();

    private static bool NamesEqual(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void Sort(List<SavedScript> scripts) =>
        scripts.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));

    /// <summary>
    /// Null descriptions become empty and the parameter list is copied, so a list the caller
    /// changes later cannot change the stored script. Runs after validation.
    /// </summary>
    private static SavedScript Normalize(SavedScript script) => script with
    {
        Description = script.Description ?? string.Empty,
        Parameters = script.Parameters.Select(p => p with { Description = p.Description ?? string.Empty }).ToArray(),
    };

    /// <summary>Returns the in-memory list, reading the file the first time. Caller holds the lock.</summary>
    private async Task<List<SavedScript>> LoadAsync(CancellationToken cancellationToken)
    {
        if (_scripts is not null)
        {
            return _scripts;
        }

        if (!File.Exists(FilePath))
        {
            return _scripts = [];
        }

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(FilePath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Unreadable("it could not be opened", ex);
        }

        ScriptsFileDto? file;
        try
        {
            file = JsonSerializer.Deserialize(bytes, ScriptsJsonContext.Default.ScriptsFileDto);
        }
        catch (JsonException ex)
        {
            var where = ex.LineNumber is { } line ? $" (line {line + 1})" : string.Empty;
            throw Unreadable($"it is not valid JSON{where}", null);
        }

        if (file is null)
        {
            throw Unreadable("it is empty", null);
        }

        if (file.SchemaVersion <= 0)
        {
            throw Unreadable("it has no schemaVersion", null);
        }

        if (file.SchemaVersion > ScriptsFileDto.CurrentSchemaVersion)
        {
            throw Unreadable($"it was written by a newer version of local-mcp (schema version {file.SchemaVersion}, this version reads {ScriptsFileDto.CurrentSchemaVersion})", null);
        }

        var scripts = new List<SavedScript>();
        var index = 0;
        foreach (var dto in file.Scripts ?? [])
        {
            index++;
            if (dto is null)
            {
                throw Unreadable($"script {index} is null", null);
            }

            var script = dto.ToScript(out var missing)
                ?? throw Unreadable($"script {index} has no '{missing}'", null);

            try
            {
                ScriptValidator.Validate(script);
            }
            catch (LocalMcpException ex)
            {
                throw Unreadable($"script {index} is invalid: {ex.Message}", null);
            }

            if (scripts.Exists(s => s.Id == script.Id))
            {
                throw Unreadable($"script {index} has the same id as an earlier one", null);
            }

            if (scripts.Exists(s => NamesEqual(s.Name, script.Name)))
            {
                throw Unreadable($"script {index} has the same name as an earlier one ('{script.Name}')", null);
            }

            scripts.Add(script);
        }

        Sort(scripts);
        return _scripts = scripts;
    }

    private async Task WriteAsync(List<SavedScript> scripts, CancellationToken cancellationToken)
    {
        var file = new ScriptsFileDto
        {
            SchemaVersion = ScriptsFileDto.CurrentSchemaVersion,
            Scripts = scripts.Select(s => (SavedScriptDto?)SavedScriptDto.From(s)).ToList(),
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(file, ScriptsJsonContext.Default.ScriptsFileDto);

        try
        {
            await AtomicFile.WriteAllBytesAsync(FilePath, bytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LocalMcpException(
                ErrorCode.Internal,
                $"The scripts file '{FilePath}' could not be saved: {ex.Message}",
                ex);
        }
    }

    private LocalMcpException Unreadable(string reason, Exception? inner) => new(
        ErrorCode.Internal,
        $"The scripts file '{FilePath}' cannot be used: {reason}. It has been left unchanged; fix or move it, then try again.",
        inner);
}
