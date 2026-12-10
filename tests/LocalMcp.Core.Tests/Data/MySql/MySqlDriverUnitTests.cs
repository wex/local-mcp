using System.Net.Sockets;
using System.Reflection;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data.MySql;
using LocalMcp.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;

namespace LocalMcp.Core.Tests.Data.MySql;

/// <summary>Driver behaviour that needs no server.</summary>
public sealed class MySqlDriverUnitTests
{
    private const string Secret = "S3cret-Pa55;word";
    private readonly MySqlDriver _driver = new();

    [Fact]
    public void Kind_and_dialect_are_mysql()
    {
        Assert.Equal(DatabaseKind.MySql, _driver.Kind);
        Assert.Equal(SqlDialect.MySql, _driver.Dialect);
    }

    [Fact]
    public void Module_registers_the_driver_once()
    {
        var services = new ServiceCollection();
        new MySqlModule().Register(services);
        services.AddServiceModules(typeof(MySqlDriver).Assembly);
        using var provider = services.BuildServiceProvider();
        Assert.Single(provider.GetServices<IDatabaseDriver>(), d => d is MySqlDriver);
    }

    [Fact]
    public void Connection_string_gets_the_secret_and_forced_options()
    {
        var built = new MySqlConnectionStringBuilder(MySqlDriver.BuildConnectionString(
            "Server=db.example;Port=3307;User ID=app;Database=shop;Connection Reset=false;Allow Load Local Infile=true;" +
            "Allow Zero DateTime=false;GuidFormat=Char36;Persist Security Info=true;Ignore Command Transaction=false",
            Secret));

        Assert.Equal("db.example", built.Server);
        Assert.Equal(3307u, built.Port);
        Assert.Equal("app", built.UserID);
        Assert.Equal("shop", built.Database);
        Assert.Equal(Secret, built.Password);
        Assert.True(built.ConnectionReset);
        Assert.False(built.AllowLoadLocalInfile);
        Assert.False(built.PersistSecurityInfo);
        Assert.True(built.IgnoreCommandTransaction);
        Assert.True(built.AllowUserVariables);
        Assert.True(built.AllowZeroDateTime);
        Assert.False(built.ConvertZeroDateTime);
        Assert.Equal(MySqlGuidFormat.None, built.GuidFormat);
    }

    [Fact]
    public void Without_a_secret_no_password_is_set()
    {
        var built = new MySqlConnectionStringBuilder(MySqlDriver.BuildConnectionString("Server=h;User ID=u", secret: null));
        Assert.Equal(string.Empty, built.Password);
    }

    [Fact]
    public void Client_key_password_becomes_the_certificate_password()
    {
        var built = new MySqlConnectionStringBuilder(MySqlDriver.BuildConnectionString(
            "Server=h;User ID=u;SSL Mode=VerifyFull;Certificate File=C:\\certs\\client.pfx",
            new ProfileSecrets(Secret, "K3y-Pa55;word")));

        Assert.Equal(Secret, built.Password);
        Assert.Equal("K3y-Pa55;word", built.CertificatePassword);
        Assert.Equal("C:\\certs\\client.pfx", built.CertificateFile);
        Assert.False(built.PersistSecurityInfo);
    }

    [Fact]
    public void Without_a_client_key_password_none_is_set()
    {
        var built = new MySqlConnectionStringBuilder(MySqlDriver.BuildConnectionString("Server=h;User ID=u", new ProfileSecrets(Secret)));
        Assert.Equal(string.Empty, built.CertificatePassword);
        Assert.Equal(
            MySqlDriver.BuildConnectionString("Server=h", Secret),
            MySqlDriver.BuildConnectionString("Server=h", new ProfileSecrets(Secret)));
    }

    [Fact]
    public async Task Open_failure_with_both_secrets_does_not_quote_them()
    {
        // A port nothing listens on: the connection fails before TLS.
        int port;
        using (var listener = new TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        }

        var profile = new Profile
        {
            Name = "closed",
            Kind = DatabaseKind.MySql,
            ConnectionString = $"Server=127.0.0.1;Port={port};User ID=u;Connection Timeout=2;Pooling=false",
        };
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => _driver.OpenAsync(
            profile, new ProfileSecrets(Secret, "K3y-Pa55;word"), AccessMode.ReadOnly, TestContext.Current.CancellationToken));

        var mapped = _driver.TranslateException(ex) ?? ex;
        foreach (var text in new[] { ex.ToString(), mapped.Message })
        {
            Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
            Assert.DoesNotContain("K3y-Pa55", text, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("Server=h;NoSuchOption=1")]
    [InlineData("Server=h;Port=notanumber")]
    public void An_invalid_connection_string_fails_without_echoing_it(string connectionString)
    {
        var ex = Assert.Throws<LocalMcpException>(() => MySqlDriver.BuildConnectionString(connectionString, Secret));
        Assert.Equal(ErrorCode.ConnectionFailed, ex.Code);
        Assert.DoesNotContain("NoSuchOption", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("notanumber", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Open_with_an_invalid_connection_string_is_connection_failed()
    {
        var profile = new Profile { Name = "bad", Kind = DatabaseKind.MySql, ConnectionString = "NoSuchOption=1" };
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() =>
            _driver.OpenAsync(profile, Secret, AccessMode.ReadOnly, TestContext.Current.CancellationToken));
        Assert.Equal(ErrorCode.ConnectionFailed, ex.Code);
    }

    [Fact]
    public void Session_setup_sets_the_access_mode_and_backslash_escapes()
    {
        var readOnly = MySqlDriver.SessionSetupSql(AccessMode.ReadOnly);
        var readWrite = MySqlDriver.SessionSetupSql(AccessMode.ReadWrite);
        Assert.StartsWith("SET SESSION TRANSACTION READ ONLY;", readOnly, StringComparison.Ordinal);
        Assert.StartsWith("SET SESSION TRANSACTION READ WRITE;", readWrite, StringComparison.Ordinal);
        Assert.Contains("NO_BACKSLASH_ESCAPES", readOnly, StringComparison.Ordinal);
        Assert.Contains("NO_BACKSLASH_ESCAPES", readWrite, StringComparison.Ordinal);
        Assert.Contains("ANSI_QUOTES", readOnly, StringComparison.Ordinal);
        Assert.Contains("ANSI_QUOTES", readWrite, StringComparison.Ordinal);
    }

    [Fact]
    public void Connection_string_forces_backslash_escaping_of_parameters()
    {
        var built = new MySqlConnectionStringBuilder(MySqlDriver.BuildConnectionString("Server=h;No Backslash Escapes=true", secret: null));
        Assert.False(built.NoBackslashEscapes);
    }

    [Theory]
    [InlineData("SELECT 1 /*!; SET SESSION TRANSACTION READ WRITE; DROP TABLE t; SELECT /* */ 1")]
    [InlineData("SELECT 1 /*M! ; DROP TABLE t */")]
    [InlineData("SELECT 1; DROP TABLE t")]
    public void Statements_the_server_would_split_are_usage_errors(string sql)
    {
        using var command = new MySqlCommand(sql);
        var ex = Assert.Throws<LocalMcpException>(() => _driver.BindParameters(command, []));
        Assert.Equal(ErrorCode.Usage, ex.Code);
    }

    [Fact]
    public void Parameters_are_named_p1_to_pn_in_order()
    {
        using var command = new MySqlCommand("SELECT @p1, @p2, @p3, @p4, @p5, @p6, '?'");
        _driver.BindParameters(command, [null, "x", 5L, 1.5, 1.25m, true]);

        Assert.Equal(["@p1", "@p2", "@p3", "@p4", "@p5", "@p6"], command.Parameters.Cast<MySqlParameter>().Select(p => p.ParameterName));
        Assert.Equal<object>([DBNull.Value, "x", 5L, 1.5, 1.25m, true], command.Parameters.Cast<MySqlParameter>().Select(p => p.Value!));
    }

    [Fact]
    public void Binding_needs_the_command_text_first()
    {
        // The statement check runs in BindParameters; fail closed when there is nothing to check.
        using var command = new MySqlCommand();
        Assert.Throws<InvalidOperationException>(() => _driver.BindParameters(command, ["a"]));
    }

    [Fact]
    public void A_bare_question_mark_is_a_usage_error()
    {
        // The SQL lexer turns ?? into ?; MySqlConnector would bind that ? to @p1's value.
        using var command = new MySqlCommand("SELECT @p1, ?");
        var ex = Assert.Throws<LocalMcpException>(() => _driver.BindParameters(command, [1L]));
        Assert.Equal(ErrorCode.Usage, ex.Code);
    }

    [Fact]
    public void Unsupported_parameter_types_are_usage_errors()
    {
        using var command = new MySqlCommand("SELECT @p1");
        var ex = Assert.Throws<LocalMcpException>(() => _driver.BindParameters(command, [new object()]));
        Assert.Equal(ErrorCode.Usage, ex.Code);
    }

    [Theory]
    [InlineData(1792, "25006", ErrorCode.ReadOnlyViolation)]
    [InlineData(1290, "HY000", ErrorCode.QueryError)]
    [InlineData(3024, "HY000", ErrorCode.Timeout)]
    [InlineData(1969, "70100", ErrorCode.Timeout)]
    [InlineData(1317, "70100", ErrorCode.Timeout)]
    [InlineData(1205, "HY000", ErrorCode.Timeout)]
    [InlineData(1045, "28000", ErrorCode.ConnectionFailed)]
    [InlineData(1049, "42000", ErrorCode.ConnectionFailed)]
    [InlineData(1042, "08S01", ErrorCode.ConnectionFailed)]
    [InlineData(2013, "HY000", ErrorCode.ConnectionFailed)]
    [InlineData(1064, "42000", ErrorCode.QueryError)]
    [InlineData(1146, "42S02", ErrorCode.QueryError)]
    public void Server_errors_map_to_spec_codes(int number, string sqlState, ErrorCode expected)
    {
        var translated = _driver.TranslateException(CreateMySqlException(number, sqlState, "Some server message"));
        Assert.NotNull(translated);
        Assert.Equal(expected, translated.Code);
        Assert.Contains("Some server message", translated.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Client_side_command_timeout_is_timeout()
    {
        var translated = _driver.TranslateException(
            CreateMySqlException((int)MySqlErrorCode.CommandTimeoutExpired, null, "The Command Timeout expired before the operation completed."));
        Assert.Equal(ErrorCode.Timeout, translated!.Code);
    }

    [Fact]
    public void Network_failures_are_connection_failed()
    {
        Assert.Equal(ErrorCode.ConnectionFailed, _driver.TranslateException(new SocketException((int)SocketError.ConnectionRefused))!.Code);
        Assert.Equal(ErrorCode.ConnectionFailed, _driver.TranslateException(new IOException("broken pipe"))!.Code);
    }

    [Fact]
    public void Unknown_exceptions_are_not_translated_and_ours_pass_through()
    {
        Assert.Null(_driver.TranslateException(new InvalidOperationException("x")));
        var ours = new LocalMcpException(ErrorCode.Usage, "u");
        Assert.Same(ours, _driver.TranslateException(ours));
    }

    [Fact]
    public void Passwords_in_messages_are_redacted()
    {
        var translated = _driver.TranslateException(
            CreateMySqlException(1064, "42000", $"near 'Server=h;Password={Secret}' and pwd = \"{Secret}\""));
        Assert.DoesNotContain(Secret, translated!.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Pa55", translated.Message, StringComparison.Ordinal);
        Assert.Contains("Password=***", translated.Message, StringComparison.Ordinal);
    }

    /// <summary>MySqlException has no public constructor; use the internal one the library uses for server errors.</summary>
    private static MySqlException CreateMySqlException(int number, string? sqlState, string message)
    {
        var ctor = typeof(MySqlException)
            .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .Single(c => c.GetParameters().Select(p => p.ParameterType).SequenceEqual([typeof(MySqlErrorCode), typeof(string), typeof(string)]));
        return (MySqlException)ctor.Invoke([(MySqlErrorCode)number, sqlState, message]);
    }
}
