using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Apis;

/// <summary>
/// <see cref="IApiSourceStore"/> on a JSON file, <c>api-sources.json</c> in
/// <see cref="AppPaths.SettingsDirectory"/> next to <c>profiles.json</c> (PLAN 7g).
/// </summary>
/// <remarks>
/// <para>The same rules as the profile store: the file is read on first use and kept in
/// memory; every change rewrites it atomically (temporary file, then rename); all access is
/// serialised by one lock.</para>
/// <para>A file that cannot be read, does not parse, comes from a newer schema version or holds
/// an invalid source is never overwritten: every call fails with <see cref="ErrorCode.Internal"/>
/// and a message saying what is wrong, until the user fixes or moves the file. Reading is
/// retried on the next call.</para>
/// <para>API sources and profiles share one set of names (PLAN 7g), so a save also checks
/// <see cref="IProfileStore"/>.</para>
/// </remarks>
internal sealed class JsonApiSourceStore : IApiSourceStore, IDisposable
{
    public const string FileName = "api-sources.json";

    private readonly IProfileStore _profiles;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<ApiSource>? _sources;

    public JsonApiSourceStore(AppPaths paths, IProfileStore profiles)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(profiles);
        FilePath = Path.Combine(paths.SettingsDirectory, FileName);
        _profiles = profiles;
    }

    public event EventHandler? Changed;

    public string FilePath { get; }

    public async Task<IReadOnlyList<ApiSource>> ListAsync(CancellationToken cancellationToken = default)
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

    public async Task<ApiSource?> FindAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var sources = await LoadAsync(cancellationToken).ConfigureAwait(false);
            return sources.Find(s => NamesEqual(s.Name, name));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(ApiSource source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        source = Normalized(source);
        ApiSourceValidator.Validate(source);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await LoadAsync(cancellationToken).ConfigureAwait(false);
            if (current.Exists(s => s.Id != source.Id && NamesEqual(s.Name, source.Name)))
            {
                throw CoreText.Error(ErrorCode.Usage, "ApiSource.NameTaken", source.Name);
            }

            if (await _profiles.FindAsync(source.Name, cancellationToken).ConfigureAwait(false) is { } profile && profile.Id != source.Id)
            {
                throw CoreText.Error(ErrorCode.Usage, "ApiSource.NameTakenByProfile", profile.Name);
            }

            var next = current.Where(s => s.Id != source.Id).Append(source).ToList();
            Sort(next);
            await WriteAsync(next, cancellationToken).ConfigureAwait(false);
            _sources = next;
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
            _sources = next;
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => _gate.Dispose();

    /// <summary>Null collections and description replaced by empty ones, so the rest of the code never sees null.</summary>
    private static ApiSource Normalized(ApiSource source) => source with
    {
        Description = source.Description ?? string.Empty,
        Auth = source.Auth ?? new ApiAuth(),
        AllowedPaths = source.AllowedPaths ?? [],
        ReadPostPaths = source.ReadPostPaths ?? [],
        DefaultHeaders = source.DefaultHeaders ?? new Dictionary<string, string>(),
        AllowedRequestHeaders = source.AllowedRequestHeaders ?? [],
        OpenApiUrl = string.IsNullOrWhiteSpace(source.OpenApiUrl) ? null : source.OpenApiUrl.Trim(),
    };

    private static bool NamesEqual(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void Sort(List<ApiSource> sources) =>
        sources.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));

    /// <summary>Returns the in-memory list, reading the file the first time. Caller holds the lock.</summary>
    private async Task<List<ApiSource>> LoadAsync(CancellationToken cancellationToken)
    {
        if (_sources is not null)
        {
            return _sources;
        }

        if (!File.Exists(FilePath))
        {
            return _sources = [];
        }

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(FilePath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Unreadable(CoreText.Message("StoreFile.CouldNotOpen"), ex);
        }

        ApiSourcesFileDto? file;
        try
        {
            file = JsonSerializer.Deserialize(bytes, ApiSourcesJsonContext.Default.ApiSourcesFileDto);
        }
        catch (JsonException ex)
        {
            throw Unreadable(ex.LineNumber is { } line ? CoreText.Message("StoreFile.NotJsonAtLine", line + 1) : CoreText.Message("StoreFile.NotJson"), null);
        }

        if (file is null)
        {
            throw Unreadable(CoreText.Message("StoreFile.Empty"), null);
        }

        if (file.SchemaVersion <= 0)
        {
            throw Unreadable(CoreText.Message("StoreFile.NoSchemaVersion"), null);
        }

        if (file.SchemaVersion > ApiSourcesFileDto.CurrentSchemaVersion)
        {
            throw Unreadable(CoreText.Message("StoreFile.Newer", file.SchemaVersion, ApiSourcesFileDto.CurrentSchemaVersion), null);
        }

        var sources = new List<ApiSource>();
        var index = 0;
        foreach (var dto in file.Sources ?? [])
        {
            index++;
            if (dto is null)
            {
                throw Unreadable(CoreText.Message("ApiSource.EntryNull", index), null);
            }

            var source = dto.ToSource(out var missing)
                ?? throw Unreadable(CoreText.Message("ApiSource.EntryMissing", index, missing), null);
            source = Normalized(source);

            try
            {
                ApiSourceValidator.Validate(source);
            }
            catch (LocalMcpException ex)
            {
                throw Unreadable(CoreText.Message("ApiSource.EntryInvalid", index, ex.Message), null);
            }

            if (sources.Exists(s => s.Id == source.Id))
            {
                throw Unreadable(CoreText.Message("ApiSource.EntrySameId", index), null);
            }

            if (sources.Exists(s => NamesEqual(s.Name, source.Name)))
            {
                throw Unreadable(CoreText.Message("ApiSource.EntrySameName", index, source.Name), null);
            }

            sources.Add(source);
        }

        Sort(sources);
        return _sources = sources;
    }

    private async Task WriteAsync(List<ApiSource> sources, CancellationToken cancellationToken)
    {
        var file = new ApiSourcesFileDto
        {
            SchemaVersion = ApiSourcesFileDto.CurrentSchemaVersion,
            Sources = sources.Select(ApiSourceDto.From).ToList()!,
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(file, ApiSourcesJsonContext.Default.ApiSourcesFileDto);

        try
        {
            await AtomicFile.WriteAllBytesAsync(FilePath, bytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw CoreText.Error(ErrorCode.Internal, ex, "ApiSource.FileNotSaved", FilePath, ex.Message);
        }
    }

    private LocalMcpException Unreadable(string reason, Exception? inner) =>
        CoreText.Error(ErrorCode.Internal, inner, "ApiSource.FileUnusable", FilePath, reason);
}
