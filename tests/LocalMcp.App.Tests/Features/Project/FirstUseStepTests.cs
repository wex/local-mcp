using System.IO;
using LocalMcp.App.Composition;
using LocalMcp.App.Features.Project;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Runtime;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.App.Tests.Features.Project;

/// <summary>The first-use start-up step (WP 12F): what each way of leaving the dialog does to the start.</summary>
public sealed class FirstUseStepTests
{
    private readonly FakeFirstUse _firstUse = new() { Pending = FirstUseSamples.Loud };
    private readonly FakeFirstUseDialog _dialog = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FirstUseStep Step => new(_firstUse, _dialog);

    [Fact]
    public async Task Nothing_pending_goes_on_without_a_dialog()
    {
        _firstUse.Pending = null;

        Assert.True(await Step.RunAsync(Ct));

        Assert.Empty(_dialog.Shown);
        Assert.Empty(_dialog.Errors);
        Assert.Null(_firstUse.Answer);
    }

    [Fact]
    public async Task The_dialog_shows_the_pending_summary()
    {
        await Step.RunAsync(Ct);

        Assert.Same(FirstUseSamples.Loud.WritesWithoutAsking[0], Assert.Single(_dialog.Shown).Summary.WritesWithoutAsking[0]);
        Assert.Equal("Sales 2026", _dialog.Shown[0].Summary.ProjectName);
    }

    [Fact]
    public async Task Use_as_is_goes_on()
    {
        _dialog.OnShow = vm => vm.UseAsIsCommand.ExecuteAsync(null);

        Assert.True(await Step.RunAsync(Ct));

        Assert.Equal("as-is", _firstUse.Answer);
        Assert.Equal(FirstUseOutcome.UsedAsIs, _dialog.Shown[0].Outcome);
        Assert.Equal(1, _dialog.CloseRequests);
        Assert.Empty(_dialog.Errors);
    }

    [Fact]
    public async Task Review_first_goes_on()
    {
        _dialog.OnShow = vm => vm.ReviewFirstCommand.ExecuteAsync(null);

        Assert.True(await Step.RunAsync(Ct));

        Assert.Equal("review", _firstUse.Answer);
        Assert.Equal(FirstUseOutcome.Reviewed, _dialog.Shown[0].Outcome);
        Assert.Equal(1, _dialog.CloseRequests);
        Assert.Empty(_dialog.Errors);
    }

    [Fact]
    public async Task Closing_the_window_ends_the_app_and_changes_nothing()
    {
        Assert.False(await Step.RunAsync(Ct));

        Assert.Null(_firstUse.Answer);
        Assert.NotNull(_firstUse.Pending);
        Assert.Equal(FirstUseOutcome.Unanswered, Assert.Single(_dialog.Shown).Outcome);
        Assert.Equal(0, _dialog.CloseRequests);

        // Nothing went wrong, so there is nothing to tell.
        Assert.Empty(_dialog.Errors);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_answer_that_fails_is_shown_and_ends_the_app(bool review)
    {
        _firstUse.FailWith = new LocalMcpException(ErrorCode.Internal, "The profiles file 'profiles.json' could not be saved: Access is denied.");
        _dialog.OnShow = vm => review ? vm.ReviewFirstCommand.ExecuteAsync(null) : vm.UseAsIsCommand.ExecuteAsync(null);

        Assert.False(await Step.RunAsync(Ct));

        Assert.Null(_firstUse.Answer);
        Assert.Equal(FirstUseOutcome.Failed, _dialog.Shown[0].Outcome);
        Assert.Equal(1, _dialog.CloseRequests);
        var error = Assert.Single(_dialog.Errors);
        Assert.Contains("The profiles file 'profiles.json' could not be saved: Access is denied.", error, StringComparison.Ordinal);
        Assert.Contains("asks again at the next start", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_answer_is_shown_in_the_users_language()
    {
        using var _ = UiCulture.Use("fi-FI");
        _firstUse.FailWith = CoreText.Error(ErrorCode.Internal, "FirstUse.AnswerNotSaved", @"D:\p\project\machine\x\first-use.json", "Access is denied.");
        _dialog.OnShow = vm => vm.ReviewFirstCommand.ExecuteAsync(null);

        Assert.False(await Step.RunAsync(Ct));

        var error = Assert.Single(_dialog.Errors);
        Assert.Contains(@"Vastaustasi ei voitu tallentaa tiedostoon 'D:\p\project\machine\x\first-use.json': Access is denied.", error, StringComparison.Ordinal);
        Assert.StartsWith("Projektia ei voitu muuttaa valintasi mukaan", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_io_failure_of_an_answer_ends_the_app_too()
    {
        _firstUse.FailWith = new IOException("The device is not ready.");
        _dialog.OnShow = vm => vm.UseAsIsCommand.ExecuteAsync(null);

        Assert.False(await Step.RunAsync(Ct));

        Assert.Contains("The device is not ready.", Assert.Single(_dialog.Errors), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_project_that_cannot_be_read_is_reported_and_ends_the_app()
    {
        var step = new FirstUseStep(new UnreadableFirstUse(new LocalMcpException(ErrorCode.Internal, "The profiles file 'profiles.json' cannot be used: it is not valid JSON.")), _dialog);

        Assert.False(await step.RunAsync(Ct));

        Assert.Empty(_dialog.Shown);
        var error = Assert.Single(_dialog.Errors);
        Assert.StartsWith("The project's settings could not be read", error, StringComparison.Ordinal);
        Assert.Contains("it is not valid JSON.", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_step_is_registered_after_the_folder_checks_and_passes_in_an_installed_copy()
    {
        var paths = AppPaths.ForTemp();
        try
        {
            using var host = AppComposition.BuildHost([], s => s.AddSingleton(paths).AddSingleton<IFirstUseDialog>(_dialog));

            var step = Assert.Single(host.Services.GetServices<IStartupStep>().OfType<FirstUseStep>());
            Assert.Equal(200, step.Order);
            Assert.IsNotType<FakeFirstUse>(host.Services.GetRequiredService<IFirstUse>());
            Assert.True(await step.RunAsync(Ct));
            Assert.Empty(_dialog.Shown);
            Assert.Empty(_dialog.Errors);
        }
        finally
        {
            ShellTestSupport.DeleteQuietly(paths);
        }
    }

    [Fact]
    public void The_window_is_the_default_dialog()
    {
        var services = new ServiceCollection();
        new ProjectModule().Register(services);

        Assert.Equal(typeof(WindowFirstUseDialog), Assert.Single(services, d => d.ServiceType == typeof(IFirstUseDialog)).ImplementationType);
        Assert.Equal(typeof(FirstUseStep), Assert.Single(services, d => d.ServiceType == typeof(IStartupStep)).ImplementationType);

        // Registering twice (a module scanned again) does not add the step twice.
        new ProjectModule().Register(services);
        Assert.Single(services, d => d.ServiceType == typeof(IStartupStep));
    }
}
