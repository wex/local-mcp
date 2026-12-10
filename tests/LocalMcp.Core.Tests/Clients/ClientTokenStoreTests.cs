using System.Security.Cryptography;
using System.Text;
using LocalMcp.Core.Clients;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Tests.Profiles;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.Core.Tests.Clients;

public sealed class ClientTokenStoreTests : IDisposable
{
    private readonly TempSettings _temp = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 10, 9, 30, 15, TimeSpan.Zero));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private static void RequireWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI exists only on Windows.");

    private DpapiClientTokenStore NewStore() => new(_temp.Paths, _time);

    [Fact]
    public async Task Created_tokens_verify_survive_a_restart_and_stop_working_when_revoked()
    {
        RequireWindows();
        NewClientToken created;
        using (var store = NewStore())
        {
            created = await store.CreateAsync("vscode", Ct);
            Assert.StartsWith(DpapiClientTokenStore.TokenPrefix, created.Value, StringComparison.Ordinal);
            Assert.True(created.Value.Length >= 40);
            Assert.Equal("vscode", created.Token.Label);
            Assert.Equal(new DateTimeOffset(2026, 12, 10, 9, 30, 15, TimeSpan.Zero), created.Token.CreatedAt);
        }

        using var reopened = NewStore();
        var listed = Assert.Single(await reopened.ListAsync(Ct));
        Assert.Equal(created.Token with { LastUsedAt = null }, listed);

        var verified = await reopened.VerifyAsync(created.Value, Ct);
        Assert.NotNull(verified);
        Assert.Equal(created.Token.Id, verified.Id);

        await reopened.RevokeAsync(created.Token.Id, Ct);
        Assert.Null(await reopened.VerifyAsync(created.Value, Ct));
        Assert.Empty(await reopened.ListAsync(Ct));
        using var third = NewStore();
        Assert.Null(await third.VerifyAsync(created.Value, Ct));
    }

    [Theory]
    [InlineData("")]
    [InlineData("lmcp_")]
    [InlineData("lmcp_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task Wrong_values_do_not_verify(string presented)
    {
        RequireWindows();
        using var store = NewStore();
        var created = await store.CreateAsync("agent", Ct);

        Assert.Null(await store.VerifyAsync(presented, Ct));
        Assert.Null(await store.VerifyAsync(created.Value + "x", Ct));
        Assert.Null(await store.VerifyAsync(created.Value[..^1], Ct));
        Assert.Null(await store.VerifyAsync(new string('a', 10_000), Ct));
        Assert.NotNull(await store.VerifyAsync(created.Value, Ct));
    }

    [Fact]
    public async Task Each_token_is_distinct_and_maps_to_its_own_label()
    {
        RequireWindows();
        using var store = NewStore();
        var a = await store.CreateAsync("agent-a", Ct);
        var b = await store.CreateAsync("agent-b", Ct);

        Assert.NotEqual(a.Value, b.Value);
        Assert.Equal("agent-a", (await store.VerifyAsync(a.Value, Ct))!.Label);
        Assert.Equal("agent-b", (await store.VerifyAsync(b.Value, Ct))!.Label);
    }

    [Theory]
    [InlineData("")]
    [InlineData("VS Code")]
    [InlineData("unknown")]
    [InlineData("äö")]
    public async Task Invalid_labels_are_USAGE(string label)
    {
        RequireWindows();
        using var store = NewStore();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => store.CreateAsync(label, Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.False(File.Exists(store.FilePath));
    }

    [Fact]
    public async Task A_label_can_have_one_token_at_a_time()
    {
        RequireWindows();
        using var store = NewStore();
        var first = await store.CreateAsync("agent", Ct);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => store.CreateAsync("AGENT", Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);

        await store.RevokeAsync(first.Token.Id, Ct);
        await store.CreateAsync("agent", Ct);
    }

    [Fact]
    public async Task Last_use_is_recorded_to_the_minute_and_saved_at_most_once_a_minute()
    {
        RequireWindows();
        using var store = NewStore();
        var created = await store.CreateAsync("agent", Ct);
        var changes = 0;
        store.Changed += (_, _) => changes++;

        await store.VerifyAsync(created.Value, Ct);
        var first = Assert.Single(await store.ListAsync(Ct)).LastUsedAt;
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 9, 30, 0, TimeSpan.Zero), first);
        Assert.Equal(1, changes);

        _time.Advance(TimeSpan.FromSeconds(20));
        await store.VerifyAsync(created.Value, Ct);
        Assert.Equal(1, changes);

        _time.Advance(TimeSpan.FromMinutes(1));
        await store.VerifyAsync(created.Value, Ct);
        Assert.Equal(2, changes);

        using var reopened = NewStore();
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 9, 31, 0, TimeSpan.Zero), Assert.Single(await reopened.ListAsync(Ct)).LastUsedAt);
    }

    [Fact]
    public async Task The_value_is_never_stored_logged_or_printed()
    {
        RequireWindows();
        using var store = NewStore();
        var created = await store.CreateAsync("agent", Ct);
        await store.VerifyAsync(created.Value, Ct);

        var value = created.Value;
        var secretPart = value[DpapiClientTokenStore.TokenPrefix.Length..];
        Assert.DoesNotContain(secretPart, created.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretPart, created.Token.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretPart, store.ToString(), StringComparison.Ordinal);

        // The file holds a DPAPI blob: neither the value nor its hash nor even the label is readable.
        var bytes = await File.ReadAllBytesAsync(store.FilePath, Ct);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(secretPart)));
        Assert.Equal(-1, bytes.AsSpan().IndexOf(hash));
        Assert.Equal(-1, bytes.AsSpan().IndexOf("agent"u8));

        // And the decrypted content keeps only the hash.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var plain = Encoding.UTF8.GetString(ProtectedData.Unprotect(bytes[1..], "local-mcp/client-tokens/v1"u8.ToArray(), DataProtectionScope.CurrentUser));
        Assert.DoesNotContain(secretPart, plain, StringComparison.Ordinal);
        Assert.Contains(Convert.ToBase64String(hash), plain, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unreadable_file_is_left_unchanged_and_refuses_everything()
    {
        RequireWindows();
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        var path = Path.Combine(_temp.Paths.SettingsDirectory, DpapiClientTokenStore.FileName);
        byte[] garbage = [1, 2, 3, 4, 5];
        await File.WriteAllBytesAsync(path, garbage, Ct);
        using var store = NewStore();

        var list = await Assert.ThrowsAsync<LocalMcpException>(() => store.ListAsync(Ct));
        Assert.Equal(ErrorCode.Internal, list.Code);
        Assert.Contains(path, list.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<LocalMcpException>(() => store.VerifyAsync("lmcp_x", Ct));
        await Assert.ThrowsAsync<LocalMcpException>(() => store.CreateAsync("agent", Ct));

        Assert.Equal(garbage, await File.ReadAllBytesAsync(path, Ct));
    }

    [Fact]
    public async Task Off_Windows_every_member_is_not_supported()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Only meaningful off Windows.");
        using var store = NewStore();
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => store.ListAsync(Ct));
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => store.VerifyAsync("lmcp_x", Ct));
    }
}
