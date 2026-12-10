using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data.Postgres;
using Npgsql;

namespace LocalMcp.Core.Tests.Data.Postgres;

public sealed class PostgresConnectionStringTests
{
    private static Profile ProfileWith(string connectionString) => new()
    {
        Name = "pg-test",
        Kind = DatabaseKind.PostgreSql,
        ConnectionString = connectionString,
    };

    private static NpgsqlConnectionStringBuilder Build(string connectionString, string? secret, AccessMode mode) =>
        new(PostgresConnectionStrings.Build(ProfileWith(connectionString), secret, mode));

    [Fact]
    public void Read_only_mode_starts_the_session_read_only()
    {
        var builder = Build("Host=db;Database=app;Username=reader", "pw", AccessMode.ReadOnly);
        Assert.Equal("-c default_transaction_read_only=on", builder.Options);
    }

    [Fact]
    public void Read_write_mode_adds_no_startup_option()
    {
        var builder = Build("Host=db;Database=app;Username=writer", "pw", AccessMode.ReadWrite);
        Assert.True(string.IsNullOrEmpty(builder.Options));
    }

    [Fact]
    public void Read_only_and_read_write_connections_use_different_pools()
    {
        // Npgsql keys its pools by connection string, so the two modes can never share a
        // pooled physical connection.
        var profile = ProfileWith("Host=db;Database=app;Username=u");
        Assert.NotEqual(
            PostgresConnectionStrings.Build(profile, "pw", AccessMode.ReadOnly),
            PostgresConnectionStrings.Build(profile, "pw", AccessMode.ReadWrite));
    }

    [Fact]
    public void Existing_options_are_kept_and_the_read_only_option_comes_last()
    {
        // When a setting appears twice in the startup options the later one wins, so a profile
        // cannot switch read-only mode off with its own -c option.
        var builder = Build(
            "Host=db;Options='-c search_path=app -c default_transaction_read_only=off'",
            null,
            AccessMode.ReadOnly);
        Assert.Equal("-c search_path=app -c default_transaction_read_only=off -c default_transaction_read_only=on", builder.Options);
    }

    [Fact]
    public void Secret_becomes_the_password()
    {
        Assert.Equal("s3cret", Build("Host=db;Username=u", "s3cret", AccessMode.ReadOnly).Password);
        Assert.Null(Build("Host=db;Username=u", null, AccessMode.ReadOnly).Password);
    }

    [Fact]
    public void Client_key_password_becomes_the_ssl_password()
    {
        var profile = ProfileWith("Host=db;Username=u;SSL Mode=VerifyFull;SSL Certificate=C:\\certs\\client.crt;SSL Key=C:\\certs\\client.key");
        var builder = new NpgsqlConnectionStringBuilder(
            PostgresConnectionStrings.Build(profile, new ProfileSecrets("s3cret", "k3y-pass"), AccessMode.ReadOnly));

        Assert.Equal("s3cret", builder.Password);
        Assert.Equal("k3y-pass", builder.SslPassword);
        Assert.Equal("C:\\certs\\client.key", builder.SslKey);
        Assert.Equal(SslMode.VerifyFull, builder.SslMode);
        Assert.False(builder.PersistSecurityInfo);
    }

    [Fact]
    public void Without_a_client_key_password_none_is_set()
    {
        var profile = ProfileWith("Host=db;Username=u");
        Assert.True(string.IsNullOrEmpty(new NpgsqlConnectionStringBuilder(
            PostgresConnectionStrings.Build(profile, new ProfileSecrets("pw"), AccessMode.ReadOnly)).SslPassword));
        Assert.True(string.IsNullOrEmpty(new NpgsqlConnectionStringBuilder(
            PostgresConnectionStrings.Build(profile, ProfileSecrets.None, AccessMode.ReadOnly)).Password));

        // The string overload is the same as secrets with only a password.
        Assert.Equal(
            PostgresConnectionStrings.Build(profile, "pw", AccessMode.ReadWrite),
            PostgresConnectionStrings.Build(profile, new ProfileSecrets("pw"), AccessMode.ReadWrite));
    }

    [Fact]
    public void Pool_reset_and_security_settings_are_forced()
    {
        var builder = Build("Host=db;No Reset On Close=true;Persist Security Info=true", "pw", AccessMode.ReadWrite);
        Assert.False(builder.NoResetOnClose);
        Assert.False(builder.PersistSecurityInfo);
        Assert.Equal(ArrayNullabilityMode.PerInstance, builder.ArrayNullabilityMode);
    }

    [Fact]
    public void Application_name_defaults_to_local_mcp_but_a_profile_can_set_its_own()
    {
        Assert.Equal("local-mcp", Build("Host=db", null, AccessMode.ReadOnly).ApplicationName);
        Assert.Equal("reports", Build("Host=db;Application Name=reports", null, AccessMode.ReadOnly).ApplicationName);
    }

    [Fact]
    public void Invalid_connection_string_fails_without_echoing_it()
    {
        var e = Assert.Throws<LocalMcpException>(() =>
            PostgresConnectionStrings.Build(ProfileWith("Host=db;NotAKeyword=hunter2"), "pw", AccessMode.ReadOnly));
        Assert.Equal(ErrorCode.ConnectionFailed, e.Code);
        Assert.Contains("pg-test", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Host=", e.Message, StringComparison.Ordinal);
        Assert.Null(e.InnerException);
    }
}
