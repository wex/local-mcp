using LocalMcp.App.Features.Project;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Features.Project;

/// <summary>What the first-use dialog says (WP 12F).</summary>
public sealed class FirstUseViewModelTests
{
    private static FirstUseViewModel For(FirstUseSummary summary, FakeFirstUse? firstUse = null) =>
        new(summary, firstUse ?? new FakeFirstUse { Pending = summary });

    [Fact]
    public void It_names_the_project_and_counts_what_it_holds()
    {
        using var _ = UiCulture.Use("en-US");
        var vm = For(FirstUseSamples.Loud);

        Assert.Equal("Use the project 'Sales 2026' on this computer?", vm.Title);
        Assert.Equal(
            ["Database profiles", "APIs", "JavaScript scripts", "Python scripts", "Saved workspaces", "Shared folders"],
            vm.Counts.Select(c => c.Label));
        Assert.Equal(["5", "3", "2", 1200.ToString("N0", System.Globalization.CultureInfo.CurrentCulture), "1", "2"], vm.Counts.Select(c => c.Value));
    }

    [Fact]
    public void The_warning_lists_whatever_acts_without_asking()
    {
        var vm = For(FirstUseSamples.Loud);

        Assert.True(vm.HasWarning);
        Assert.Equal(
            [
                "Agents may write to these profiles and APIs without asking (write mode Allow): warehouse, crm",
                "These saved scripts are marked to write or to run without asking: runner, writer",
                "Python is on: agents can ask to run Python code on this computer. It runs without a sandbox, as you.",
            ],
            vm.Warnings);
    }

    [Fact]
    public void There_is_no_warning_when_nothing_acts_without_asking()
    {
        var vm = For(FirstUseSamples.Quiet);

        Assert.False(vm.HasWarning);
        Assert.Empty(vm.Warnings);
    }

    [Theory]
    [InlineData("writes", "write mode Allow")]
    [InlineData("scripts", "saved scripts")]
    [InlineData("python", "Python is on")]
    public void Each_kind_alone_is_enough_for_the_warning(string kind, string expected)
    {
        var summary = kind switch
        {
            "writes" => FirstUseSamples.Quiet with { WritesWithoutAsking = ["crm"] },
            "scripts" => FirstUseSamples.Quiet with { ScriptsWithoutAsking = ["writer"] },
            _ => FirstUseSamples.Quiet with { PythonOn = true },
        };

        var vm = For(summary);

        Assert.True(vm.HasWarning);
        Assert.Contains(expected, Assert.Single(vm.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void It_says_what_happens_whichever_choice_is_made()
    {
        var vm = For(FirstUseSamples.Loud);

        Assert.Equal(3, vm.EitherWay.Count);
        Assert.Equal("Shared folders that point outside the project are removed: documents", vm.EitherWay[0]);
        Assert.Equal("SQLite profiles whose database is outside the project are turned off for agents: elsewhere", vm.EitherWay[1]);
        Assert.StartsWith("Profiles and APIs whose password or key must be typed again on this computer: 4.", vm.EitherWay[2], StringComparison.Ordinal);
    }

    [Fact]
    public void A_project_that_stays_inside_its_folder_says_so()
    {
        var vm = For(FirstUseSamples.Quiet);

        Assert.Equal(["Nothing in the project points outside its folder, and nothing in it needs a password or a key."], vm.EitherWay);
    }

    [Fact]
    public async Task An_answer_can_be_given_once()
    {
        var firstUse = new FakeFirstUse { Pending = FirstUseSamples.Loud };
        var vm = For(FirstUseSamples.Loud, firstUse);
        var closes = 0;
        vm.CloseRequested += (_, _) => closes++;
        Assert.True(vm.UseAsIsCommand.CanExecute(null));
        Assert.True(vm.ReviewFirstCommand.CanExecute(null));

        await vm.ReviewFirstCommand.ExecuteAsync(null);

        Assert.Equal(FirstUseOutcome.Reviewed, vm.Outcome);
        Assert.Null(vm.Error);
        Assert.False(vm.IsBusy);
        Assert.Equal(1, closes);
        Assert.False(vm.UseAsIsCommand.CanExecute(null));
        Assert.False(vm.ReviewFirstCommand.CanExecute(null));

        // A second click that still got through changes nothing.
        await vm.UseAsIsCommand.ExecuteAsync(null);
        Assert.Equal("review", firstUse.Answer);
        Assert.Equal(FirstUseOutcome.Reviewed, vm.Outcome);
        Assert.Equal(1, closes);
    }

    [Fact]
    public async Task A_failed_answer_cannot_be_given_again_in_the_same_dialog()
    {
        var firstUse = new FakeFirstUse { Pending = FirstUseSamples.Loud, FailWith = new LocalMcpException(ErrorCode.Internal, "No.") };
        var vm = For(FirstUseSamples.Loud, firstUse);

        await vm.UseAsIsCommand.ExecuteAsync(null);

        Assert.Equal(FirstUseOutcome.Failed, vm.Outcome);
        Assert.Equal("No.", vm.Error);
        Assert.False(vm.ReviewFirstCommand.CanExecute(null));
        Assert.Null(firstUse.Answer);
    }

    [Fact]
    public void It_is_asked_in_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");
        var vm = For(FirstUseSamples.Loud);

        Assert.Equal("Käytetäänkö projektia ”Sales 2026” tällä tietokoneella?", vm.Title);
        Assert.Equal("Tietokantaprofiileja", vm.Counts[0].Label);
        Assert.StartsWith("Agentit saavat kirjoittaa näihin profiileihin ja rajapintoihin kysymättä", vm.Warnings[0], StringComparison.Ordinal);
        Assert.EndsWith("warehouse, crm", vm.Warnings[0], StringComparison.Ordinal);
        Assert.StartsWith("Projektin ulkopuolelle osoittavat jaetut kansiot poistetaan: documents", vm.EitherWay[0], StringComparison.Ordinal);
    }
}
