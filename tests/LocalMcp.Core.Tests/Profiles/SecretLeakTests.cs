using LocalMcp.Core.Contracts;
using LocalMcp.Core.Profiles;

namespace LocalMcp.Core.Tests.Profiles;

/// <summary>
/// SPEC 8.2: a password pasted with a URL or connection string ends up only in the secret
/// store, never in the settings file, <c>ToString()</c> output or an exception message.
/// </summary>
public sealed class SecretLeakTests : IDisposable
{
    // Alphanumeric, so JSON escaping cannot hide it from a byte search.
    private const string Password = "Xq7LeakCanary93";

    private readonly TempSettings _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    public static TheoryData<DatabaseKind, string> Pasted => new()
    {
        { DatabaseKind.PostgreSql, $"postgres://app:{Password}@db.example.com:5432/shop?sslmode=require" },
        { DatabaseKind.PostgreSql, $"Host=db.example.com;Username=app;Password={Password};Database=shop" },
        { DatabaseKind.PostgreSql, $"host=db.example.com user=app password={Password} dbname=shop" },
        { DatabaseKind.MySql, $"mysql://app:{Password}@db.example.com/shop" },
        { DatabaseKind.MySql, $"Server=db.example.com;Uid=app;Pwd={Password}" },
        { DatabaseKind.Sqlite, $"Data Source=app.db;Password={Password}" },
        { DatabaseKind.Sqlite, $"sqlite:app.db?key={Password}" },
    };

    [Theory]
    [MemberData(nameof(Pasted))]
    public async Task Pasted_password_reaches_only_the_secret_store(DatabaseKind kind, string input)
    {
        // What the profiles UI does on save: split, store the profile, store the secret.
        var split = ConnectionStringSplitter.Split(kind, input);
        Assert.Equal(Password, split.Password);

        var profile = new Profile { Name = "shop", Kind = kind, ConnectionString = split.ConnectionString };
        using var profiles = new JsonProfileStore(_temp.Paths);
        await profiles.SaveAsync(profile, Ct);

        if (OperatingSystem.IsWindows())
        {
            using var secrets = new DpapiSecretStore(_temp.Paths);
            await secrets.SetAsync(profile.Id, split.Password!, Ct);
            Assert.Equal(Password, await secrets.GetAsync(profile.Id, Ct));
            SecretAssert.NotIn(Password, secrets.ToString());
        }

        var files = _temp.SettingsFiles().ToList();
        Assert.Contains(files, f => f.Path.EndsWith(JsonProfileStore.FileName, StringComparison.Ordinal));
        foreach (var (_, bytes) in files)
        {
            SecretAssert.NotIn(Password, bytes);
        }

        SecretAssert.NotIn(Password, split.ToString());
        SecretAssert.NotIn(Password, profile.ToString());
        SecretAssert.NotIn(Password, (await profiles.ListAsync(Ct)).Single().ToString());
        SecretAssert.NotIn(Password, profiles.ToString());
    }

    [Theory]
    [MemberData(nameof(Pasted))]
    public async Task Saving_the_unsplit_input_fails_without_quoting_the_password(DatabaseKind kind, string input)
    {
        // A URL is not a driver connection string, and a connection string with a password is
        // refused; either way the message must not carry the password.
        using var profiles = new JsonProfileStore(_temp.Paths);
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() =>
            profiles.SaveAsync(new Profile { Name = "shop", Kind = kind, ConnectionString = input }, Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        SecretAssert.NotIn(Password, ex.Message);
        SecretAssert.NotIn(Password, ex.ToString());
        Assert.Null(ex.InnerException);
        Assert.False(File.Exists(Path.Combine(_temp.Paths.SettingsDirectory, JsonProfileStore.FileName)));
    }

    [Fact]
    public async Task Hand_edited_password_in_the_file_is_refused_without_quoting_it()
    {
        Directory.CreateDirectory(_temp.Paths.SettingsDirectory);
        var path = Path.Combine(_temp.Paths.SettingsDirectory, JsonProfileStore.FileName);
        await File.WriteAllTextAsync(path, $$"""
            {"schemaVersion": 1, "profiles": [{"id": "7f0c6c3e-8a39-4a8c-9a59-0d6f8a1c2b11", "name": "a", "kind": "PostgreSql",
              "connectionString": "Host=h;Password={{Password}}"}]}
            """, Ct);

        using var profiles = new JsonProfileStore(_temp.Paths);
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => profiles.ListAsync(Ct));
        SecretAssert.NotIn(Password, ex.Message);
        SecretAssert.NotIn(Password, ex.ToString());
        Assert.Null(ex.InnerException);
    }

    [Fact]
    public async Task Secret_store_errors_never_quote_the_secret()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI exists only on Windows.");
        using var secrets = new DpapiSecretStore(_temp.Paths);
        var id = Guid.NewGuid();
        await secrets.SetAsync(id, Password, Ct);

        // Damage the blob so decryption fails.
        var path = secrets.PathFor(id);
        var bytes = await File.ReadAllBytesAsync(path, Ct);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(path, bytes, Ct);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => secrets.GetAsync(id, Ct));
        SecretAssert.NotIn(Password, ex.Message);
        SecretAssert.NotIn(Password, ex.ToString());
    }
}
