using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Profiles;

/// <summary>
/// <see cref="IProfileStore"/> on a JSON file, <c>profiles.json</c> in
/// <see cref="AppPaths.SettingsDirectory"/> (SPEC 8.1).
/// </summary>
/// <remarks>
/// <para>The file is read on first use and kept in memory; every change rewrites it
/// atomically (temporary file, then rename). All access is serialised by one lock.</para>
/// <para>A file that cannot be read, does not parse, comes from a newer schema version or
/// holds an invalid profile is never overwritten: every call fails with
/// <see cref="ErrorCode.Internal"/> and a message saying what is wrong, until the user
/// fixes or moves the file. Reading is retried on the next call.</para>
/// </remarks>
internal sealed class JsonProfileStore : IProfileStore, IDisposable
{
    public const string FileName = "profiles.json";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<Profile>? _profiles;

    public JsonProfileStore(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        FilePath = Path.Combine(paths.SettingsDirectory, FileName);
    }

    public event EventHandler? Changed;

    public string FilePath { get; }

    public async Task<IReadOnlyList<Profile>> ListAsync(CancellationToken cancellationToken = default)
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

    public async Task<Profile?> FindAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var profiles = await LoadAsync(cancellationToken).ConfigureAwait(false);
            return profiles.Find(p => NamesEqual(p.Name, name));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(Profile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.Description is null)
        {
            profile = profile with { Description = string.Empty };
        }

        ProfileValidator.Validate(profile);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await LoadAsync(cancellationToken).ConfigureAwait(false);
            if (current.Exists(p => p.Id != profile.Id && NamesEqual(p.Name, profile.Name)))
            {
                throw ProfileValidator.Usage($"A profile named '{profile.Name}' already exists.");
            }

            var next = current.Where(p => p.Id != profile.Id).Append(profile).ToList();
            Sort(next);
            await WriteAsync(next, cancellationToken).ConfigureAwait(false);
            _profiles = next;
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
            if (!current.Exists(p => p.Id == id))
            {
                return;
            }

            var next = current.Where(p => p.Id != id).ToList();
            await WriteAsync(next, cancellationToken).ConfigureAwait(false);
            _profiles = next;
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => _gate.Dispose();

    private static bool NamesEqual(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void Sort(List<Profile> profiles) =>
        profiles.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));

    /// <summary>Returns the in-memory list, reading the file the first time. Caller holds the lock.</summary>
    private async Task<List<Profile>> LoadAsync(CancellationToken cancellationToken)
    {
        if (_profiles is not null)
        {
            return _profiles;
        }

        if (!File.Exists(FilePath))
        {
            return _profiles = [];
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

        ProfilesFileDto? file;
        try
        {
            file = JsonSerializer.Deserialize(bytes, ProfilesJsonContext.Default.ProfilesFileDto);
        }
        catch (JsonException ex)
        {
            // JsonException messages give the position, not the content; the content has no
            // passwords anyway, but the message below does not need it.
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

        if (file.SchemaVersion > ProfilesFileDto.CurrentSchemaVersion)
        {
            throw Unreadable($"it was written by a newer version of local-mcp (schema version {file.SchemaVersion}, this version reads {ProfilesFileDto.CurrentSchemaVersion})", null);
        }

        var profiles = new List<Profile>();
        var index = 0;
        foreach (var dto in file.Profiles ?? [])
        {
            index++;
            if (dto is null)
            {
                throw Unreadable($"profile {index} is null", null);
            }

            var profile = dto.ToProfile(out var missing)
                ?? throw Unreadable($"profile {index} has no '{missing}'", null);

            try
            {
                ProfileValidator.Validate(profile);
            }
            catch (LocalMcpException ex)
            {
                throw Unreadable($"profile {index} is invalid: {ex.Message}", null);
            }

            if (profiles.Exists(p => p.Id == profile.Id))
            {
                throw Unreadable($"profile {index} has the same id as an earlier one", null);
            }

            if (profiles.Exists(p => NamesEqual(p.Name, profile.Name)))
            {
                throw Unreadable($"profile {index} has the same name as an earlier one ('{profile.Name}')", null);
            }

            profiles.Add(profile);
        }

        Sort(profiles);
        return _profiles = profiles;
    }

    private async Task WriteAsync(List<Profile> profiles, CancellationToken cancellationToken)
    {
        var file = new ProfilesFileDto
        {
            SchemaVersion = ProfilesFileDto.CurrentSchemaVersion,
            Profiles = profiles.Select(ProfileDto.From).ToList(),
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(file, ProfilesJsonContext.Default.ProfilesFileDto);

        try
        {
            await AtomicFile.WriteAllBytesAsync(FilePath, bytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LocalMcpException(
                ErrorCode.Internal,
                $"The profiles file '{FilePath}' could not be saved: {ex.Message}",
                ex);
        }
    }

    private LocalMcpException Unreadable(string reason, Exception? inner) => new(
        ErrorCode.Internal,
        $"The profiles file '{FilePath}' cannot be used: {reason}. It has been left unchanged; fix or move it, then try again.",
        inner);
}
