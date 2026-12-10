using System.Text;
using LocalMcp.Core.Clients.OAuth;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Tests.Profiles;
using LocalMcp.Testing;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.Core.Tests.Clients.OAuth;

public sealed class OAuthGrantStoreTests : IDisposable
{
    private const string Resource = "https://mcp.example.test/mcp";
    private const string ChatGptClientId = "https://chatgpt.com/oauth/client.json";
    private const string ChatGptRedirect = "https://chatgpt.com/connector_platform_oauth_redirect";
    private const string ClaudeRedirect = "https://claude.ai/api/mcp/auth_callback";

    private readonly TempSettings _temp = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 10, 9, 30, 15, TimeSpan.Zero));
    private readonly InMemoryClientPolicyStore _policies = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private static void RequireWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI exists only on Windows.");

    private OAuthGrantStore NewStore() => new(_temp.Paths, _time, [_policies]);

    private static readonly ClientPolicy Policy = new() { AllowedProfiles = ["sales"], ReadSharedFolders = true };

    [Fact]
    public async Task Approved_clients_and_their_tokens_survive_a_restart()
    {
        RequireWindows();
        OAuthClient client;
        OAuthTokens tokens;
        using (var store = NewStore())
        {
            client = await store.ApproveAsync(ChatGptClientId, "ChatGPT", ChatGptRedirect, "chatgpt", Policy, Ct);
            tokens = (await store.IssueAsync(client.Id, ChatGptClientId, Resource, Ct))!;
            Assert.StartsWith(OAuthGrantStore.AccessTokenPrefix, tokens.AccessToken, StringComparison.Ordinal);
            Assert.StartsWith(OAuthGrantStore.RefreshTokenPrefix, tokens.RefreshToken, StringComparison.Ordinal);
            Assert.Equal(TimeSpan.FromHours(1), tokens.AccessTokenLifetime);
        }

        Assert.Equal(Policy, _policies.Get(client.Id));
        using var reopened = NewStore();
        var listed = Assert.Single(await reopened.ListAsync(Ct));
        Assert.Equal(client, listed);
        Assert.Equal("chatgpt.com", listed.RedirectHost);
        Assert.Equal("ChatGPT", listed.ClientName);

        var validated = await reopened.ValidateAccessTokenAsync(tokens.AccessToken, Resource, Ct);
        Assert.Equal(client.Id, validated?.Id);
        var refreshed = await reopened.RefreshAsync(tokens.RefreshToken, ChatGptClientId, null, Ct);
        Assert.Equal(OAuthRefreshStatus.Issued, refreshed.Status);
    }

    [Fact]
    public async Task Nothing_secret_is_stored_or_printed()
    {
        RequireWindows();
        using var store = NewStore();
        var registration = await store.RegisterAsync("Copilot", [ChatGptRedirect], OAuthClientAuthMethod.ClientSecretPost, Ct);
        var client = await store.ApproveAsync(registration.Registration.ClientId, "Copilot", ChatGptRedirect, "copilot", Policy, Ct);
        var tokens = (await store.IssueAsync(client.Id, registration.Registration.ClientId, Resource, Ct))!;

        var secrets = new[] { registration.ClientSecret!, tokens.AccessToken, tokens.RefreshToken };
        foreach (var (_, bytes) in _temp.SettingsFiles())
        {
            foreach (var secret in secrets)
            {
                Assert.DoesNotContain(secret, Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
                Assert.DoesNotContain(secret, Encoding.Unicode.GetString(bytes), StringComparison.Ordinal);
            }
        }

        foreach (var secret in secrets)
        {
            Assert.DoesNotContain(secret, registration.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(secret, tokens.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task An_access_token_is_bound_to_its_resource_and_expires_after_an_hour()
    {
        RequireWindows();
        using var store = NewStore();
        var client = await store.ApproveAsync(ChatGptClientId, null, ChatGptRedirect, "chatgpt", Policy, Ct);
        var tokens = (await store.IssueAsync(client.Id, ChatGptClientId, Resource, Ct))!;

        Assert.NotNull(await store.ValidateAccessTokenAsync(tokens.AccessToken, "https://MCP.example.test/mcp/", Ct));
        Assert.Null(await store.ValidateAccessTokenAsync(tokens.AccessToken, "https://mcp.example.test/other", Ct));
        Assert.Null(await store.ValidateAccessTokenAsync(tokens.AccessToken, "https://evil.example/mcp", Ct));
        Assert.Null(await store.ValidateAccessTokenAsync(tokens.RefreshToken, Resource, Ct));
        Assert.Null(await store.ValidateAccessTokenAsync(tokens.AccessToken + "x", Resource, Ct));
        Assert.Null(await store.ValidateAccessTokenAsync(string.Empty, Resource, Ct));
        Assert.Null(await store.ValidateAccessTokenAsync(new string('a', 4096), Resource, Ct));

        _time.Advance(TimeSpan.FromMinutes(59));
        Assert.NotNull(await store.ValidateAccessTokenAsync(tokens.AccessToken, Resource, Ct));
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(await store.ValidateAccessTokenAsync(tokens.AccessToken, Resource, Ct));
    }

    [Fact]
    public async Task Last_use_is_recorded_to_the_minute_and_raises_changed_once_a_minute()
    {
        RequireWindows();
        using var store = NewStore();
        var client = await store.ApproveAsync(ChatGptClientId, null, ChatGptRedirect, "chatgpt", Policy, Ct);
        var tokens = (await store.IssueAsync(client.Id, ChatGptClientId, Resource, Ct))!;
        var changes = 0;
        store.Changed += (_, _) => changes++;

        await store.ValidateAccessTokenAsync(tokens.AccessToken, Resource, Ct);
        await store.ValidateAccessTokenAsync(tokens.AccessToken, Resource, Ct);
        Assert.Equal(1, changes);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 9, 30, 0, TimeSpan.Zero), Assert.Single(await store.ListAsync(Ct)).LastUsedAt);

        _time.Advance(TimeSpan.FromMinutes(1));
        await store.ValidateAccessTokenAsync(tokens.AccessToken, Resource, Ct);
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task Refresh_rotates_and_a_reused_refresh_token_revokes_the_whole_family()
    {
        RequireWindows();
        using var store = NewStore();
        var client = await store.ApproveAsync(ChatGptClientId, null, ChatGptRedirect, "chatgpt", Policy, Ct);
        var first = (await store.IssueAsync(client.Id, ChatGptClientId, Resource, Ct))!;

        var second = await store.RefreshAsync(first.RefreshToken, ChatGptClientId, Resource, Ct);
        Assert.Equal(OAuthRefreshStatus.Issued, second.Status);
        Assert.NotEqual(first.RefreshToken, second.Tokens!.RefreshToken);
        Assert.Equal(first.FamilyId, second.Tokens.FamilyId);
        Assert.NotNull(await store.ValidateAccessTokenAsync(second.Tokens.AccessToken, Resource, Ct));

        var changes = 0;
        store.Changed += (_, _) => changes++;

        // The old refresh token comes back after the grace period: someone else had it. Everything of the family dies.
        _time.Advance(OAuthGrantStore.RefreshGracePeriod);
        Assert.Equal(OAuthRefreshStatus.Reused, (await store.RefreshAsync(first.RefreshToken, ChatGptClientId, null, Ct)).Status);
        Assert.Equal(1, changes);
        Assert.Null(await store.ValidateAccessTokenAsync(second.Tokens.AccessToken, Resource, Ct));
        Assert.Null(await store.ValidateAccessTokenAsync(first.AccessToken, Resource, Ct));
        Assert.Equal(OAuthRefreshStatus.Invalid, (await store.RefreshAsync(second.Tokens.RefreshToken, ChatGptClientId, null, Ct)).Status);

        // The client itself stays approved, so the user sees it and can revoke or reconnect.
        Assert.Single(await store.ListAsync(Ct));
    }

    [Fact]
    public async Task Refresh_is_refused_for_another_client_another_resource_and_after_30_days()
    {
        RequireWindows();
        using var store = NewStore();
        var client = await store.ApproveAsync(ChatGptClientId, null, ChatGptRedirect, "chatgpt", Policy, Ct);
        var tokens = (await store.IssueAsync(client.Id, ChatGptClientId, Resource, Ct))!;

        Assert.Equal(OAuthRefreshStatus.Invalid, (await store.RefreshAsync(tokens.RefreshToken, "https://evil.example/client.json", null, Ct)).Status);
        Assert.Equal(OAuthRefreshStatus.Invalid, (await store.RefreshAsync(tokens.RefreshToken, ChatGptClientId, "https://mcp.example.test/other", Ct)).Status);
        Assert.Equal(OAuthRefreshStatus.Invalid, (await store.RefreshAsync(tokens.RefreshToken, ChatGptClientId, "not a url", Ct)).Status);
        Assert.Equal(OAuthRefreshStatus.Invalid, (await store.RefreshAsync(tokens.AccessToken, ChatGptClientId, null, Ct)).Status);
        Assert.Equal(OAuthRefreshStatus.Invalid, (await store.RefreshAsync(null, ChatGptClientId, null, Ct)).Status);

        // Still valid after the refused attempts (they did not rotate it).
        _time.Advance(TimeSpan.FromDays(29));
        var next = await store.RefreshAsync(tokens.RefreshToken, ChatGptClientId, null, Ct);
        Assert.Equal(OAuthRefreshStatus.Issued, next.Status);

        _time.Advance(TimeSpan.FromDays(30));
        Assert.Equal(OAuthRefreshStatus.Invalid, (await store.RefreshAsync(next.Tokens!.RefreshToken, ChatGptClientId, null, Ct)).Status);
    }

    [Fact]
    public async Task Revoking_a_client_ends_its_tokens_registration_and_policy()
    {
        RequireWindows();
        using var store = NewStore();
        var registration = await store.RegisterAsync("Claude", [ClaudeRedirect], OAuthClientAuthMethod.ClientSecretBasic, Ct);
        var clientId = registration.Registration.ClientId;
        var client = await store.ApproveAsync(clientId, "Claude", ClaudeRedirect, "claude", Policy, Ct);
        var tokens = (await store.IssueAsync(client.Id, clientId, Resource, Ct))!;
        var changes = 0;
        store.Changed += (_, _) => changes++;

        await store.RevokeAsync(client.Id, Ct);

        Assert.Equal(1, changes);
        Assert.Empty(await store.ListAsync(Ct));
        Assert.Equal(ClientPolicy.RemoteDefault, _policies.Get(client.Id));
        Assert.Null(await store.ValidateAccessTokenAsync(tokens.AccessToken, Resource, Ct));
        Assert.Equal(OAuthRefreshStatus.Invalid, (await store.RefreshAsync(tokens.RefreshToken, clientId, null, Ct)).Status);
        Assert.Null(await store.FindRegistrationAsync(clientId, Ct));
        Assert.False(await store.VerifyClientSecretAsync(clientId, registration.ClientSecret, Ct));
        Assert.Null(await store.IssueAsync(client.Id, clientId, Resource, Ct));

        await store.RevokeAsync(client.Id, Ct);
        await store.RevokeAsync(Guid.NewGuid(), Ct);
        Assert.Equal(1, changes);
    }

    [Fact]
    public async Task Revoking_one_family_keeps_the_client()
    {
        RequireWindows();
        using var store = NewStore();
        var client = await store.ApproveAsync(ChatGptClientId, null, ChatGptRedirect, "chatgpt", Policy, Ct);
        var tokens = (await store.IssueAsync(client.Id, ChatGptClientId, Resource, Ct))!;

        await store.RevokeFamilyAsync(tokens.FamilyId, Ct);

        Assert.Null(await store.ValidateAccessTokenAsync(tokens.AccessToken, Resource, Ct));
        Assert.Equal(OAuthRefreshStatus.Invalid, (await store.RefreshAsync(tokens.RefreshToken, ChatGptClientId, null, Ct)).Status);
        Assert.Single(await store.ListAsync(Ct));
    }

    [Fact]
    public async Task Registrations_issue_secrets_only_to_confidential_clients_and_verify_them()
    {
        RequireWindows();
        using var store = NewStore();
        var publicClient = await store.RegisterAsync("Claude", [ClaudeRedirect], OAuthClientAuthMethod.None, Ct);
        var confidential = await store.RegisterAsync("Copilot", [ChatGptRedirect], OAuthClientAuthMethod.ClientSecretBasic, Ct);

        Assert.Null(publicClient.ClientSecret);
        Assert.StartsWith(OAuthGrantStore.ClientIdPrefix, publicClient.Registration.ClientId, StringComparison.Ordinal);
        Assert.StartsWith(OAuthGrantStore.ClientSecretPrefix, confidential.ClientSecret, StringComparison.Ordinal);
        Assert.NotEqual(publicClient.Registration.ClientId, confidential.Registration.ClientId);

        Assert.True(await store.VerifyClientSecretAsync(confidential.Registration.ClientId, confidential.ClientSecret, Ct));
        Assert.False(await store.VerifyClientSecretAsync(confidential.Registration.ClientId, confidential.ClientSecret + "x", Ct));
        Assert.False(await store.VerifyClientSecretAsync(confidential.Registration.ClientId, null, Ct));
        Assert.False(await store.VerifyClientSecretAsync(publicClient.Registration.ClientId, confidential.ClientSecret, Ct));

        var found = await store.FindRegistrationAsync(confidential.Registration.ClientId, Ct);
        Assert.Equal(OAuthClientAuthMethod.ClientSecretBasic, found!.AuthMethod);
        Assert.True(found.IsConfidential);
        Assert.Equal([ChatGptRedirect], found.RedirectUris);
    }

    [Theory]
    [InlineData("https://evil.example/callback")]
    [InlineData("http://chatgpt.com/connector_platform_oauth_redirect")]
    [InlineData("https://chatgpt.com.evil.example/cb")]
    [InlineData("https://chatgpt.com:8443/cb")]
    public async Task Registrations_with_a_redirect_host_not_on_the_list_are_USAGE(string redirect)
    {
        RequireWindows();
        using var store = NewStore();
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => store.RegisterAsync("x", [ClaudeRedirect, redirect], OAuthClientAuthMethod.None, Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        await Assert.ThrowsAsync<LocalMcpException>(() => store.RegisterAsync("x", [], OAuthClientAuthMethod.None, Ct));
    }

    [Fact]
    public async Task Registration_and_approval_accept_an_extra_host_only_while_it_is_on_the_current_list()
    {
        RequireWindows();
        const string teams = "https://teams.microsoft.com/api/platform/v1.0/oAuthRedirect";
        var settings = new InMemoryRemoteAccessSettings();
        using var store = new OAuthGrantStore(_temp.Paths, _time, [_policies], [settings]);

        var refused = await Assert.ThrowsAsync<LocalMcpException>(() => store.RegisterAsync("Copilot", [teams], OAuthClientAuthMethod.ClientSecretPost, Ct));
        Assert.Equal(ErrorCode.Usage, refused.Code);
        Assert.Contains("(chatgpt.com, claude.ai, claude.com)", refused.Message, StringComparison.Ordinal);

        await settings.SaveAsync(new RemoteAccessOptions { ExtraRedirectHosts = ["teams.microsoft.com"] }, Ct);
        Assert.Equal(["teams.microsoft.com"], store.ExtraRedirectHosts());
        var registration = await store.RegisterAsync("Copilot", [teams], OAuthClientAuthMethod.ClientSecretPost, Ct);

        // Turned off before the user approved: the approval is refused, naming the hosts that are allowed now.
        await settings.SaveAsync(new RemoteAccessOptions(), Ct);
        var late = await Assert.ThrowsAsync<LocalMcpException>(() => store.ApproveAsync(registration.Registration.ClientId, "Copilot", teams, "copilot", Policy, Ct));
        Assert.Equal(ErrorCode.Usage, late.Code);

        await settings.SaveAsync(new RemoteAccessOptions { ExtraRedirectHosts = ["teams.microsoft.com"] }, Ct);
        var client = await store.ApproveAsync(registration.Registration.ClientId, "Copilot", teams, "copilot", Policy, Ct);
        Assert.Equal("teams.microsoft.com", client.RedirectHost);

        // A store without settings knows only the built-in hosts.
        using var plain = NewStore();
        Assert.Empty(plain.ExtraRedirectHosts());
    }

    [Fact]
    public async Task Unapproved_registrations_are_capped_and_expire_after_a_day()
    {
        RequireWindows();
        using var store = NewStore();
        NewOAuthRegistration? first = null;
        for (var i = 0; i < OAuthGrantStore.MaxPendingRegistrations; i++)
        {
            var made = await store.RegisterAsync($"c{i}", [ClaudeRedirect], OAuthClientAuthMethod.None, Ct);
            first ??= made;
        }

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => store.RegisterAsync("one more", [ClaudeRedirect], OAuthClientAuthMethod.None, Ct));
        Assert.Equal(ErrorCode.LimitExceeded, ex.Code);

        // An approved one stays; the others expire.
        await store.ApproveAsync(first!.Registration.ClientId, "c0", ClaudeRedirect, "claude", Policy, Ct);
        _time.Advance(TimeSpan.FromHours(24));
        Assert.NotNull(await store.FindRegistrationAsync(first.Registration.ClientId, Ct));
        await store.RegisterAsync("after a day", [ClaudeRedirect], OAuthClientAuthMethod.None, Ct);
    }

    [Fact]
    public async Task Approval_checks_the_label_redirect_and_registration()
    {
        RequireWindows();
        using var store = NewStore();
        Assert.Equal(ErrorCode.Usage, (await Assert.ThrowsAsync<LocalMcpException>(() => store.ApproveAsync(ChatGptClientId, null, ChatGptRedirect, "bad label!", Policy, Ct))).Code);
        Assert.Equal(ErrorCode.Usage, (await Assert.ThrowsAsync<LocalMcpException>(() => store.ApproveAsync(ChatGptClientId, null, "https://evil.example/cb", "ok", Policy, Ct))).Code);
        Assert.Equal(ErrorCode.Usage, (await Assert.ThrowsAsync<LocalMcpException>(() => store.ApproveAsync("lmcp_client_unknown", null, ChatGptRedirect, "ok", Policy, Ct))).Code);
        Assert.Empty(await store.ListAsync(Ct));
        Assert.Null(await store.IssueAsync(Guid.NewGuid(), ChatGptClientId, Resource, Ct));
    }

    [Fact]
    public async Task Tokens_are_not_issued_for_another_client_id()
    {
        RequireWindows();
        using var store = NewStore();
        var client = await store.ApproveAsync(ChatGptClientId, null, ChatGptRedirect, "chatgpt", Policy, Ct);
        Assert.Null(await store.IssueAsync(client.Id, "https://evil.example/client.json", Resource, Ct));
    }

    [Fact]
    public async Task Without_a_policy_store_approval_fails_and_nothing_is_saved()
    {
        RequireWindows();
        using var store = new OAuthGrantStore(_temp.Paths, _time, []);
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => store.ApproveAsync(ChatGptClientId, null, ChatGptRedirect, "chatgpt", Policy, Ct));
        Assert.Equal(ErrorCode.Internal, ex.Code);
        Assert.Empty(await store.ListAsync(Ct));
    }

    [Fact]
    public async Task An_unreadable_file_is_left_unchanged_and_refuses_everything()
    {
        RequireWindows();
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        var path = Path.Combine(_temp.Paths.SettingsDirectory, OAuthGrantStore.FileName);
        byte[] garbage = [1, 2, 3, 4, 5];
        await File.WriteAllBytesAsync(path, garbage, Ct);
        using var store = NewStore();

        Assert.Equal(ErrorCode.Internal, (await Assert.ThrowsAsync<LocalMcpException>(() => store.ListAsync(Ct))).Code);
        await Assert.ThrowsAsync<LocalMcpException>(() => store.ValidateAccessTokenAsync("lmcp_at_x", Resource, Ct));
        await Assert.ThrowsAsync<LocalMcpException>(() => store.RegisterAsync("x", [ClaudeRedirect], OAuthClientAuthMethod.None, Ct));
        Assert.Equal(garbage, await File.ReadAllBytesAsync(path, Ct));
    }

    [Fact]
    public async Task Off_Windows_every_member_is_not_supported()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Only meaningful off Windows.");
        using var store = NewStore();
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => store.ListAsync(Ct));
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => store.ValidateAccessTokenAsync("x", Resource, Ct));
    }
}
