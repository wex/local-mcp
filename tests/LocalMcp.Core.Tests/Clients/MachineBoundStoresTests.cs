using System.Security.Cryptography;
using System.Text;
using LocalMcp.Core.Clients;
using LocalMcp.Core.Clients.OAuth;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Policy;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Tunnels;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.Core.Tests.Clients;

/// <summary>
/// Where the stores bound to one Windows account on one computer keep their files (PLAN 7j,
/// WP 12B): in an installed copy exactly where they have always been, in a portable copy only
/// under <c>project\machine\&lt;id&gt;\</c>, which another account or computer does not see.
/// The file names are written out here on purpose: they are what users have on disk.
/// </summary>
public sealed class MachineBoundStoresTests : IDisposable
{
    private const string Secret = "Tr0ub4dor&3-profile";
    private const string KeySecret = "client-key-pass";
    private const string NgrokToken = "2abcDEF_ngrok-authtoken";
    private const string CloudflareToken = "cf-run-token";
    private const string Resource = "https://mcp.example.test/mcp";
    private const string OAuthClientId = "https://chatgpt.com/oauth/client.json";
    private const string OAuthRedirect = "https://chatgpt.com/connector_platform_oauth_redirect";

    private static readonly string[] SettingsFileNames =
    [
        "client-policies.json",
        "http-transport.json",
        "remote-access.json",
        "tunnel.json",
    ];

    private static readonly HttpTransportOptions HttpOn = new() { Enabled = true, Port = 50123 };

    private static readonly RemoteAccessOptions RemoteOn = new()
    {
        Enabled = true,
        Port = 50124,
        PublicBaseUrl = "https://quiet-fox.ngrok-free.app",
    };

    private static readonly TunnelOptions TunnelOn = new() { Provider = TunnelProvider.Ngrok, NgrokDomain = "quiet-fox.ngrok-free.app" };

    private static readonly ClientPolicy Policy = new() { AllowedProfiles = ["sales"], ReadSharedFolders = true };

    private readonly string _root = Path.Combine(Path.GetTempPath(), "local-mcp-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 22, 9, 30, 15, TimeSpan.Zero));
    private readonly Guid _profile = Guid.NewGuid();
    private readonly Guid _principal = Guid.NewGuid();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Settings => Path.Combine(_root, "Roaming", "local-mcp");

    private string Data => Path.Combine(_root, "Local", "local-mcp");

    private AppPaths Installed => new(Settings, Data);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    private static void RequireWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI exists only on Windows.");

    private AppPaths Portable(string machineId) => AppPaths.ForPortable(_root, machineId);

    private string MachineFolder(string machineId) => Path.Combine(_root, "project", "machine", machineId);

    [Fact]
    public void An_installed_copy_keeps_every_file_where_it_has_always_been()
    {
        var paths = Installed;
        Assert.Equal(Settings, paths.MachineDirectory);
        using var stores = new Stores(paths, _time);

        AssertPaths(stores, Settings);
    }

    [Fact]
    public void A_portable_copy_keeps_every_file_in_its_machine_folder()
    {
        using var stores = new Stores(Portable("id-a"), _time);

        AssertPaths(stores, Path.Combine(_root, "project", "machine", "id-a"));
    }

    [Fact]
    public async Task An_installed_copy_writes_its_settings_files_into_the_settings_folder()
    {
        using var stores = new Stores(Installed, _time);

        await SaveSettingsAsync(stores);

        Assert.Equal(SettingsFileNames, FilesUnder(Settings));
        Assert.False(Directory.Exists(Data));
        Assert.Equal(["Roaming"], Directory.GetFileSystemEntries(_root).Select(Path.GetFileName));
    }

    [Fact]
    public async Task An_installed_copy_writes_its_protected_files_into_the_settings_folder()
    {
        RequireWindows();
        using var stores = new Stores(Installed, _time);

        await SaveSettingsAsync(stores);
        await SaveProtectedAsync(stores);

        Assert.Equal(AllFileNames(), FilesUnder(Settings));
        Assert.False(Directory.Exists(Data));
        Assert.Equal(["Roaming"], Directory.GetFileSystemEntries(_root).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_portable_copy_writes_its_settings_files_only_into_its_machine_folder()
    {
        using var stores = new Stores(Portable("id-a"), _time);

        await SaveSettingsAsync(stores);

        Assert.Equal(SettingsFileNames, FilesUnder(MachineFolder("id-a")));
        AssertOnlyMachineFolders("id-a");
    }

    [Fact]
    public async Task A_portable_copy_writes_its_protected_files_only_into_its_machine_folder()
    {
        RequireWindows();
        using var stores = new Stores(Portable("id-a"), _time);

        await SaveSettingsAsync(stores);
        await SaveProtectedAsync(stores);

        Assert.Equal(AllFileNames(), FilesUnder(MachineFolder("id-a")));
        AssertOnlyMachineFolders("id-a");
    }

    [Fact]
    public void Without_a_machine_folder_the_settings_are_the_defaults_and_nothing_is_created()
    {
        using var stores = new Stores(Portable("id-a"), _time);

        AssertDefaultSettings(stores);

        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public async Task Without_a_machine_folder_there_are_no_secrets_tokens_or_grants_and_nothing_is_created()
    {
        RequireWindows();
        using var stores = new Stores(Portable("id-a"), _time);

        await AssertNothingProtectedAsync(stores, new Protected("lmcp_" + new string('A', 43), "lmcp_at_" + new string('A', 43)));

        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public async Task Another_machine_id_sees_none_of_the_settings_and_the_first_finds_its_own_again()
    {
        using (var first = new Stores(Portable("id-a"), _time))
        {
            await SaveSettingsAsync(first);
        }

        using (var other = new Stores(Portable("id-b"), _time))
        {
            AssertDefaultSettings(other);
            Assert.False(Directory.Exists(MachineFolder("id-b")));

            // What the other computer saves is its own and changes nothing for the first.
            await other.Http.SaveAsync(new HttpTransportOptions { Enabled = true, Port = 50200 }, Ct);
            Assert.Equal(["http-transport.json"], FilesUnder(MachineFolder("id-b")));
        }

        using var back = new Stores(Portable("id-a"), _time);
        AssertSavedSettings(back);
        Assert.Equal(SettingsFileNames, FilesUnder(MachineFolder("id-a")));
        AssertOnlyMachineFolders("id-a", "id-b");
    }

    [Fact]
    public async Task Another_machine_id_sees_no_secret_token_or_grant_and_the_first_finds_its_own_again()
    {
        RequireWindows();
        Protected saved;
        using (var first = new Stores(Portable("id-a"), _time))
        {
            await SaveSettingsAsync(first);
            saved = await SaveProtectedAsync(first);
        }

        using (var other = new Stores(Portable("id-b"), _time))
        {
            AssertDefaultSettings(other);
            await AssertNothingProtectedAsync(other, saved);
            Assert.False(Directory.Exists(MachineFolder("id-b")));
        }

        using var back = new Stores(Portable("id-a"), _time);
        AssertSavedSettings(back);
        Assert.Equal(Secret, await back.Secrets.GetAsync(_profile, SecretKind.Password, Ct));
        Assert.Equal(KeySecret, await back.Secrets.GetAsync(_profile, SecretKind.ClientKeyPassword, Ct));
        Assert.Equal(NgrokToken, await back.TunnelSecrets.GetAsync(TunnelSecretKind.NgrokAuthtoken, Ct));
        Assert.Equal(CloudflareToken, await back.TunnelSecrets.GetAsync(TunnelSecretKind.CloudflareRunToken, Ct));
        Assert.Equal("vscode", (await back.Tokens.VerifyAsync(saved.ClientToken, Ct))?.Label);
        Assert.Equal("chatgpt", Assert.Single(await back.OAuth.ListAsync(Ct)).Label);
        Assert.NotNull(await back.OAuth.ValidateAccessTokenAsync(saved.AccessToken, Resource, Ct));
        Assert.Equal(AllFileNames(), FilesUnder(MachineFolder("id-a")));
        AssertOnlyMachineFolders("id-a");
    }

    /// <summary>
    /// As when a machine folder was made by another account, or by this one before Windows was
    /// installed again: the blobs are real DPAPI blobs that this store cannot open.
    /// </summary>
    [Fact]
    public async Task A_blob_that_cannot_be_decrypted_is_reported_and_left_as_it_is()
    {
        RequireWindows();
        using var stores = new Stores(Portable("id-a"), _time);
        var blob = ForeignBlob();
        string[] files =
        [
            stores.Secrets.PathFor(_profile, SecretKind.Password),
            stores.Secrets.PathFor(_profile, SecretKind.ClientKeyPassword),
            stores.TunnelSecrets.PathFor(TunnelSecretKind.NgrokAuthtoken),
            stores.Tokens.FilePath,
            stores.OAuth.FilePath,
        ];
        foreach (var file in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllBytesAsync(file, blob, Ct);
        }

        var password = await Assert.ThrowsAsync<LocalMcpException>(() => stores.Secrets.GetAsync(_profile, SecretKind.Password, Ct));
        Assert.Equal(ErrorCode.ConnectionFailed, password.Code);
        Assert.Contains("Enter the password again", password.Message, StringComparison.Ordinal);
        var key = await Assert.ThrowsAsync<LocalMcpException>(() => stores.Secrets.GetAsync(_profile, SecretKind.ClientKeyPassword, Ct));
        Assert.Equal(ErrorCode.ConnectionFailed, key.Code);
        var tunnel = await Assert.ThrowsAsync<LocalMcpException>(() => stores.TunnelSecrets.GetAsync(TunnelSecretKind.NgrokAuthtoken, Ct));
        Assert.Equal(ErrorCode.ConnectionFailed, tunnel.Code);

        var tokens = await Assert.ThrowsAsync<LocalMcpException>(() => stores.Tokens.ListAsync(Ct));
        Assert.Equal(ErrorCode.Internal, tokens.Code);
        Assert.Contains(stores.Tokens.FilePath, tokens.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<LocalMcpException>(() => stores.Tokens.CreateAsync("vscode", Ct));
        await Assert.ThrowsAsync<LocalMcpException>(() => stores.Tokens.VerifyAsync("lmcp_x", Ct));

        var grants = await Assert.ThrowsAsync<LocalMcpException>(() => stores.OAuth.ListAsync(Ct));
        Assert.Equal(ErrorCode.Internal, grants.Code);
        Assert.Contains(stores.OAuth.FilePath, grants.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<LocalMcpException>(() => stores.OAuth.RegisterAsync("x", [OAuthRedirect], OAuthClientAuthMethod.None, Ct));
        await Assert.ThrowsAsync<LocalMcpException>(() => stores.OAuth.ApproveAsync(OAuthClientId, "ChatGPT", OAuthRedirect, "chatgpt", Policy, Ct));

        foreach (var file in files)
        {
            Assert.Equal(blob, await File.ReadAllBytesAsync(file, Ct));
        }

        // Nothing was written next to them either (the refused approval saved no policy).
        Assert.Equal(files.Length, FilesUnder(MachineFolder("id-a")).Length);
        AssertOnlyMachineFolders("id-a");
    }

    private static void AssertPaths(Stores stores, string folder)
    {
        var id = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
        Assert.Equal(Path.Combine(folder, "client-tokens.dat"), stores.Tokens.FilePath);
        Assert.Equal(Path.Combine(folder, "http-transport.json"), stores.Http.FilePath);
        Assert.Equal(Path.Combine(folder, "remote-access.json"), stores.Remote.FilePath);
        Assert.Equal(Path.Combine(folder, "oauth-grants.dat"), stores.OAuth.FilePath);
        Assert.Equal(Path.Combine(folder, "client-policies.json"), stores.Policies.FilePath);
        Assert.Equal(Path.Combine(folder, "tunnel.json"), stores.Tunnel.FilePath);
        Assert.Equal(Path.Combine(folder, "secrets"), stores.Secrets.SecretsDirectory);
        Assert.Equal(Path.Combine(folder, "secrets", "0f8fad5b-d9cb-469f-a165-70867728950e.secret"), stores.Secrets.PathFor(id));
        Assert.Equal(Path.Combine(folder, "secrets", "0f8fad5b-d9cb-469f-a165-70867728950e.secret"), stores.Secrets.PathFor(id, SecretKind.Password));
        Assert.Equal(Path.Combine(folder, "secrets", "0f8fad5b-d9cb-469f-a165-70867728950e.client-key.secret"), stores.Secrets.PathFor(id, SecretKind.ClientKeyPassword));
        Assert.Equal(Path.Combine(folder, "secrets"), stores.TunnelSecrets.SecretsDirectory);
        Assert.Equal(Path.Combine(folder, "secrets", "tunnel-ngrok.secret"), stores.TunnelSecrets.PathFor(TunnelSecretKind.NgrokAuthtoken));
        Assert.Equal(Path.Combine(folder, "secrets", "tunnel-cloudflare.secret"), stores.TunnelSecrets.PathFor(TunnelSecretKind.CloudflareRunToken));
    }

    private static void AssertDefaultSettings(Stores stores)
    {
        Assert.Equal(new HttpTransportOptions(), stores.Http.Current);
        Assert.False(stores.Http.Current.Enabled);
        Assert.Null(stores.Http.Problem);
        Assert.False(stores.Remote.Current.Enabled);
        Assert.Null(stores.Remote.Current.PublicBaseUrl);
        Assert.Null(stores.Remote.Problem);
        Assert.Equal(new TunnelOptions(), stores.Tunnel.Current);
        Assert.Null(stores.Tunnel.Problem);
        Assert.Null(stores.Policies.Problem);
    }

    /// <summary>Like <see cref="AssertDefaultSettings"/>, and no client has a policy.</summary>
    private void AssertNoPolicy(Stores stores) => Assert.Same(ClientPolicy.RemoteDefault, stores.Policies.Get(_principal));

    private void AssertSavedSettings(Stores stores)
    {
        Assert.Equal(HttpOn, stores.Http.Current);
        Assert.True(stores.Remote.Current.Enabled);
        Assert.Equal(RemoteOn.Port, stores.Remote.Current.Port);
        Assert.Equal(RemoteOn.PublicBaseUrl, stores.Remote.Current.PublicBaseUrl);
        Assert.Equal(TunnelOn, stores.Tunnel.Current);
        var policy = stores.Policies.Get(_principal);
        Assert.Equal(Policy.AllowedProfiles, policy.AllowedProfiles);
        Assert.True(policy.ReadSharedFolders);
    }

    private async Task SaveSettingsAsync(Stores stores)
    {
        await stores.Http.SaveAsync(HttpOn, Ct);
        await stores.Remote.SaveAsync(RemoteOn, Ct);
        await stores.Tunnel.SaveAsync(TunnelOn, Ct);
        await stores.Policies.SaveAsync(_principal, Policy, Ct);
    }

    private async Task<Protected> SaveProtectedAsync(Stores stores)
    {
        await stores.Secrets.SetAsync(_profile, SecretKind.Password, Secret, Ct);
        await stores.Secrets.SetAsync(_profile, SecretKind.ClientKeyPassword, KeySecret, Ct);
        await stores.TunnelSecrets.SetAsync(TunnelSecretKind.NgrokAuthtoken, NgrokToken, Ct);
        await stores.TunnelSecrets.SetAsync(TunnelSecretKind.CloudflareRunToken, CloudflareToken, Ct);
        var token = await stores.Tokens.CreateAsync("vscode", Ct);
        var client = await stores.OAuth.ApproveAsync(OAuthClientId, "ChatGPT", OAuthRedirect, "chatgpt", Policy, Ct);
        var tokens = await stores.OAuth.IssueAsync(client.Id, OAuthClientId, Resource, Ct);
        Assert.NotNull(tokens);
        return new Protected(token.Value, tokens.AccessToken);
    }

    private async Task AssertNothingProtectedAsync(Stores stores, Protected fromElsewhere)
    {
        AssertNoPolicy(stores);
        Assert.Null(await stores.Secrets.GetAsync(_profile, SecretKind.Password, Ct));
        Assert.Null(await stores.Secrets.GetAsync(_profile, SecretKind.ClientKeyPassword, Ct));
        Assert.Equal(ProfileSecrets.None, await ((ISecretStore)stores.Secrets).GetAllAsync(_profile, Ct));
        foreach (var kind in Enum.GetValues<TunnelSecretKind>())
        {
            Assert.False(await stores.TunnelSecrets.HasAsync(kind, Ct));
            Assert.Null(await stores.TunnelSecrets.GetAsync(kind, Ct));
        }

        Assert.Empty(await stores.Tokens.ListAsync(Ct));
        Assert.Null(await stores.Tokens.VerifyAsync(fromElsewhere.ClientToken, Ct));
        Assert.Empty(await stores.OAuth.ListAsync(Ct));
        Assert.Null(await stores.OAuth.ValidateAccessTokenAsync(fromElsewhere.AccessToken, Resource, Ct));
        Assert.Null(await stores.OAuth.FindRegistrationAsync(OAuthClientId, Ct));

        // Removing what is not there creates nothing either.
        await stores.Secrets.RemoveAsync(_profile, Ct);
        await stores.TunnelSecrets.RemoveAsync(TunnelSecretKind.NgrokAuthtoken, Ct);
    }

    /// <summary>The names every store writes, relative to the folder they share.</summary>
    private string[] AllFileNames() =>
    [
        "client-policies.json",
        "client-tokens.dat",
        "http-transport.json",
        "oauth-grants.dat",
        "remote-access.json",
        Path.Combine("secrets", _profile.ToString("D") + ".client-key.secret"),
        Path.Combine("secrets", _profile.ToString("D") + ".secret"),
        Path.Combine("secrets", "tunnel-cloudflare.secret"),
        Path.Combine("secrets", "tunnel-ngrok.secret"),
        "tunnel.json",
    ];

    /// <summary>Every file under <paramref name="folder"/>, relative to it, in ordinal order.</summary>
    private static string[] FilesUnder(string folder) =>
        Directory.Exists(folder)
            ? [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(folder, file))
                .Order(StringComparer.Ordinal)]
            : [];

    /// <summary>
    /// The portable root holds nothing but <c>project\machine\&lt;id&gt;\</c> for the given ids:
    /// no <c>project\settings\</c> and no file anywhere else.
    /// </summary>
    private void AssertOnlyMachineFolders(params string[] machineIds)
    {
        var project = Path.Combine(_root, "project");
        Assert.False(Directory.Exists(Path.Combine(project, "settings")));
        Assert.Equal(["project"], Directory.GetFileSystemEntries(_root).Select(Path.GetFileName));
        Assert.Equal(["machine"], Directory.GetFileSystemEntries(project).Select(Path.GetFileName));
        Assert.Equal(
            machineIds.Order(StringComparer.Ordinal),
            Directory.GetFileSystemEntries(Path.Combine(project, "machine")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    /// <summary>A format byte and a DPAPI blob of this account that none of the stores can open (it has another entropy).</summary>
    private static byte[] ForeignBlob()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }

        var blob = ProtectedData.Protect(Encoding.UTF8.GetBytes("made elsewhere"), "local-mcp/tests/elsewhere"u8.ToArray(), DataProtectionScope.CurrentUser);
        return [1, .. blob];
    }

    /// <summary>Values that were handed out once and are stored only as hashes.</summary>
    private sealed record Protected(string ClientToken, string AccessToken);

    /// <summary>Every machine-bound store over one <see cref="AppPaths"/>, wired as the app wires them.</summary>
    private sealed class Stores : IDisposable
    {
        public Stores(AppPaths paths, TimeProvider time)
        {
            Secrets = new DpapiSecretStore(paths);
            TunnelSecrets = new DpapiTunnelSecrets(paths);
            Tokens = new DpapiClientTokenStore(paths, time);
            Http = new JsonHttpTransportSettings(paths);
            Remote = new JsonRemoteAccessSettings(paths);
            Tunnel = new JsonTunnelSettings(paths);
            Policies = new JsonClientPolicyStore(paths);
            OAuth = new OAuthGrantStore(paths, time, [Policies], [Remote]);
        }

        public DpapiSecretStore Secrets { get; }

        public DpapiTunnelSecrets TunnelSecrets { get; }

        public DpapiClientTokenStore Tokens { get; }

        public JsonHttpTransportSettings Http { get; }

        public JsonRemoteAccessSettings Remote { get; }

        public JsonTunnelSettings Tunnel { get; }

        public JsonClientPolicyStore Policies { get; }

        public OAuthGrantStore OAuth { get; }

        public void Dispose()
        {
            Secrets.Dispose();
            TunnelSecrets.Dispose();
            Tokens.Dispose();
            Http.Dispose();
            Remote.Dispose();
            Tunnel.Dispose();
            Policies.Dispose();
            OAuth.Dispose();
        }
    }
}
