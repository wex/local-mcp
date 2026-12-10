using System.Security.Cryptography;
using System.Text;
using LocalMcp.Core.Clients.OAuth;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Tests.Profiles;
using LocalMcp.Testing;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.Core.Tests.Clients.OAuth;

/// <summary>
/// The refresh-rotation grace period (PLAN 7e): the immediately previous refresh token is accepted
/// once within two minutes of its rotation while its successor is unused; every other reuse still
/// revokes the family.
/// </summary>
public sealed class OAuthRefreshGraceTests : IDisposable
{
    private const string Resource = "https://mcp.example.test/mcp";
    private const string ChatGptClientId = "https://chatgpt.com/oauth/client.json";
    private const string ChatGptRedirect = "https://chatgpt.com/connector_platform_oauth_redirect";

    private readonly TempSettings _temp = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 10, 9, 30, 15, TimeSpan.Zero));
    private readonly InMemoryClientPolicyStore _policies = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private static void RequireWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI exists only on Windows.");

    private OAuthGrantStore NewStore() => new(_temp.Paths, _time, [_policies]);

    /// <summary>An approved client, its first pair, and the pair the first refresh gave (whose response the client "lost").</summary>
    private static async Task<(OAuthTokens First, OAuthTokens Lost)> RotatedOnceAsync(OAuthGrantStore store)
    {
        var client = await store.ApproveAsync(ChatGptClientId, "ChatGPT", ChatGptRedirect, "chatgpt", new ClientPolicy(), Ct);
        var first = (await store.IssueAsync(client.Id, ChatGptClientId, Resource, Ct))!;
        var lost = await store.RefreshAsync(first.RefreshToken, ChatGptClientId, Resource, Ct);
        Assert.Equal(OAuthRefreshStatus.Issued, lost.Status);
        Assert.False(lost.Retried);
        return (first, lost.Tokens!);
    }

    [Fact]
    public void The_grace_period_is_two_minutes() =>
        Assert.Equal(TimeSpan.FromMinutes(2), OAuthGrantStore.RefreshGracePeriod);

    [Fact]
    public async Task A_retry_with_the_previous_token_within_two_minutes_gets_a_new_pair_and_kills_the_unused_one()
    {
        RequireWindows();
        using var store = NewStore();
        var (first, lost) = await RotatedOnceAsync(store);
        var changes = 0;
        store.Changed += (_, _) => changes++;

        _time.Advance(TimeSpan.FromSeconds(119));
        var retry = await store.RefreshAsync(first.RefreshToken, ChatGptClientId, null, Ct);

        Assert.Equal(OAuthRefreshStatus.Issued, retry.Status);
        Assert.True(retry.Retried);
        var fresh = retry.Tokens!;
        Assert.Equal(first.FamilyId, fresh.FamilyId);
        Assert.NotEqual(lost.RefreshToken, fresh.RefreshToken);
        Assert.NotEqual(first.RefreshToken, fresh.RefreshToken);
        Assert.Equal(0, changes);

        // The new pair works; the unused newer access token is dead; the first access token lives on (it was issued with the predecessor).
        Assert.NotNull(await store.ValidateAccessTokenAsync(fresh.AccessToken, Resource, Ct));
        Assert.Null(await store.ValidateAccessTokenAsync(lost.AccessToken, Resource, Ct));
        Assert.NotNull(await store.ValidateAccessTokenAsync(first.AccessToken, Resource, Ct));

        // And the new refresh token rotates normally.
        var next = await store.RefreshAsync(fresh.RefreshToken, ChatGptClientId, Resource, Ct);
        Assert.Equal(OAuthRefreshStatus.Issued, next.Status);
        Assert.False(next.Retried);
    }

    [Fact]
    public async Task The_unused_newer_token_is_dead_and_presenting_it_later_revokes_the_family()
    {
        RequireWindows();
        using var store = NewStore();
        var (first, lost) = await RotatedOnceAsync(store);
        var fresh = (await store.RefreshAsync(first.RefreshToken, ChatGptClientId, null, Ct)).Tokens!;

        Assert.Equal(OAuthRefreshStatus.Reused, (await store.RefreshAsync(lost.RefreshToken, ChatGptClientId, null, Ct)).Status);
        Assert.Null(await store.ValidateAccessTokenAsync(fresh.AccessToken, Resource, Ct));
        Assert.Equal(OAuthRefreshStatus.Invalid, (await store.RefreshAsync(fresh.RefreshToken, ChatGptClientId, null, Ct)).Status);
    }

    [Fact]
    public async Task A_second_retry_with_the_same_predecessor_revokes_the_family()
    {
        RequireWindows();
        using var store = NewStore();
        var (first, _) = await RotatedOnceAsync(store);
        var fresh = (await store.RefreshAsync(first.RefreshToken, ChatGptClientId, null, Ct)).Tokens!;
        var changes = 0;
        store.Changed += (_, _) => changes++;

        var again = await store.RefreshAsync(first.RefreshToken, ChatGptClientId, null, Ct);

        Assert.Equal(OAuthRefreshStatus.Reused, again.Status);
        Assert.Equal(1, changes);
        Assert.Null(await store.ValidateAccessTokenAsync(fresh.AccessToken, Resource, Ct));
        Assert.Null(await store.ValidateAccessTokenAsync(first.AccessToken, Resource, Ct));
        Assert.Equal(OAuthRefreshStatus.Invalid, (await store.RefreshAsync(fresh.RefreshToken, ChatGptClientId, null, Ct)).Status);
        Assert.Single(await store.ListAsync(Ct));
    }

    [Fact]
    public async Task An_older_token_than_the_predecessor_revokes_the_family()
    {
        RequireWindows();
        using var store = NewStore();
        var (first, second) = await RotatedOnceAsync(store);
        var third = (await store.RefreshAsync(second.RefreshToken, ChatGptClientId, null, Ct)).Tokens!;

        // first is two rotations back, and well inside two minutes.
        Assert.Equal(OAuthRefreshStatus.Reused, (await store.RefreshAsync(first.RefreshToken, ChatGptClientId, null, Ct)).Status);
        Assert.Null(await store.ValidateAccessTokenAsync(third.AccessToken, Resource, Ct));
        Assert.Equal(OAuthRefreshStatus.Invalid, (await store.RefreshAsync(third.RefreshToken, ChatGptClientId, null, Ct)).Status);
    }

    [Fact]
    public async Task The_predecessor_after_two_minutes_revokes_the_family()
    {
        RequireWindows();
        using var store = NewStore();
        var (first, lost) = await RotatedOnceAsync(store);

        _time.Advance(OAuthGrantStore.RefreshGracePeriod);

        Assert.Equal(OAuthRefreshStatus.Reused, (await store.RefreshAsync(first.RefreshToken, ChatGptClientId, null, Ct)).Status);
        Assert.Null(await store.ValidateAccessTokenAsync(lost.AccessToken, Resource, Ct));
        Assert.Equal(OAuthRefreshStatus.Invalid, (await store.RefreshAsync(lost.RefreshToken, ChatGptClientId, null, Ct)).Status);
    }

    [Fact]
    public async Task The_predecessor_after_the_newer_token_was_used_revokes_the_family()
    {
        RequireWindows();
        using var store = NewStore();
        var (first, second) = await RotatedOnceAsync(store);
        var third = (await store.RefreshAsync(second.RefreshToken, ChatGptClientId, null, Ct)).Tokens!;

        // second was used, so a token that came back now is not a retry of a lost response.
        Assert.Equal(OAuthRefreshStatus.Reused, (await store.RefreshAsync(first.RefreshToken, ChatGptClientId, null, Ct)).Status);
        Assert.Equal(OAuthRefreshStatus.Invalid, (await store.RefreshAsync(third.RefreshToken, ChatGptClientId, null, Ct)).Status);
    }

    [Fact]
    public async Task The_immediately_previous_token_of_a_used_newer_one_still_gets_its_own_grace()
    {
        RequireWindows();
        using var store = NewStore();
        var (_, second) = await RotatedOnceAsync(store);
        var third = (await store.RefreshAsync(second.RefreshToken, ChatGptClientId, null, Ct)).Tokens!;

        // The response with third was lost: second is now the immediately previous token.
        var retry = await store.RefreshAsync(second.RefreshToken, ChatGptClientId, null, Ct);
        Assert.Equal(OAuthRefreshStatus.Issued, retry.Status);
        Assert.True(retry.Retried);
        Assert.Null(await store.ValidateAccessTokenAsync(third.AccessToken, Resource, Ct));
    }

    [Fact]
    public async Task A_retry_from_another_client_or_for_another_resource_revokes_the_family()
    {
        RequireWindows();
        using (var store = NewStore())
        {
            var (first, lost) = await RotatedOnceAsync(store);
            Assert.Equal(OAuthRefreshStatus.Reused, (await store.RefreshAsync(first.RefreshToken, "https://evil.example/client.json", null, Ct)).Status);
            Assert.Equal(OAuthRefreshStatus.Invalid, (await store.RefreshAsync(lost.RefreshToken, ChatGptClientId, null, Ct)).Status);
        }

        using (var store = NewStore())
        {
            var (first, lost) = await RotatedOnceAsync(store);
            Assert.Equal(OAuthRefreshStatus.Reused, (await store.RefreshAsync(first.RefreshToken, ChatGptClientId, "https://mcp.example.test/other", Ct)).Status);
            Assert.Equal(OAuthRefreshStatus.Invalid, (await store.RefreshAsync(lost.RefreshToken, ChatGptClientId, null, Ct)).Status);
        }
    }

    [Fact]
    public async Task The_grace_period_survives_a_restart_and_is_still_used_only_once()
    {
        RequireWindows();
        OAuthTokens first;
        OAuthTokens lost;
        using (var store = NewStore())
        {
            (first, lost) = await RotatedOnceAsync(store);
        }

        _time.Advance(TimeSpan.FromSeconds(30));
        OAuthTokens fresh;
        using (var reopened = NewStore())
        {
            var retry = await reopened.RefreshAsync(first.RefreshToken, ChatGptClientId, null, Ct);
            Assert.Equal(OAuthRefreshStatus.Issued, retry.Status);
            Assert.True(retry.Retried);
            fresh = retry.Tokens!;
            Assert.Null(await reopened.ValidateAccessTokenAsync(lost.AccessToken, Resource, Ct));
        }

        using var third = NewStore();
        Assert.NotNull(await third.ValidateAccessTokenAsync(fresh.AccessToken, Resource, Ct));
        Assert.Equal(OAuthRefreshStatus.Reused, (await third.RefreshAsync(first.RefreshToken, ChatGptClientId, null, Ct)).Status);
    }

    [Fact]
    public async Task A_file_from_before_the_grace_period_is_read_and_its_rotated_tokens_still_revoke()
    {
        RequireWindows();
        var now = _time.GetUtcNow();
        var principal = Guid.NewGuid();
        var family = Guid.NewGuid();
        const string current = "lmcp_rt_current-token-of-an-old-file";
        const string rotated = "lmcp_rt_rotated-token-of-an-old-file";
        const string access = "lmcp_at_access-token-of-an-old-file";
        string B64(string value) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        string Time(DateTimeOffset t) => t.ToString("O", System.Globalization.CultureInfo.InvariantCulture);

        // Exactly the shape Wave 5 wrote: no graceUntil, no refreshHash.
        var json = $$"""
            {"schemaVersion":1,
             "clients":[{"id":"{{principal}}","label":"chatgpt","clientName":"ChatGPT","clientId":"{{ChatGptClientId}}","redirectUri":"{{ChatGptRedirect}}","redirectHost":"chatgpt.com","createdAt":"{{Time(now)}}","lastUsedAt":null}],
             "registrations":[],
             "families":[{"id":"{{family}}","principalId":"{{principal}}","resource":"{{Resource}}","hash":"{{B64(current)}}","expiresAt":"{{Time(now.AddDays(30))}}","createdAt":"{{Time(now)}}",
                          "rotated":[{"hash":"{{B64(rotated)}}","expiresAt":"{{Time(now.AddDays(29))}}"}]}],
             "accessTokens":[{"hash":"{{B64(access)}}","principalId":"{{principal}}","familyId":"{{family}}","resource":"{{Resource}}","expiresAt":"{{Time(now.AddMinutes(30))}}"}]}
            """;
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        var blob = ProtectedData.Protect(Encoding.UTF8.GetBytes(json), "local-mcp/oauth-grants/v1"u8.ToArray(), DataProtectionScope.CurrentUser);
        await File.WriteAllBytesAsync(Path.Combine(_temp.Paths.SettingsDirectory, OAuthGrantStore.FileName), [1, .. blob], Ct);

        using (var store = NewStore())
        {
            Assert.Equal("chatgpt", (await store.ValidateAccessTokenAsync(access, Resource, Ct))?.Label);

            // The current token rotates, and from then on the grace period applies.
            var lost = await store.RefreshAsync(current, ChatGptClientId, null, Ct);
            Assert.Equal(OAuthRefreshStatus.Issued, lost.Status);
            var retry = await store.RefreshAsync(current, ChatGptClientId, null, Ct);
            Assert.True(retry.Retried);
            Assert.Null(await store.ValidateAccessTokenAsync(lost.Tokens!.AccessToken, Resource, Ct));

            // An access token of the old file was not paired with a refresh token, so it lives on until it expires.
            Assert.NotNull(await store.ValidateAccessTokenAsync(access, Resource, Ct));

            // A token rotated in the old file has no grace: it revokes, as before.
            Assert.Equal(OAuthRefreshStatus.Reused, (await store.RefreshAsync(rotated, ChatGptClientId, null, Ct)).Status);
            Assert.Null(await store.ValidateAccessTokenAsync(access, Resource, Ct));
        }

        // The rewritten file still reads.
        using var reopened = NewStore();
        Assert.Single(await reopened.ListAsync(Ct));
    }
}
