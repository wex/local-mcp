using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data.Postgres;

namespace LocalMcp.Core.Tests.Data.Postgres;

public sealed class PostgresIdentifierTests
{
    private static string Describe(IReadOnlyList<IdentifierPart>? parts) =>
        parts is null ? "<invalid>" : string.Join("|", parts.Select(p => (p.Quoted ? "q:" : "u:") + p.Text));

    [Theory]
    [InlineData("users", "u:users")]
    [InlineData("public.users", "u:public|u:users")]
    [InlineData("  public . users  ", "u:public|u:users")]
    [InlineData("\"Order Lines\"", "q:Order Lines")]
    [InlineData("\"Mixed Case\".\"Order Lines\"", "q:Mixed Case|q:Order Lines")]
    [InlineData("\"a.b\".c", "q:a.b|u:c")]
    [InlineData("\"say \"\"hi\"\"\"", "q:say \"hi\"")]
    [InlineData("Sales.Orders", "u:Sales|u:Orders")]
    [InlineData("a.b.c", "u:a|u:b|u:c")]
    [InlineData("", "<invalid>")]
    [InlineData("   ", "<invalid>")]
    [InlineData("a.", "<invalid>")]
    [InlineData(".a", "<invalid>")]
    [InlineData("a..b", "<invalid>")]
    [InlineData("\"unterminated", "<invalid>")]
    [InlineData("\"\"", "<invalid>")]
    [InlineData("\"a\"b", "<invalid>")]
    [InlineData("a b", "<invalid>")]
    public void Parse_follows_postgresql_quoting(string input, string expected) =>
        Assert.Equal(expected, Describe(PostgresIdentifiers.Parse(input)));

    [Fact]
    public void Lookup_tries_postgresql_folding_first_then_the_name_as_written()
    {
        Assert.Equal(["\"public\".\"users\""], PostgresIdentifiers.LookupCandidates(PostgresIdentifiers.Parse("public.users")!));
        Assert.Equal(["\"users\"", "\"USERS\""], PostgresIdentifiers.LookupCandidates(PostgresIdentifiers.Parse("USERS")!));
        Assert.Equal(
            ["\"sales\".\"orders\"", "\"Sales\".\"Orders\""],
            PostgresIdentifiers.LookupCandidates(PostgresIdentifiers.Parse("Sales.Orders")!));
        Assert.Equal(
            ["\"Mixed Case\".\"Order Lines\""],
            PostgresIdentifiers.LookupCandidates(PostgresIdentifiers.Parse("\"Mixed Case\".\"Order Lines\"")!));
        Assert.Equal(["\"say \"\"hi\"\"\""], PostgresIdentifiers.LookupCandidates(PostgresIdentifiers.Parse("\"say \"\"hi\"\"\"")!));
    }

    [Fact]
    public void Folding_lowers_only_ascii_letters() =>
        Assert.Equal("äiti_Äiti", PostgresIdentifiers.Fold(new IdentifierPart("äITI_ÄITI", Quoted: false)));

    [Fact]
    public void Schema_name_candidates()
    {
        Assert.Equal(["public"], PostgresIdentifiers.NameCandidates("public"));
        Assert.Equal(["sales", "Sales"], PostgresIdentifiers.NameCandidates("Sales"));
        Assert.Equal(["Mixed Case"], PostgresIdentifiers.NameCandidates("\"Mixed Case\""));

        // Not a valid identifier: looked up as written.
        Assert.Equal(["Mixed Case"], PostgresIdentifiers.NameCandidates("Mixed Case"));
    }

    [Theory]
    [InlineData("r", TableKind.Table)]
    [InlineData("p", TableKind.Table)]
    [InlineData("f", TableKind.Table)]
    [InlineData("v", TableKind.View)]
    [InlineData("m", TableKind.View)]
    public void Relation_kinds(string relkind, TableKind expected) =>
        Assert.Equal(expected, PostgresIntrospection.KindOf(relkind));
}
