using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Workspace;

/// <summary>
/// <see cref="IWorkspaceSettings"/> on a JSON file, <c>workspace-settings.json</c> in
/// <see cref="AppPaths.SettingsDirectory"/>.
/// </summary>
/// <remarks>
/// <para>The file is read on first use and kept in memory; a save rewrites it atomically
/// (temporary file, then rename). A missing file means the defaults.</para>
/// <para>A file that cannot be read, does not parse, comes from a newer schema version or
/// holds invalid values is never overwritten: <see cref="Current"/> falls back to the defaults
/// in memory and <see cref="Problem"/> says why. A save first reads the file again, so once the
/// user has fixed or moved it, saving works; until then it fails with
/// <see cref="ErrorCode.Internal"/>.</para>
/// <para>Settings roam with the user profile, so memory and threads above what this computer
/// has are lowered when the file is read (<see cref="Adjustment"/>) instead of rejecting it.</para>
/// </remarks>
internal sealed class JsonWorkspaceSettings : IWorkspaceSettings, IWorkspaceSettingsFile, IDisposable
{
    public const string FileName = "workspace-settings.json";

    private readonly WorkspaceSettingsRules _rules;
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private WorkspaceOptions? _current;
    private string? _problem;
    private string? _adjustment;

    public JsonWorkspaceSettings(AppPaths paths, WorkspaceSettingsRules rules)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(rules);
        _rules = rules;
        FilePath = Path.Combine(paths.SettingsDirectory, FileName);
    }

    public event EventHandler? Changed;

    public string FilePath { get; }

    public WorkspaceOptions Current
    {
        get
        {
            lock (_lock)
            {
                EnsureLoaded();
                return _current!;
            }
        }
    }

    public string? Problem
    {
        get
        {
            lock (_lock)
            {
                EnsureLoaded();
                return _problem is null
                    ? null
                    : $"The workspace settings file '{FilePath}' {_problem}, so the defaults are in use. The file is left unchanged; fix or move it, then save again.";
            }
        }
    }

    public string? Adjustment
    {
        get
        {
            lock (_lock)
            {
                EnsureLoaded();
                return _adjustment;
            }
        }
    }

    public async Task SaveAsync(WorkspaceOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        _rules.Validate(options);

        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_lock)
            {
                // Read again: the user may have fixed or moved a file that was unusable.
                Reload();
                if (_problem is not null)
                {
                    throw new LocalMcpException(
                        ErrorCode.Internal,
                        $"The workspace settings file '{FilePath}' {_problem}. It has been left unchanged; fix or move it, then save again.");
                }
            }

            var bytes = JsonSerializer.SerializeToUtf8Bytes(WorkspaceSettingsDto.From(options), WorkspaceSettingsJsonContext.Default.WorkspaceSettingsDto);
            try
            {
                await AtomicFile.WriteAllBytesAsync(FilePath, bytes, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new LocalMcpException(ErrorCode.Internal, $"The workspace settings file '{FilePath}' could not be saved: {ex.Message}", ex);
            }

            lock (_lock)
            {
                _current = options;
                _problem = null;
                _adjustment = null;
            }
        }
        finally
        {
            _saveGate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => _saveGate.Dispose();

    /// <summary>Caller holds the lock.</summary>
    private void EnsureLoaded()
    {
        if (_current is null)
        {
            Reload();
        }
    }

    /// <summary>Reads the file into <see cref="_current"/>, or the defaults and a problem. Caller holds the lock.</summary>
    private void Reload()
    {
        var defaults = _rules.Defaults();
        _adjustment = null;
        if (!File.Exists(FilePath))
        {
            _current = defaults;
            _problem = null;
            return;
        }

        try
        {
            (_current, _adjustment) = Read(defaults);
            _problem = null;
        }
        catch (UnusableFileException ex)
        {
            _current = defaults;
            _problem = ex.Message;
        }
    }

    private (WorkspaceOptions Options, string? Adjustment) Read(WorkspaceOptions defaults)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UnusableFileException($"could not be opened ({ex.Message})");
        }

        WorkspaceSettingsDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize(bytes, WorkspaceSettingsJsonContext.Default.WorkspaceSettingsDto);
        }
        catch (JsonException ex)
        {
            var where = ex.LineNumber is { } line ? $" (line {line + 1})" : string.Empty;
            throw new UnusableFileException($"is not valid JSON{where}");
        }

        if (dto is null)
        {
            throw new UnusableFileException("is empty");
        }

        if (dto.SchemaVersion <= 0)
        {
            throw new UnusableFileException("has no schemaVersion");
        }

        if (dto.SchemaVersion > WorkspaceSettingsDto.CurrentSchemaVersion)
        {
            throw new UnusableFileException(
                $"was written by a newer version of local-mcp (schema version {dto.SchemaVersion}, this version reads {WorkspaceSettingsDto.CurrentSchemaVersion})");
        }

        var stored = dto.ToOptions(defaults);
        var fitted = _rules.FitToMachine(stored);
        var errors = _rules.Check(fitted);
        if (errors.Count > 0)
        {
            throw new UnusableFileException($"holds invalid values: {string.Join(" ", errors)}");
        }

        string? adjustment = null;
        if (fitted != stored)
        {
            adjustment = "Some stored values were higher than this computer allows and are lowered here: "
                + string.Join(
                    ", ",
                    new[]
                    {
                        fitted.MemoryLimitBytes != stored.MemoryLimitBytes ? $"memory limit {WorkspaceSettingsRules.FormatBytes(fitted.MemoryLimitBytes)}" : null,
                        fitted.Threads != stored.Threads ? $"threads {fitted.Threads}" : null,
                    }.Where(s => s is not null))
                + ".";
        }

        return (fitted, adjustment);
    }

    /// <summary>The file is present but not used; the message completes "The file '...' ...".</summary>
#pragma warning disable CA1032, CA1064 // Private control-flow exception, never leaves this class.
    private sealed class UnusableFileException(string message) : Exception(message);
#pragma warning restore CA1032, CA1064
}
