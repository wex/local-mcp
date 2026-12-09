using System.Security.Cryptography;
using System.Text;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Profiles;

namespace LocalMcp.Core.Tests.Profiles;

public sealed class DpapiSecretStoreTests : IDisposable
{
    private const string Secret = "Tr0ub4dor&3 ääkköset 🔑";

    private readonly TempSettings _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private static void RequireWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI exists only on Windows.");

    [Fact]
    public async Task Secrets_round_trip_and_persist_across_instances()
    {
        RequireWindows();
        var id = Guid.NewGuid();
        using (var store = new DpapiSecretStore(_temp.Paths))
        {
            await store.SetAsync(id, Secret, Ct);
            Assert.Equal(Secret, await store.GetAsync(id, Ct));
        }

        using var reopened = new DpapiSecretStore(_temp.Paths);
        Assert.Equal(Secret, await reopened.GetAsync(id, Ct));
    }

    [Fact]
    public async Task Secrets_are_keyed_by_profile_id_and_can_be_replaced_and_removed()
    {
        RequireWindows();
        using var store = new DpapiSecretStore(_temp.Paths);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        Assert.Null(await store.GetAsync(a, Ct));

        await store.SetAsync(a, "first", Ct);
        await store.SetAsync(b, "other", Ct);
        await store.SetAsync(a, "second", Ct);
        Assert.Equal("second", await store.GetAsync(a, Ct));
        Assert.Equal("other", await store.GetAsync(b, Ct));

        await store.RemoveAsync(a, Ct);
        await store.RemoveAsync(a, Ct);
        Assert.Null(await store.GetAsync(a, Ct));
        Assert.Equal("other", await store.GetAsync(b, Ct));
    }

    [Fact]
    public async Task Empty_secret_round_trips()
    {
        RequireWindows();
        using var store = new DpapiSecretStore(_temp.Paths);
        var id = Guid.NewGuid();
        await store.SetAsync(id, string.Empty, Ct);
        Assert.Equal(string.Empty, await store.GetAsync(id, Ct));
    }

    [Fact]
    public async Task Secret_file_is_in_the_settings_directory_and_holds_no_plain_text()
    {
        RequireWindows();
        using var store = new DpapiSecretStore(_temp.Paths);
        var id = Guid.NewGuid();
        await store.SetAsync(id, Secret, Ct);

        var path = store.PathFor(id);
        Assert.StartsWith(_temp.Paths.SettingsDirectory, path, StringComparison.Ordinal);
        Assert.Contains(id.ToString("D"), path, StringComparison.Ordinal);
        var bytes = await File.ReadAllBytesAsync(path, Ct);
        SecretAssert.NotIn(Secret, bytes);
        SecretAssert.NotIn("Tr0ub4dor", bytes);
    }

    [Fact]
    public async Task Ciphertext_uses_app_entropy_so_plain_dpapi_cannot_open_it()
    {
        RequireWindows();
        using var store = new DpapiSecretStore(_temp.Paths);
        var id = Guid.NewGuid();
        await store.SetAsync(id, Secret, Ct);
        var blob = (await File.ReadAllBytesAsync(store.PathFor(id), Ct))[1..];

        if (OperatingSystem.IsWindows())
        {
            var opened = true;
            try
            {
                ProtectedData.Unprotect(blob, null, DataProtectionScope.CurrentUser);
            }
            catch (CryptographicException)
            {
                opened = false;
            }

            Assert.False(opened);
        }
    }

    [Theory]
    [InlineData(new byte[] { })]
    [InlineData(new byte[] { 1 })]
    [InlineData(new byte[] { 2, 1, 2, 3 })]
    [InlineData(new byte[] { 1, 1, 2, 3, 4, 5, 6, 7, 8 })]
    public async Task Undecryptable_secret_fails_with_a_message_that_tells_what_to_do(byte[] content)
    {
        RequireWindows();
        using var store = new DpapiSecretStore(_temp.Paths);
        var id = Guid.NewGuid();
        Directory.CreateDirectory(store.SecretsDirectory);
        await File.WriteAllBytesAsync(store.PathFor(id), content, Ct);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => store.GetAsync(id, Ct));
        Assert.Equal(ErrorCode.ConnectionFailed, ex.Code);
        Assert.Contains("Enter the password again", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Off_windows_every_member_throws_platform_not_supported()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Only meaningful off Windows.");
        using var store = new DpapiSecretStore(_temp.Paths);
        var id = Guid.NewGuid();
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => store.SetAsync(id, "x", Ct));
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => store.GetAsync(id, Ct));
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => store.RemoveAsync(id, Ct));
        Assert.False(Directory.Exists(_temp.Paths.SettingsDirectory));
    }
}

/// <summary>Byte-level checks that a secret is absent, in the encodings a file could use.</summary>
internal static class SecretAssert
{
    public static void NotIn(string secret, byte[] bytes)
    {
        foreach (var encoding in new Encoding[] { Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode })
        {
            Assert.True(
                bytes.AsSpan().IndexOf(encoding.GetBytes(secret)) < 0,
                $"The secret was found in {encoding.WebName}.");
        }
    }

    public static void NotIn(string secret, string? text)
    {
        if (text is not null)
        {
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        }
    }
}
