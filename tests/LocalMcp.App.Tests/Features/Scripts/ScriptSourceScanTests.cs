using LocalMcp.App.Features.Scripts;

namespace LocalMcp.App.Tests.Features.Scripts;

/// <summary>WP 7C: the best-effort scan the review of an imported script shows.</summary>
public sealed class ScriptSourceScanTests
{
    [Fact]
    public void Finds_profile_names_written_as_literals_in_open_calls()
    {
        var scan = ScriptSourceScan.Of("""
            const a = open('crm');
            const b = open("sales" );
            const c = open(`archive`);
            const d = open( 'it\'s' , { x: 1 });
            const e = open('CRM');
            output([a, b, c, d, e]);
            """);

        Assert.Equal(["crm", "sales", "archive", "it's"], scan.OpenedProfiles);
        Assert.False(scan.OpensComputedName);
        Assert.False(scan.CallsExec);
    }

    [Fact]
    public void A_name_built_at_run_time_is_flagged_not_listed()
    {
        var scan = ScriptSourceScan.Of("""
            const a = open(args[0]);
            const b = open(`db_${args[1]}`);
            const c = open('crm' + suffix);
            const d = open('known');
            """);

        Assert.Equal(["known"], scan.OpenedProfiles);
        Assert.True(scan.OpensComputedName);
    }

    [Fact]
    public void Other_functions_named_like_open_are_not_calls_of_it()
    {
        var scan = ScriptSourceScan.Of("x.open('no'); reopen('no'); open_db('no'); $open('no'); output(1);");

        Assert.Empty(scan.OpenedProfiles);
        Assert.False(scan.OpensComputedName);
    }

    [Theory]
    [InlineData("open('a').exec('delete from t')", true)]
    [InlineData("const c = open('a'); c.exec ('update t set x = 1');", true)]
    [InlineData("const c = open('a'); c['exec']('update t set x = 1');", true)]
    [InlineData("// no exec here, but the word counts\nopen('a').query('select 1')", true)]
    [InlineData("open('a').query('select executed_at from runs')", false)]
    [InlineData("const executor = 1; output(execs);", false)]
    [InlineData("", false)]
    public void Any_exec_word_counts_as_a_write(string source, bool writes)
    {
        Assert.Equal(writes, ScriptSourceScan.Of(source).CallsExec);
    }
}
