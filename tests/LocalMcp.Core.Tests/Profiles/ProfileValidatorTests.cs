using LocalMcp.Core.Contracts;
using LocalMcp.Core.Profiles;

namespace LocalMcp.Core.Tests.Profiles;

public sealed class ProfileValidatorTests
{
    private static Profile Valid(DatabaseKind kind = DatabaseKind.Sqlite, string? connectionString = null) => new()
    {
        Name = "local",
        Kind = kind,
        ConnectionString = connectionString ?? kind switch
        {
            DatabaseKind.PostgreSql => "Host=h;Username=u;Database=d",
            DatabaseKind.MySql => "Server=h;User ID=u;Database=d",
            _ => "Data Source=a.db",
        },
    };

    private static void AssertUsage(Profile profile)
    {
        var ex = Assert.Throws<LocalMcpException>(() => ProfileValidator.Validate(profile));
        Assert.Equal(ErrorCode.Usage, ex.Code);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("prod.db-1_X")]
    [InlineData("0123456789012345678901234567890123456789012345678901234567890123")]
    public void Valid_names_pass(string name) => ProfileValidator.Validate(Valid() with { Name = name });

    [Theory]
    [InlineData("")]
    [InlineData("01234567890123456789012345678901234567890123456789012345678901234")]
    [InlineData("has space")]
    [InlineData("tietokanta-ä")]
    [InlineData("a/b")]
    [InlineData("a:b")]
    [InlineData("a'b")]
    [InlineData(null)]
    public void Invalid_names_fail(string? name) => AssertUsage(Valid() with { Name = name! });

    [Theory]
    [InlineData(DatabaseKind.PostgreSql, "")]
    [InlineData(DatabaseKind.MySql, "   ")]
    [InlineData(DatabaseKind.Sqlite, null)]
    public void Empty_connection_string_fails(DatabaseKind kind, string? connectionString) =>
        AssertUsage(Valid(kind) with { ConnectionString = connectionString! });

    [Theory]
    [InlineData(DatabaseKind.PostgreSql, "Host=h;Password=x")]
    [InlineData(DatabaseKind.PostgreSql, "Host=h;PWD=x")]
    [InlineData(DatabaseKind.PostgreSql, "Host=h;PSW=x")]
    [InlineData(DatabaseKind.PostgreSql, "Host=h;SSL Password=x")]
    [InlineData(DatabaseKind.PostgreSql, "Host=h;Options='-c password=x'")]
    [InlineData(DatabaseKind.PostgreSql, "Host=postgres://u:x@h")]
    [InlineData(DatabaseKind.PostgreSql, "host=h user=u password=x")]
    [InlineData(DatabaseKind.MySql, "Server=h;Password=x")]
    [InlineData(DatabaseKind.MySql, "Server=h;pwd=x")]
    [InlineData(DatabaseKind.MySql, "Server=h;CertificatePassword=x")]
    [InlineData(DatabaseKind.Sqlite, "Data Source=a.db;Password=x")]
    [InlineData(DatabaseKind.Sqlite, "Data Source=a.db;Pwd=x")]
    public void Connection_string_with_a_password_fails(DatabaseKind kind, string connectionString) =>
        AssertUsage(Valid(kind, connectionString));

    [Theory]
    [InlineData(DatabaseKind.PostgreSql, "Host=h;Nonsense=1")]
    [InlineData(DatabaseKind.PostgreSql, "Host=h;Port=notanumber")]
    [InlineData(DatabaseKind.MySql, "Server=h;Nonsense=1")]
    [InlineData(DatabaseKind.Sqlite, "Data Source=a.db;Nonsense=1")]
    [InlineData(DatabaseKind.Sqlite, "just text without pairs")]
    public void Connection_string_the_driver_rejects_fails(DatabaseKind kind, string connectionString) =>
        AssertUsage(Valid(kind, connectionString));

    [Theory]
    [InlineData(DatabaseKind.PostgreSql, "Host=h;Port=5433;Username=u;Database=d;SSL Mode=VerifyFull;Passfile=C:\\pg\\pgpass")]
    [InlineData(DatabaseKind.MySql, "Server=h;Port=3306;User ID=u;Database=d;SSL Mode=Required")]
    [InlineData(DatabaseKind.Sqlite, "Data Source=C:\\data\\a.db;Mode=ReadOnly")]
    [InlineData(DatabaseKind.Sqlite, "Data Source=a.db;Password=")]
    public void Password_free_connection_strings_pass(DatabaseKind kind, string connectionString) =>
        ProfileValidator.Validate(Valid(kind, connectionString));

    public static TheoryData<QueryLimits?, LoadLimits?> BadLimits => new()
    {
        { new QueryLimits(0, 1, TimeSpan.FromSeconds(1)), LoadLimits.Default },
        { new QueryLimits(1, 0, TimeSpan.FromSeconds(1)), LoadLimits.Default },
        { new QueryLimits(1, -1, TimeSpan.FromSeconds(1)), LoadLimits.Default },
        { new QueryLimits(1, 1, TimeSpan.Zero), LoadLimits.Default },
        { new QueryLimits(1, 1, TimeSpan.FromDays(30)), LoadLimits.Default },
        { null, LoadLimits.Default },
        { QueryLimits.Default, new LoadLimits(0, 1, TimeSpan.FromSeconds(1)) },
        { QueryLimits.Default, new LoadLimits(null, 0, TimeSpan.FromSeconds(1)) },
        { QueryLimits.Default, new LoadLimits(null, 1, TimeSpan.FromSeconds(-1)) },
        { QueryLimits.Default, null },
    };

    [Theory]
    [MemberData(nameof(BadLimits))]
    public void Non_positive_or_missing_limits_fail(QueryLimits? query, LoadLimits? load) =>
        AssertUsage(Valid() with { QueryCeiling = query!, LoadCeiling = load! });

    [Fact]
    public void Smallest_positive_limits_pass() =>
        ProfileValidator.Validate(Valid() with
        {
            QueryCeiling = new QueryLimits(1, 1, TimeSpan.FromMilliseconds(1)),
            LoadCeiling = new LoadLimits(1, 1, TimeSpan.FromMilliseconds(1)),
        });

    [Fact]
    public void Unknown_enums_and_empty_id_fail()
    {
        AssertUsage(Valid() with { Kind = (DatabaseKind)42 });
        AssertUsage(Valid() with { WriteMode = (WriteMode)42 });
        AssertUsage(Valid() with { Id = Guid.Empty });
    }
}
