using System.Text.Json;
using System.Text.Json.Serialization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Policy;

/// <summary>
/// <see cref="IClientPolicyStore"/> on a JSON file, <c>client-policies.json</c> in
/// <see cref="AppPaths.SettingsDirectory"/> (decision 0001, 4.6). Writes are atomic.
/// </summary>
/// <remarks>
/// <para>A missing file means no policies: every remote client gets
/// <see cref="ClientPolicy.RemoteDefault"/>.</para>
/// <para>The store fails closed. A file that cannot be read, does not parse, comes from a newer
/// schema version or holds invalid values is never overwritten: <see cref="Get"/> returns
/// <see cref="ClientPolicy.RemoteDefault"/> for every client (nothing allowed),
/// <see cref="Problem"/> says why, and <see cref="SaveAsync"/> and <see cref="RemoveAsync"/>
/// read the file again first and fail with <see cref="ErrorCode.Internal"/> while it is still
/// unusable.</para>
/// <para><see cref="Get"/> is called on every tool call of a remote session, so it answers
/// from memory; the file is read once and then only by a save or remove.</para>
/// </remarks>
internal sealed class JsonClientPolicyStore : IClientPolicyStore, IDisposable
{
    public const string FileName = "client-policies.json";

    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private Dictionary<Guid, ClientPolicy>? _policies;
    private string? _problem;

    public JsonClientPolicyStore(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        FilePath = Path.Combine(paths.SettingsDirectory, FileName);
    }

    public event EventHandler? Changed;

    public string FilePath { get; }

    /// <summary>Why the stored file is not in use (every remote client then gets nothing), or null.</summary>
    public string? Problem
    {
        get
        {
            lock (_lock)
            {
                EnsureLoaded();
                return _problem is null
                    ? null
                    : $"The client policy file '{FilePath}' {_problem}, so remote clients are allowed nothing. The file is left unchanged; fix or move it, then save again.";
            }
        }
    }

    public ClientPolicy Get(Guid principalId)
    {
        lock (_lock)
        {
            EnsureLoaded();
            return _policies!.TryGetValue(principalId, out var policy) ? policy : ClientPolicy.RemoteDefault;
        }
    }

    public async Task SaveAsync(Guid principalId, ClientPolicy policy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (principalId == Guid.Empty)
        {
            throw new LocalMcpException(ErrorCode.Usage, "A client policy needs the client's id.");
        }

        var errors = ClientPolicyRules.Check(policy);
        if (errors.Count > 0)
        {
            throw new LocalMcpException(ErrorCode.Usage, string.Join(" ", errors));
        }

        var copy = policy with { AllowedProfiles = [.. policy.AllowedProfiles] };
        await UpdateAsync(
            policies =>
            {
                policies[principalId] = copy;
                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public Task RemoveAsync(Guid principalId, CancellationToken cancellationToken = default) =>
        UpdateAsync(policies => policies.Remove(principalId), cancellationToken);

    public void Dispose() => _saveGate.Dispose();

    /// <summary>
    /// Applies <paramref name="change"/> to a copy of the stored policies and writes the file when
    /// it reports a change; raises <see cref="Changed"/> after a write.
    /// </summary>
    private async Task UpdateAsync(Func<Dictionary<Guid, ClientPolicy>, bool> change, CancellationToken cancellationToken)
    {
        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Dictionary<Guid, ClientPolicy> next;
        try
        {
            lock (_lock)
            {
                Reload();
                if (_problem is not null)
                {
                    throw new LocalMcpException(
                        ErrorCode.Internal,
                        $"The client policy file '{FilePath}' {_problem}. It has been left unchanged; fix or move it, then save again.");
                }

                next = new Dictionary<Guid, ClientPolicy>(_policies!);
            }

            if (!change(next))
            {
                return;
            }

            var bytes = JsonSerializer.SerializeToUtf8Bytes(ClientPoliciesFileDto.From(next), ClientPolicyJsonContext.Default.ClientPoliciesFileDto);
            try
            {
                await AtomicFile.WriteAllBytesAsync(FilePath, bytes, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new LocalMcpException(ErrorCode.Internal, $"The client policy file '{FilePath}' could not be saved: {ex.Message}", ex);
            }

            lock (_lock)
            {
                _policies = next;
                _problem = null;
            }
        }
        finally
        {
            _saveGate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void EnsureLoaded()
    {
        if (_policies is null)
        {
            Reload();
        }
    }

    private void Reload()
    {
        if (!File.Exists(FilePath))
        {
            (_policies, _problem) = ([], null);
            return;
        }

        try
        {
            (_policies, _problem) = (Read(), null);
        }
        catch (UnusableFileException ex)
        {
            // Fail closed: no stored policy applies, so every remote client gets the default (nothing).
            (_policies, _problem) = ([], ex.Message);
        }
    }

    private Dictionary<Guid, ClientPolicy> Read()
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

        ClientPoliciesFileDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize(bytes, ClientPolicyJsonContext.Default.ClientPoliciesFileDto);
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

        if (dto.SchemaVersion > ClientPoliciesFileDto.CurrentSchemaVersion)
        {
            throw new UnusableFileException(
                $"was written by a newer version of local-mcp (schema version {dto.SchemaVersion}, this version reads {ClientPoliciesFileDto.CurrentSchemaVersion})");
        }

        var policies = new Dictionary<Guid, ClientPolicy>();
        foreach (var client in dto.Clients ?? [])
        {
            if (client is null || client.PrincipalId == Guid.Empty)
            {
                throw new UnusableFileException("has a client without a principalId");
            }

            ClientPolicy policy;
            try
            {
                policy = client.ToPolicy();
            }
            catch (ArgumentException)
            {
                throw new UnusableFileException($"holds an invalid time cap for client {client.PrincipalId}");
            }

            var errors = ClientPolicyRules.Check(policy);
            if (errors.Count > 0)
            {
                throw new UnusableFileException($"holds invalid values for client {client.PrincipalId}: {string.Join(" ", errors)}");
            }

            if (!policies.TryAdd(client.PrincipalId, policy))
            {
                throw new UnusableFileException($"lists client {client.PrincipalId} twice");
            }
        }

        return policies;
    }

#pragma warning disable CA1032, CA1064 // Private control-flow exception, never leaves this class.
    private sealed class UnusableFileException(string message) : Exception(message);
#pragma warning restore CA1032, CA1064
}

/// <summary>On-disk shape of <c>client-policies.json</c>.</summary>
internal sealed class ClientPoliciesFileDto
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; }

    public List<ClientPolicyDto?>? Clients { get; set; }

    public static ClientPoliciesFileDto From(IReadOnlyDictionary<Guid, ClientPolicy> policies) => new()
    {
        SchemaVersion = CurrentSchemaVersion,
        Clients = policies.OrderBy(p => p.Key).Select(p => (ClientPolicyDto?)ClientPolicyDto.From(p.Key, p.Value)).ToList(),
    };
}

/// <summary>
/// One client's policy on disk. A missing value takes the restrictive default: nothing allowed,
/// and a missing <see cref="TimeoutSeconds"/> is the default time cap; only an explicit
/// <c>null</c> removes the time cap.
/// </summary>
internal sealed class ClientPolicyDto
{
    public Guid PrincipalId { get; set; }

    public List<string>? AllowedProfiles { get; set; }

    public bool AllowWrites { get; set; }

    public bool ReadSharedFolders { get; set; }

    public int? MaxRows { get; set; }

    public long? MaxBytes { get; set; }

    public double? TimeoutSeconds { get; set; } = ClientPolicy.RemoteDefault.Timeout?.TotalSeconds;

    public static ClientPolicyDto From(Guid principalId, ClientPolicy policy) => new()
    {
        PrincipalId = principalId,
        AllowedProfiles = [.. policy.AllowedProfiles],
        AllowWrites = policy.AllowWrites,
        ReadSharedFolders = policy.ReadSharedFolders,
        MaxRows = policy.MaxRows,
        MaxBytes = policy.MaxBytes,
        TimeoutSeconds = policy.Timeout?.TotalSeconds,
    };

    /// <exception cref="ArgumentException">The time cap is not a usable number of seconds.</exception>
    public ClientPolicy ToPolicy() => new()
    {
        AllowedProfiles = [.. AllowedProfiles ?? []],
        AllowWrites = AllowWrites,
        ReadSharedFolders = ReadSharedFolders,
        MaxRows = MaxRows,
        MaxBytes = MaxBytes,
        Timeout = TimeoutSeconds is { } seconds ? Seconds(seconds) : null,
    };

    private static TimeSpan Seconds(double seconds)
    {
        // Far outside what the rules accept, but must not overflow before they can say so.
        if (!double.IsFinite(seconds) || Math.Abs(seconds) > 1e9)
        {
            throw new ArgumentException("Not a usable number of seconds.", nameof(seconds));
        }

        return TimeSpan.FromSeconds(seconds);
    }
}

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(ClientPoliciesFileDto))]
internal sealed partial class ClientPolicyJsonContext : JsonSerializerContext;
