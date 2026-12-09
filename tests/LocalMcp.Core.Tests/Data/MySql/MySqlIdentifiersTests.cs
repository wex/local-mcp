using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data.MySql;

namespace LocalMcp.Core.Tests.Data.MySql;

public sealed class MySqlIdentifiersTests
{
    [Theory]
    [InlineData("orders", null, "orders")]
    [InlineData("shop.orders", "shop", "orders")]
    [InlineData("`shop`.`orders`", "shop", "orders")]
    [InlineData("shop.`orders`", "shop", "orders")]
    [InlineData("`we.ird`.`t.1`", "we.ird", "t.1")]
    [InlineData("`a``b`", null, "a`b")]
    [InlineData("\"shop\".\"orders\"", "shop", "orders")]
    [InlineData("  orders  ", null, "orders")]
    [InlineData("`with space`", null, "with space")]
    public void Qualified_names_are_split(string input, string? schema, string name)
    {
        var (s, n) = MySqlIdentifiers.ParseQualifiedName(input);
        Assert.Equal(schema, s);
        Assert.Equal(name, n);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a.b.c")]
    [InlineData("a.")]
    [InlineData(".a")]
    [InlineData("`a")]
    [InlineData("``")]
    [InlineData("a b")]
    [InlineData("`a`b")]
    [InlineData("a`b`")]
    public void Malformed_names_are_usage_errors(string input)
    {
        var ex = Assert.Throws<LocalMcpException>(() => MySqlIdentifiers.ParseQualifiedName(input));
        Assert.Equal(ErrorCode.Usage, ex.Code);
    }

    [Fact]
    public void A_schema_name_has_one_part()
    {
        Assert.Equal("my.db", MySqlIdentifiers.ParseSingleName("`my.db`"));
        Assert.Equal("shop", MySqlIdentifiers.ParseSingleName("shop"));
        Assert.Equal(ErrorCode.Usage, Assert.Throws<LocalMcpException>(() => MySqlIdentifiers.ParseSingleName("a.b")).Code);
    }

    [Theory]
    [InlineData("int unsigned", "INT UNSIGNED")]
    [InlineData("varchar(255)", "VARCHAR(255)")]
    [InlineData("enum('a','B','it''s')", "ENUM('a','B','it''s')")]
    [InlineData("set('x\\'y','z') ", "SET('x\\'y','z') ")]
    [InlineData("decimal(10,2) unsigned zerofill", "DECIMAL(10,2) UNSIGNED ZEROFILL")]
    public void Column_types_are_upper_cased_outside_quotes(string input, string expected) =>
        Assert.Equal(expected, MySqlIdentifiers.UpperOutsideQuotes(input));
}
