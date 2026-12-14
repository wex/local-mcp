using System.ComponentModel;
using System.Globalization;
using LocalMcp.App.Features.Scripts;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Features.Scripts;

/// <summary>WP 10C: the Python section of the Scripts page (PLAN 7h).</summary>
public sealed class PythonSectionTests
{
    private readonly InMemoryPythonSettings _settings = new();
    private readonly ScriptablePythonRuntime _runtime = new();
    private readonly RecordingConfirmation _confirm = new();

    private PythonSectionViewModel Section() => new(_settings, _runtime, _confirm);

    [Fact]
    public void Python_is_off_by_default()
    {
        using var section = Section();

        Assert.True(section.IsAvailable);
        Assert.False(section.Enabled);
        Assert.Equal("Off", section.SummaryText);
    }

    [Fact]
    public async Task Turning_python_on_asks_first_with_the_warning_and_stores_the_answer()
    {
        using var section = Section();
        _confirm.Answer = true;

        Assert.True(await section.SetEnabledAsync(true));

        var (title, message) = Assert.Single(_confirm.Questions);
        Assert.Equal("Allow Python scripts", title);
        Assert.Contains("without a sandbox, as you", message, StringComparison.Ordinal);
        Assert.Contains("read and change your files, use the network and any device", message, StringComparison.Ordinal);
        Assert.Contains("Each new piece of code an agent writes asks you first", message, StringComparison.Ordinal);
        Assert.Contains("cloud (remote) clients never can", message, StringComparison.Ordinal);
        Assert.True(_settings.Current.Enabled);
        Assert.True(section.Enabled);
        Assert.Equal("On · Ready", section.SummaryText);
        Assert.StartsWith("Python scripts are allowed.", section.InfoMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Declining_the_warning_leaves_python_off_and_the_switch_shows_it()
    {
        using var section = Section();
        _confirm.Answer = false;
        var changed = new List<string?>();
        section.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        // The check box toggled itself before the command ran.
        await section.ToggleEnabledCommand.ExecuteAsync(null);

        Assert.Single(_confirm.Questions);
        Assert.False(_settings.Current.Enabled);
        Assert.False(section.Enabled);
        Assert.Contains(nameof(PythonSectionViewModel.Enabled), changed);
        Assert.Null(section.InfoMessage);
    }

    [Fact]
    public async Task Turning_python_off_needs_no_confirmation()
    {
        await _settings.SaveAsync(new PythonSettings { Enabled = true }, TestContext.Current.CancellationToken);
        using var section = Section();
        Assert.True(section.Enabled);

        await section.ToggleEnabledCommand.ExecuteAsync(null);

        Assert.Empty(_confirm.Questions);
        Assert.False(_settings.Current.Enabled);
        Assert.False(section.Enabled);
        Assert.StartsWith("Python scripts are turned off.", section.InfoMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_switch_keeps_the_stored_limits()
    {
        await _settings.SaveAsync(new PythonSettings { Timeout = TimeSpan.FromMinutes(5), AllowedPackages = ["pyserial"] }, TestContext.Current.CancellationToken);
        using var section = Section();
        section.TimeoutSecondsText = "7"; // typed, not saved

        await section.SetEnabledAsync(true);

        Assert.Equal(TimeSpan.FromMinutes(5), _settings.Current.Timeout);
        Assert.Equal(["pyserial"], _settings.Current.AllowedPackages);
        Assert.True(_settings.Current.Enabled);
    }

    [Theory]
    [InlineData(PythonRuntimeState.NotInstalled, "Not installed", true, false, false)]
    [InlineData(PythonRuntimeState.Installing, "Installing...", false, false, false)]
    [InlineData(PythonRuntimeState.Ready, "Ready", false, true, true)]
    [InlineData(PythonRuntimeState.Failed, "Failed", false, true, false)]
    public void The_status_says_where_the_runtime_stands_and_offers_the_buttons_that_fit(
        PythonRuntimeState state, string text, bool install, bool repair, bool clear)
    {
        _runtime.Status = new PythonRuntimeStatus(state, "0.13.14", "3.14.10", 3 * 1024 * 1024, state == PythonRuntimeState.Failed ? "The download failed." : null);
        using var section = Section();

        Assert.Equal(text, section.StateText);
        Assert.Equal("uv 0.13.14 · Python 3.14.10", section.VersionsText);
        Assert.Equal("3 MiB", section.CacheText);
        Assert.Equal(install, section.InstallCommand.CanExecute(null));
        Assert.Equal(repair, section.RepairCommand.CanExecute(null));
        Assert.Equal(clear, section.ClearCacheCommand.CanExecute(null));
        Assert.Equal(state == PythonRuntimeState.Installing, section.IsWorking);
        Assert.Equal(state == PythonRuntimeState.Failed ? "The download failed." : null, section.Problem);
    }

    [Fact]
    public void An_unknown_cache_size_says_so()
    {
        _runtime.Status = new PythonRuntimeStatus(PythonRuntimeState.Ready, "0.13.14", "3.14.10", null);
        using var section = Section();

        Assert.Equal("Unknown", section.CacheText);
    }

    [Fact]
    public void An_update_needed_shows_the_versions_and_can_be_installed()
    {
        _runtime.Status = new PythonRuntimeStatus(PythonRuntimeState.UpdateNeeded, "0.13.15", "3.14.11", 0, "uv 0.13.14 and Python 3.14.10 are installed; this version needs uv 0.13.15 and Python 3.14.11.");
        using var section = Section();

        Assert.Equal("Update needed", section.StateText);
        Assert.Contains("0.13.15", section.Problem, StringComparison.Ordinal);
        Assert.True(section.CanInstall);
        Assert.True(section.InstallCommand.CanExecute(null));
    }

    [Fact]
    public void A_status_change_updates_the_section()
    {
        _runtime.Status = new PythonRuntimeStatus(PythonRuntimeState.NotInstalled, "0.13.14", "3.14", null);
        using var section = Section();
        var changed = new List<string?>();
        section.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        _runtime.Status = new PythonRuntimeStatus(PythonRuntimeState.Ready, "0.13.14", "3.14.10", 0);

        Assert.Contains(nameof(PythonSectionViewModel.StateText), changed);
        Assert.Contains(nameof(PythonSectionViewModel.CanInstall), changed);
        Assert.Equal("Ready", section.StateText);
        Assert.False(section.InstallCommand.CanExecute(null));

        // Not listening any more: the view was unloaded.
        section.StopListening();
        changed.Clear();
        _runtime.Status = _runtime.Status with { State = PythonRuntimeState.Failed };
        Assert.Empty(changed);
    }

    [Fact]
    public async Task Install_runs_with_a_busy_state_and_reports_success()
    {
        _runtime.Status = new PythonRuntimeStatus(PythonRuntimeState.NotInstalled, "0.13.14", "3.14", null);
        using var section = Section();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runtime.Gate = gate;

        var install = section.InstallCommand.ExecuteAsync(null);

        Assert.True(section.IsBusy);
        Assert.True(section.IsWorking);
        Assert.Equal("Downloading and installing uv and Python...", section.BusyText);
        Assert.False(section.InstallCommand.CanExecute(null));
        Assert.False(section.RepairCommand.CanExecute(null));

        gate.SetResult();
        await install;

        Assert.Equal(["install"], _runtime.Calls);
        Assert.False(section.IsBusy);
        Assert.Null(section.BusyText);
        Assert.Null(section.ErrorMessage);
        Assert.Equal("Python is installed and ready.", section.InfoMessage);
        Assert.Equal("Ready", section.StateText);
        Assert.True(section.RepairCommand.CanExecute(null));
        Assert.True(section.ClearCacheCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_failed_install_shows_the_error_and_the_problem()
    {
        _runtime.Status = new PythonRuntimeStatus(PythonRuntimeState.NotInstalled, "0.13.14", "3.14", null);
        _runtime.Failure = new LocalMcpException(ErrorCode.ConnectionFailed, "uv could not be downloaded: the host was not found.");
        using var section = Section();

        await section.InstallCommand.ExecuteAsync(null);

        Assert.Equal("uv could not be downloaded: the host was not found.", section.ErrorMessage);
        Assert.Null(section.InfoMessage);
        Assert.False(section.IsBusy);
        Assert.Equal("Failed", section.StateText);
        Assert.Equal("uv could not be downloaded: the host was not found.", section.Problem);
        Assert.True(section.RepairCommand.CanExecute(null));
    }

    [Fact]
    public async Task Repair_and_clear_cache_report_their_outcome()
    {
        _runtime.Status = new PythonRuntimeStatus(PythonRuntimeState.Ready, "0.13.14", "3.14.10", 5 * 1024 * 1024);
        using var section = Section();

        await section.ClearCacheCommand.ExecuteAsync(null);
        Assert.Equal("The package cache was cleared.", section.InfoMessage);
        Assert.Equal("0 bytes", section.CacheText);

        await section.RepairCommand.ExecuteAsync(null);
        Assert.Equal("uv and Python were installed again.", section.InfoMessage);
        Assert.Equal(["clear", "repair"], _runtime.Calls);

        _runtime.Failure = new LocalMcpException(ErrorCode.Usage, "The cache cannot be cleared while a script runs.");
        await section.ClearCacheCommand.ExecuteAsync(null);
        Assert.Equal("The cache cannot be cleared while a script runs.", section.ErrorMessage);
    }

    [Fact]
    public async Task Runtime_errors_are_shown_in_the_ui_language()
    {
        using var _ = UiCulture.Use("fi-FI");
        _runtime.Status = new PythonRuntimeStatus(PythonRuntimeState.NotInstalled, "0.13.14", "3.14", null);
        _runtime.Failure = CoreText.Error(ErrorCode.ConnectionFailed, "Python.TimeoutRange", 30);
        using var section = Section();

        await section.InstallCommand.ExecuteAsync(null);

        Assert.Equal("Aikarajan on oltava 1 sekunnin ja 30 minuutin väliltä.", section.ErrorMessage);
        Assert.Equal("Epäonnistui", section.StateText);
    }

    [Fact]
    public async Task The_limits_are_filled_from_the_settings_and_saved()
    {
        await _settings.SaveAsync(new PythonSettings { Enabled = true, Timeout = TimeSpan.FromSeconds(90), MemoryLimitBytes = 512L * 1024 * 1024, AllowedPackages = ["pyserial", "bleak"] }, TestContext.Current.CancellationToken);
        using var section = Section();

        Assert.Equal("90", section.TimeoutSecondsText);
        Assert.Equal("512", section.MemoryLimitMiBText);
        Assert.Equal("= 512 MiB", section.MemoryLimitDisplay);
        Assert.Equal("pyserial" + Environment.NewLine + "bleak", section.AllowedPackagesText);

        section.TimeoutSecondsText = "1800";
        section.MemoryLimitMiBText = "2048";
        section.AllowedPackagesText = "PySerial\n\n  Paho_MQTT  \n# a comment\npyserial\nopcua.client";
        await section.SaveLimitsCommand.ExecuteAsync(null);

        Assert.Null(section.LimitsErrorMessage);
        Assert.Equal("Saved.", section.LimitsInfoMessage);
        var stored = _settings.Current;
        Assert.True(stored.Enabled);
        Assert.Equal(TimeSpan.FromMinutes(30), stored.Timeout);
        Assert.Equal(2048L * 1024 * 1024, stored.MemoryLimitBytes);
        Assert.Equal(["pyserial", "paho-mqtt", "opcua-client"], stored.AllowedPackages);
        Assert.Equal("pyserial" + Environment.NewLine + "paho-mqtt" + Environment.NewLine + "opcua-client", section.AllowedPackagesText);
    }

    [Fact]
    public async Task Invalid_limits_are_not_saved_and_say_why()
    {
        using var section = Section();
        var before = _settings.Current;

        section.TimeoutSecondsText = "abc";
        section.MemoryLimitMiBText = "-1";
        section.AllowedPackagesText = "pyserial\nnot a name\n-bad";
        await section.SaveLimitsCommand.ExecuteAsync(null);

        Assert.Equal(
            string.Join(Environment.NewLine,
                "Time limit (seconds): enter a whole number greater than zero.",
                "Memory limit (MiB): enter a whole number greater than zero.",
                "'not a name' is not a package name.",
                "'-bad' is not a package name."),
            section.LimitsErrorMessage);
        Assert.Same(before, _settings.Current);

        // Out of range: PythonSettings.Check's messages.
        section.TimeoutSecondsText = "1801";
        section.MemoryLimitMiBText = "32";
        section.AllowedPackagesText = string.Empty;
        await section.SaveLimitsCommand.ExecuteAsync(null);

        Assert.Equal(
            "The time limit must be between 1 second and 30 minutes." + Environment.NewLine + "The memory limit must be between 64 MiB and 64 GiB.",
            section.LimitsErrorMessage);
        Assert.Same(before, _settings.Current);

        // Far out of range does not overflow.
        section.TimeoutSecondsText = long.MaxValue.ToString(CultureInfo.CurrentCulture);
        section.MemoryLimitMiBText = long.MaxValue.ToString(CultureInfo.CurrentCulture);
        await section.SaveLimitsCommand.ExecuteAsync(null);
        Assert.Contains("The time limit must be between", section.LimitsErrorMessage, StringComparison.Ordinal);
        Assert.Same(before, _settings.Current);
    }

    [Fact]
    public async Task Validation_messages_are_in_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");
        using var section = Section();

        section.TimeoutSecondsText = "0";
        section.AllowedPackagesText = "ei nimi";
        await section.SaveLimitsCommand.ExecuteAsync(null);
        Assert.Equal(
            "Aikaraja (sekuntia): anna nollaa suurempi kokonaisluku." + Environment.NewLine + "'ei nimi' ei ole paketin nimi.",
            section.LimitsErrorMessage);

        section.TimeoutSecondsText = "3600";
        section.MemoryLimitMiBText = "1024";
        section.AllowedPackagesText = string.Empty;
        await section.SaveLimitsCommand.ExecuteAsync(null);
        Assert.Equal("Aikarajan on oltava 1 sekunnin ja 30 minuutin väliltä.", section.LimitsErrorMessage);

        section.TimeoutSecondsText = "60";
        await section.SaveLimitsCommand.ExecuteAsync(null);
        Assert.Null(section.LimitsErrorMessage);
        Assert.Equal("Tallennettu.", section.LimitsInfoMessage);
        Assert.Equal("Pois päältä", section.SummaryText);
        Assert.Equal("Valmis", section.StateText);
    }

    [Fact]
    public async Task Too_many_allowed_packages_are_refused_with_checks_message()
    {
        using var section = Section();
        section.AllowedPackagesText = string.Join("\n", Enumerable.Range(0, PythonSettings.MaxAllowedPackages + 1).Select(i => $"p{i}"));

        await section.SaveLimitsCommand.ExecuteAsync(null);

        Assert.Equal("At most 500 packages can be listed.", section.LimitsErrorMessage);
    }

    [Fact]
    public void Restore_defaults_fills_the_defaults_without_saving()
    {
        using var section = Section();
        section.TimeoutSecondsText = "5";
        section.MemoryLimitMiBText = "100";
        section.AllowedPackagesText = "x";

        section.ResetLimitsCommand.Execute(null);

        Assert.Equal("60", section.TimeoutSecondsText);
        Assert.Equal("1024", section.MemoryLimitMiBText);
        Assert.Equal(string.Empty, section.AllowedPackagesText);
        Assert.Equal(PythonSettings.DefaultTimeout, _settings.Current.Timeout);
    }

    [Fact]
    public async Task A_change_of_the_stored_settings_updates_the_switch()
    {
        using var section = Section();
        var changed = new List<string?>();
        section.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        await _settings.SaveAsync(new PythonSettings { Enabled = true }, TestContext.Current.CancellationToken);

        Assert.Contains(nameof(PythonSectionViewModel.Enabled), changed);
        Assert.True(section.Enabled);
    }

    [Fact]
    public async Task Without_the_python_services_the_section_says_it_is_not_available()
    {
        using var section = new PythonSectionViewModel(null, null, _confirm);

        Assert.False(section.IsAvailable);
        Assert.False(section.Enabled);
        Assert.Equal("Not available", section.SummaryText);
        Assert.StartsWith("Python is not available", PythonSectionViewModel.UnavailableMessage, StringComparison.Ordinal);
        Assert.False(section.InstallCommand.CanExecute(null));
        Assert.False(section.RepairCommand.CanExecute(null));
        Assert.False(section.ClearCacheCommand.CanExecute(null));
        Assert.False(await section.SetEnabledAsync(true));
        Assert.Empty(_confirm.Questions);
        await section.SaveLimitsCommand.ExecuteAsync(null);
        Assert.Null(section.LimitsErrorMessage);

        // Settings without a runtime (or the other way round) are not enough either.
        using var half = new PythonSectionViewModel(_settings, null, _confirm);
        Assert.False(half.IsAvailable);
        Assert.Equal(string.Empty, half.VersionsText);
    }

    [Fact]
    public async Task The_scripts_page_opens_the_python_section_and_closes_it_for_a_script()
    {
        var library = new InMemoryScriptLibrary(new SavedScript { Name = "a", Source = "output(1);" });
        var page = new ScriptsViewModel(library, _confirm, _settings, _runtime);
        await page.LoadAsync();

        Assert.False(page.HasDetail);
        page.ShowPythonCommand.Execute(null);
        Assert.True(page.IsPythonOpen);
        Assert.True(page.HasDetail);
        Assert.Null(page.Editor);

        page.SelectedScript = page.Scripts.Single();
        Assert.False(page.IsPythonOpen);
        Assert.NotNull(page.Editor);

        page.ShowPythonCommand.Execute(null);
        Assert.Null(page.SelectedScript);
        Assert.Null(page.Editor);
        page.AddCommand.Execute(null);
        Assert.False(page.IsPythonOpen);
        Assert.True(page.Editor!.IsNew);
    }

    [Fact]
    public void The_python_section_raises_changes_for_its_summary()
    {
        using var section = Section();
        var changed = new List<string?>();
        ((INotifyPropertyChanged)section).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        _runtime.Status = _runtime.Status with { State = PythonRuntimeState.Installing };

        Assert.Contains(nameof(PythonSectionViewModel.SummaryText), changed);
        Assert.Contains(nameof(PythonSectionViewModel.IsWorking), changed);
    }
}
