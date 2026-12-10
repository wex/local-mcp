using LocalMcp.Core.Contracts;
using LocalMcp.Core.Profiles;

namespace LocalMcp.Core.Tests.Profiles;

public sealed class ConnectionStringSplitterTests
{
    /// <summary>kind, pasted input, expected connection string, expected password (null = none).</summary>
    public static TheoryData<DatabaseKind, string, string, string?> Cases => new()
    {
        // PostgreSQL URLs
        { DatabaseKind.PostgreSql, "postgres://app:s3cret@db.example.com:5432/shop?sslmode=require",
            "Host=db.example.com;Port=5432;Username=app;Database=shop;SSL Mode=Require", "s3cret" },
        { DatabaseKind.PostgreSql, "postgresql://user%40corp:p%40ss%2Fw%3Ard%20x@localhost/db%20name",
            "Host=localhost;Username=user@corp;Database=\"db name\"", "p@ss/w:rd x" },
        { DatabaseKind.PostgreSql, "pg://u:p@ss@host/db", "Host=host;Username=u;Database=db", "p@ss" },
        { DatabaseKind.PostgreSql, "  postgres://u@host  ", "Host=host;Username=u", null },
        { DatabaseKind.PostgreSql, "postgres://u:@host/db", "Host=host;Username=u;Database=db", null },
        { DatabaseKind.PostgreSql, "postgres://host1:5432,host2:5433/db", "Host=host1:5432,host2:5433;Database=db", null },
        { DatabaseKind.PostgreSql, "postgres://host1,host2:6000/db", "Host=host1,host2:6000;Database=db", null },
        { DatabaseKind.PostgreSql, "postgres://host1:6000,host2:6000/db", "Host=host1,host2;Port=6000;Database=db", null },
        { DatabaseKind.PostgreSql, "postgres://[::1]:5433/db", "Host=::1;Port=5433;Database=db", null },
        { DatabaseKind.PostgreSql, "postgres://h/d?sslmode=verify-full&connect_timeout=10&application_name=my%20app&schema=sales",
            "Host=h;Database=d;SSL Mode=VerifyFull;Timeout=10;Application Name=\"my app\";Search Path=sales", null },
        { DatabaseKind.PostgreSql, "postgres://h/d?sslmode=verify-ca&target_session_attrs=read-write&options=-c%20statement_timeout%3D5000",
            "Host=h;Database=d;SSL Mode=VerifyCA;Target Session Attributes=read-write;Options=\"-c statement_timeout=5000\"", null },
        { DatabaseKind.PostgreSql, "postgres://h/d?user=u&password=pw%26x", "Host=h;Database=d;Username=u", "pw&x" },
        { DatabaseKind.PostgreSql, "postgres://u:pw@h/d?password=pw", "Host=h;Username=u;Database=d", "pw" },
        { DatabaseKind.PostgreSql, "jdbc:postgresql://h:5432/d?user=u&password=pw&ssl=true", "Host=h;Port=5432;Database=d;Username=u;SSL Mode=Require", "pw" },
        { DatabaseKind.PostgreSql, "postgres://h/d?Pooling=false&sslrootcert=C:%5Ccerts%5Croot.crt",
            "Host=h;Database=d;Pooling=False;Root Certificate=C:\\certs\\root.crt", null },
        { DatabaseKind.PostgreSql, "postgres:///d?host=localhost&port=5433", "Database=d;Host=localhost;Port=5433", null },

        // PostgreSQL native: Npgsql and libpq keyword/value
        { DatabaseKind.PostgreSql, "Host=h;Username=u;Password=pw;Database=d", "Host=h;Username=u;Database=d", "pw" },
        { DatabaseKind.PostgreSql, "Server=h;User Id=u;PWD=pw", "Host=h;Username=u", "pw" },
        { DatabaseKind.PostgreSql, "Host=h;Password='a;b'", "Host=h", "a;b" },
        { DatabaseKind.PostgreSql, "Host=h;Database=d", "Host=h;Database=d", null },
        { DatabaseKind.PostgreSql, "Host=h", "Host=h", null },
        { DatabaseKind.PostgreSql, "host=h port=5433 user=u password='a b\\'c' dbname=d sslmode=verify-full",
            "Host=h;Port=5433;Username=u;Database=d;SSL Mode=VerifyFull", "a b'c" },
        { DatabaseKind.PostgreSql, "host = h  password=x\\ y", "Host=h", "x y" },

        // MySQL / MariaDB URLs
        { DatabaseKind.MySql, "mysql://app:s3cret@db.example.com:3306/shop?ssl-mode=REQUIRED",
            "Server=db.example.com;Port=3306;User ID=app;Database=shop;SSL Mode=Required", "s3cret" },
        { DatabaseKind.MySql, "mariadb://u:p%26w%3Bx@h/d?sslmode=VERIFY_IDENTITY&charset=utf8mb4",
            "Server=h;User ID=u;Database=d;SSL Mode=VerifyFull;Character Set=utf8mb4", "p&w;x" },
        { DatabaseKind.MySql, "my://h1,h2:3307/d", "Server=h1,h2;Port=3307;Database=d", null },
        { DatabaseKind.MySql, "mysql://h/d?ssl_mode=VERIFY_CA", "Server=h;Database=d;SSL Mode=VerifyCA", null },
        { DatabaseKind.MySql, "mysql://h/d?sslmode=disabled", "Server=h;Database=d;SSL Mode=None", null },
        { DatabaseKind.MySql, "jdbc:mysql://h/d?user=u&password=pw&useSSL=false", "Server=h;User ID=u;Database=d;SSL Mode=None", "pw" },
        { DatabaseKind.MySql, "mysql://h/d?connectTimeout=5&AllowPublicKeyRetrieval=true",
            "Server=h;Database=d;Allow Public Key Retrieval=True;Connection Timeout=5", null },
        { DatabaseKind.MySql, "mysql://u@[::1]/d", "Server=::1;User ID=u;Database=d", null },

        // MySQL native
        { DatabaseKind.MySql, "Server=h;User ID=u;Password=pw;Database=d", "Server=h;User ID=u;Database=d", "pw" },
        { DatabaseKind.MySql, "Server=h;Uid=u;Pwd=pw", "Server=h;User ID=u", "pw" },
        { DatabaseKind.MySql, "Server=h;Database=d", "Server=h;Database=d", null },

        // SQLite URLs
        { DatabaseKind.Sqlite, "sqlite:///C:/data/app.db", "Data Source=C:\\data\\app.db", null },
        { DatabaseKind.Sqlite, "sqlite:data.db", "Data Source=data.db", null },
        { DatabaseKind.Sqlite, "sqlite://data.db", "Data Source=data.db", null },
        { DatabaseKind.Sqlite, "sqlite:///var/db/app.db", "Data Source=/var/db/app.db", null },
        { DatabaseKind.Sqlite, "sqlite:////var/db/app.db", "Data Source=/var/db/app.db", null },
        { DatabaseKind.Sqlite, "sqlite::memory:", "Data Source=:memory:", null },
        { DatabaseKind.Sqlite, "sqlite3:app.db?password=pw&mode=rwc", "Data Source=app.db;Mode=ReadWriteCreate", "pw" },
        { DatabaseKind.Sqlite, "file:///C:/data/my%20app.db?mode=ro", "Data Source=\"C:\\data\\my app.db\";Mode=ReadOnly", null },
        { DatabaseKind.Sqlite, "file:/C:/data/app.db", "Data Source=C:\\data\\app.db", null },
        { DatabaseKind.Sqlite, "file:data.db?cache=shared", "Data Source=data.db;Cache=Shared", null },
        { DatabaseKind.Sqlite, "file://localhost/C:/data/app.db", "Data Source=C:\\data\\app.db", null },
        { DatabaseKind.Sqlite, "file://server/share/app.db", "Data Source=\\\\server\\share\\app.db", null },

        // SQLite native and plain paths
        { DatabaseKind.Sqlite, "C:\\data\\app.db", "Data Source=C:\\data\\app.db", null },
        { DatabaseKind.Sqlite, "app.db", "Data Source=app.db", null },
        { DatabaseKind.Sqlite, "Data Source=app.db;Password=pw", "Data Source=app.db", "pw" },
        { DatabaseKind.Sqlite, "Data Source=app.db;Mode=ReadOnly", "Data Source=app.db;Mode=ReadOnly", null },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Splits_password_out(DatabaseKind kind, string input, string expectedConnectionString, string? expectedPassword)
    {
        var split = ConnectionStringSplitter.Split(kind, input);
        Assert.Equal(expectedConnectionString, split.ConnectionString);
        Assert.Equal(expectedPassword, split.Password);
        Assert.Equal(expectedPassword is not null, split.HasPassword);

        // The result is always acceptable to the profile store.
        ProfileValidator.CheckConnectionString(kind, split.ConnectionString);
    }

    /// <summary>kind, pasted input, expected connection string, expected password, expected client key password.</summary>
    public static TheoryData<DatabaseKind, string, string, string?, string?> ClientKeyCases => new()
    {
        // PostgreSQL URL (libpq's sslpassword), percent-decoded
        { DatabaseKind.PostgreSql, "postgres://app:pw@h/d?sslmode=verify-full&sslcert=C:%5Cc.crt&sslkey=C:%5Cc.key&sslpassword=k%26y%3B1",
            "Host=h;Username=app;Database=d;SSL Mode=VerifyFull;SSL Certificate=C:\\c.crt;SSL Key=C:\\c.key", "pw", "k&y;1" },
        { DatabaseKind.PostgreSql, "postgresql://h/d?ssl_password=kp", "Host=h;Database=d", null, "kp" },
        { DatabaseKind.PostgreSql, "postgres://h/d?sslpassword=kp&sslpassword=kp", "Host=h;Database=d", null, "kp" },
        { DatabaseKind.PostgreSql, "postgres://u:pw@h/d?sslpassword=", "Host=h;Username=u;Database=d", "pw", null },

        // libpq keyword/value
        { DatabaseKind.PostgreSql, "host=h user=u password=pw sslkey=C:\\\\c.key sslpassword='k y\\'z'",
            "Host=h;Username=u;SSL Key=C:\\c.key", "pw", "k y'z" },

        // Npgsql connection string
        { DatabaseKind.PostgreSql, "Host=h;Username=u;Password=pw;SSL Key=C:\\c.key;SSL Password='k;y'",
            "Host=h;Username=u;SSL Key=C:\\c.key", "pw", "k;y" },
        { DatabaseKind.PostgreSql, "Host=h;SslPassword=kp", "Host=h", null, "kp" },

        // MySQL URL and MySqlConnector connection string
        { DatabaseKind.MySql, "mysql://app:pw@h/d?ssl-mode=VERIFY_IDENTITY&CertificateFile=C:%5Cc.pfx&CertificatePassword=k%40y",
            "Server=h;User ID=app;Database=d;SSL Mode=VerifyFull;Certificate File=C:\\c.pfx", "pw", "k@y" },
        { DatabaseKind.MySql, "mariadb://h/d?certificate_password=kp", "Server=h;Database=d", null, "kp" },
        { DatabaseKind.MySql, "Server=h;User ID=u;Password=pw;Certificate File=C:\\c.pfx;Certificate Password=kp",
            "Server=h;User ID=u;Certificate File=C:\\c.pfx", "pw", "kp" },
        { DatabaseKind.MySql, "Server=h;CertificatePassword=kp", "Server=h", null, "kp" },
    };

    [Theory]
    [MemberData(nameof(ClientKeyCases))]
    public void Splits_the_client_key_password_out(DatabaseKind kind, string input, string expectedConnectionString, string? expectedPassword, string? expectedClientKeyPassword)
    {
        var split = ConnectionStringSplitter.Split(kind, input);
        Assert.Equal(expectedConnectionString, split.ConnectionString);
        Assert.Equal(expectedPassword, split.Password);
        Assert.Equal(expectedClientKeyPassword, split.ClientKeyPassword);
        Assert.Equal(expectedClientKeyPassword is not null, split.HasClientKeyPassword);

        // The result is always acceptable to the profile store, which still refuses the key password inside it.
        ProfileValidator.CheckConnectionString(kind, split.ConnectionString);
        if (expectedClientKeyPassword is not null)
        {
            SecretAssert.NotIn(expectedClientKeyPassword, split.ConnectionString);
            SecretAssert.NotIn(expectedClientKeyPassword, split.ToString());
            Assert.Contains("client key password: split out", split.ToString(), StringComparison.Ordinal);
        }
    }

    /// <summary>kind, input; the input's password (if any) is always "S3cr3tPw".</summary>
    public static TheoryData<DatabaseKind, string> Errors => new()
    {
        { DatabaseKind.PostgreSql, "" },
        { DatabaseKind.PostgreSql, "   " },
        { DatabaseKind.PostgreSql, "mysql://u:S3cr3tPw@h/d" },
        { DatabaseKind.MySql, "postgres://u:S3cr3tPw@h/d" },
        { DatabaseKind.Sqlite, "postgres://u:S3cr3tPw@h/d" },
        { DatabaseKind.PostgreSql, "http://u:S3cr3tPw@h/d" },
        { DatabaseKind.PostgreSql, "postgres:u:S3cr3tPw@h/d" },
        { DatabaseKind.PostgreSql, "postgres://u:S3cr3tPw@h:port/d" },
        { DatabaseKind.PostgreSql, "postgres://u:S3cr3tPw@h:70000/d" },
        { DatabaseKind.PostgreSql, "postgres://u:S3cr3tPw@h/d/x" },
        { DatabaseKind.PostgreSql, "postgres://u:S3cr3tPw@h/d#frag" },
        { DatabaseKind.PostgreSql, "postgres://u:1234#S3cr3tPw@h/d" },
        { DatabaseKind.PostgreSql, "postgres://u:1234/S3cr3tPw@h/d" },
        { DatabaseKind.PostgreSql, "postgres://u:1234?S3cr3tPw@h/d" },
        { DatabaseKind.PostgreSql, "postgres://u:S3cr3tPw@::1/d" },
        { DatabaseKind.PostgreSql, "postgres://u:S3cr3tPw@[::1/d" },
        { DatabaseKind.PostgreSql, "postgres://u:S3cr3tPw@h/d?S3cr3tPw=1" },
        { DatabaseKind.PostgreSql, "postgres://u:S3cr3tPw@h/d?sslmode=S3cr3tPw" },
        { DatabaseKind.PostgreSql, "postgres://u@h/d?sslpassword=S3cr3tPw&sslpassword=other" },
        { DatabaseKind.PostgreSql, "host=h sslpassword=S3cr3tPw sslpassword=other" },
        { DatabaseKind.PostgreSql, "postgres://u:S3cr3tPw@h/d?password=other" },
        { DatabaseKind.PostgreSql, "postgres://u:S3cr3tPw@h/d?connect_timeout=S3cr3tPw" },
        { DatabaseKind.PostgreSql, "postgres://u:S3cr3tPw@h/d?flag" },
        { DatabaseKind.PostgreSql, "Host=h;SSL Password=S3cr3tPw;Port=x" },
        { DatabaseKind.PostgreSql, "Host=h;SSL Key='C:\\k.key;sslpassword=S3cr3tPw'" },
        { DatabaseKind.PostgreSql, "Host=h;S3cr3tPw=1" },
        { DatabaseKind.PostgreSql, "Host=h;Port=S3cr3tPw" },
        { DatabaseKind.PostgreSql, "host=h password=S3cr3tPw;port=5" },
        { DatabaseKind.PostgreSql, "host=h password=x;S3cr3tPw" },
        { DatabaseKind.PostgreSql, "host=h password='S3cr3tPw" },
        { DatabaseKind.MySql, "mysql://u:S3cr3tPw@h1:1,h2:2/d" },
        { DatabaseKind.MySql, "mysql://u:S3cr3tPw@h/d?ssl-mode=S3cr3tPw" },
        { DatabaseKind.MySql, "mysql://u:S3cr3tPw@h/d?useSSL=S3cr3tPw" },
        { DatabaseKind.MySql, "mysql://u@h/d?CertificatePassword=S3cr3tPw&certificate-password=other" },
        { DatabaseKind.MySql, "Server=h;CertificatePassword=S3cr3tPw;S3cr3tPw=1" },
        { DatabaseKind.MySql, "Server=h;S3cr3tPw=1;Password=S3cr3tPw" },
        { DatabaseKind.Sqlite, "sqlite:" },
        { DatabaseKind.Sqlite, "sqlite:app.db?mode=S3cr3tPw" },
        { DatabaseKind.Sqlite, "sqlite:app.db?S3cr3tPw=1" },
        { DatabaseKind.Sqlite, "Data Source=a.db;S3cr3tPw=1;Password=S3cr3tPw" },
        { (DatabaseKind)42, "Host=h" },
    };

    [Theory]
    [MemberData(nameof(Errors))]
    public void Bad_input_fails_with_usage_and_never_quotes_the_secret(DatabaseKind kind, string input)
    {
        var ex = Assert.Throws<LocalMcpException>(() => ConnectionStringSplitter.Split(kind, input));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.DoesNotContain("S3cr3tPw", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("S3cr3tPw", ex.ToString(), StringComparison.Ordinal);
        Assert.Null(ex.InnerException);
    }

    [Theory]
    [InlineData("postgres://h/d", DatabaseKind.PostgreSql)]
    [InlineData("PostgreSQL://h/d", DatabaseKind.PostgreSql)]
    [InlineData("pg://h", DatabaseKind.PostgreSql)]
    [InlineData("jdbc:postgresql://h/d", DatabaseKind.PostgreSql)]
    [InlineData("mysql://h/d", DatabaseKind.MySql)]
    [InlineData("mariadb://h/d", DatabaseKind.MySql)]
    [InlineData("my://h", DatabaseKind.MySql)]
    [InlineData("sqlite:a.db", DatabaseKind.Sqlite)]
    [InlineData("sqlite3:a.db", DatabaseKind.Sqlite)]
    [InlineData("file:///C:/a.db", DatabaseKind.Sqlite)]
    [InlineData("Host=h;Password=x", null)]
    [InlineData("C:\\data\\a.db", null)]
    [InlineData("http://h", null)]
    [InlineData("", null)]
    public void Detects_kind_from_url_scheme(string input, DatabaseKind? expected) =>
        Assert.Equal(expected, ConnectionStringSplitter.DetectKind(input));

    [Fact]
    public void Result_to_string_never_shows_the_password()
    {
        var split = ConnectionStringSplitter.Split(DatabaseKind.PostgreSql, "postgres://u:S3cr3tPw@h/d");
        Assert.DoesNotContain("S3cr3tPw", split.ToString(), StringComparison.Ordinal);
        Assert.Contains("Host=h", split.ToString(), StringComparison.Ordinal);
        Assert.Contains("split out", split.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Null_input_throws_argument_null() =>
        Assert.Throws<ArgumentNullException>(() => ConnectionStringSplitter.Split(DatabaseKind.Sqlite, null!));
}
