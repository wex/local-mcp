using LocalMcp.App.Features.Profiles;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Features.Profiles;

[EnglishUi]
public sealed class ProfilesViewModelTests
{
    private readonly InMemoryProfileStore _store = new();
    private readonly InMemorySecretStore _secrets = new();
    private readonly FakeQueryRunner _runner = new();
    private readonly FakeConfirmation _confirm = new();
    private readonly FakeSplitter _splitter = new();

    private ProfilesViewModel CreateViewModel() => new(_store, _secrets, _runner, _splitter, _confirm);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Add_saves_profile_and_password_separately()
    {
        var vm = CreateViewModel();
        await vm.LoadAsync();

        vm.AddCommand.Execute(null);
        var editor = vm.Editor!;
        Assert.True(editor.IsNew);
        editor.Name = "shop";
        editor.Description = "Orders and customers.";
        editor.Kind = DatabaseKind.PostgreSql;
        editor.ConnectionString = "Host=localhost;Database=shop;Username=reader";
        editor.Password = "s3cret";
        editor.WriteMode = WriteMode.Ask;
        editor.MaxRowsText = "100";

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Null(editor.ErrorMessage);
        var saved = Assert.Single(await _store.ListAsync(Ct));
        Assert.Equal("shop", saved.Name);
        Assert.Equal(editor.Id, saved.Id);
        Assert.Equal(WriteMode.Ask, saved.WriteMode);
        Assert.Equal(100, saved.QueryCeiling.MaxRows);
        Assert.DoesNotContain("s3cret", saved.ConnectionString, StringComparison.Ordinal);
        Assert.Equal("s3cret", await _secrets.GetAsync(saved.Id, Ct));

        // The password is not kept in the editor after saving, and the list shows the profile.
        Assert.Equal(string.Empty, editor.Password);
        Assert.True(editor.HasStoredSecret);
        Assert.False(editor.IsNew);
        Assert.Single(vm.Profiles);
        Assert.Same(editor, vm.Editor);
        Assert.Equal(saved.Id, vm.SelectedProfile?.Id);
    }

    [Fact]
    public async Task Selecting_a_profile_never_shows_the_stored_password()
    {
        var profile = TestProfiles.Sqlite("local");
        await _store.SaveAsync(profile, Ct);
        await _secrets.SetAsync(profile.Id, "hidden", Ct);
        var vm = CreateViewModel();
        await vm.LoadAsync();

        vm.SelectedProfile = vm.Profiles[0];
        await vm.EditorLoading;

        var editor = vm.Editor!;
        Assert.Equal("local", editor.Name);
        Assert.Equal(profile.ConnectionString, editor.ConnectionString);
        Assert.Equal(string.Empty, editor.Password);
        Assert.True(editor.HasStoredSecret);
        Assert.Contains("Leave empty to keep", editor.PasswordHint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Edit_with_empty_password_keeps_the_stored_secret()
    {
        var profile = TestProfiles.Sqlite("local");
        await _store.SaveAsync(profile, Ct);
        await _secrets.SetAsync(profile.Id, "old", Ct);
        var editor = await OpenAsync(profile);

        editor.Description = "Changed.";
        editor.EnabledForAgents = false;
        await editor.SaveCommand.ExecuteAsync(null);

        var saved = await _store.FindAsync("local", Ct);
        Assert.Equal("Changed.", saved!.Description);
        Assert.False(saved.EnabledForAgents);
        Assert.Equal("old", await _secrets.GetAsync(profile.Id, Ct));
    }

    [Fact]
    public async Task Edit_with_new_password_replaces_the_secret()
    {
        var profile = TestProfiles.Sqlite("local");
        await _store.SaveAsync(profile, Ct);
        await _secrets.SetAsync(profile.Id, "old", Ct);
        var editor = await OpenAsync(profile);

        editor.Password = "new";
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal("new", await _secrets.GetAsync(profile.Id, Ct));
    }

    [Fact]
    public async Task Remove_stored_password_option_deletes_the_secret()
    {
        var profile = TestProfiles.Sqlite("local");
        await _store.SaveAsync(profile, Ct);
        await _secrets.SetAsync(profile.Id, "old", Ct);
        var editor = await OpenAsync(profile);

        editor.RemoveStoredPassword = true;
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Null(await _secrets.GetAsync(profile.Id, Ct));
        Assert.False(editor.HasStoredSecret);
    }

    [Fact]
    public async Task Remove_deletes_profile_and_secret_after_confirmation()
    {
        var keep = TestProfiles.Sqlite("keep");
        var profile = TestProfiles.Sqlite("gone");
        await _store.SaveAsync(keep, Ct);
        await _store.SaveAsync(profile, Ct);
        await _secrets.SetAsync(profile.Id, "pw", Ct);
        var vm = CreateViewModel();
        await vm.LoadAsync();
        vm.SelectedProfile = vm.Profiles.Single(p => p.Name == "gone");
        await vm.EditorLoading;
        Assert.True(vm.RemoveCommand.CanExecute(null));

        _confirm.Answer = true;
        await vm.RemoveCommand.ExecuteAsync(null);

        Assert.Equal(1, _confirm.Calls);
        Assert.Null(await _store.FindAsync("gone", Ct));
        Assert.Null(await _secrets.GetAsync(profile.Id, Ct));
        Assert.Null(vm.Editor);
        Assert.Equal(["keep"], vm.Profiles.Select(p => p.Name));
    }

    [Fact]
    public async Task Remove_does_nothing_when_not_confirmed()
    {
        var profile = TestProfiles.Sqlite("stay");
        await _store.SaveAsync(profile, Ct);
        await _secrets.SetAsync(profile.Id, "pw", Ct);
        var vm = CreateViewModel();
        await vm.LoadAsync();
        vm.SelectedProfile = vm.Profiles[0];
        await vm.EditorLoading;

        _confirm.Answer = false;
        await vm.RemoveCommand.ExecuteAsync(null);

        Assert.NotNull(await _store.FindAsync("stay", Ct));
        Assert.Equal("pw", await _secrets.GetAsync(profile.Id, Ct));
    }

    [Fact]
    public async Task Remove_is_disabled_for_an_unsaved_profile()
    {
        var vm = CreateViewModel();
        await vm.LoadAsync();
        vm.AddCommand.Execute(null);
        Assert.False(vm.RemoveCommand.CanExecute(null));
    }

    [Fact]
    public async Task Store_validation_error_is_shown_inline_and_no_secret_is_stored()
    {
        await _store.SaveAsync(TestProfiles.Sqlite("taken"), Ct);
        var vm = CreateViewModel();
        await vm.LoadAsync();
        vm.AddCommand.Execute(null);
        var editor = vm.Editor!;
        editor.Name = "TAKEN";
        editor.ConnectionString = "Data Source=x.db";
        editor.Password = "pw";

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal("A profile named 'TAKEN' already exists.", editor.ErrorMessage);
        Assert.True(editor.IsNew);
        Assert.Equal("pw", editor.Password);
        Assert.Null(await _secrets.GetAsync(editor.Id, Ct));
        Assert.Single(await _store.ListAsync(Ct));
    }

    [Fact]
    public async Task Store_error_other_than_usage_shows_its_code()
    {
        var store = new ThrowingProfileStore(new LocalMcpException(ErrorCode.Internal, "Disk full."));
        var vm = new ProfilesViewModel(store, _secrets, _runner, _splitter, _confirm);
        vm.AddCommand.Execute(null);
        vm.Editor!.Name = "x";
        vm.Editor.ConnectionString = "Data Source=x.db";

        await vm.Editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal("INTERNAL: Disk full.", vm.Editor.ErrorMessage);
    }

    [Fact]
    public async Task Field_errors_are_shown_without_calling_the_store()
    {
        var vm = CreateViewModel();
        vm.AddCommand.Execute(null);
        var editor = vm.Editor!;
        editor.Name = " ";
        editor.ConnectionString = "Data Source=x.db";
        editor.MaxRowsText = "lots";
        editor.TimeoutSecondsText = "0";

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.NotNull(editor.ErrorMessage);
        Assert.Contains("Name is required.", editor.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("Max rows", editor.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("Query timeout", editor.ErrorMessage, StringComparison.Ordinal);
        Assert.Empty(await _store.ListAsync(Ct));
    }

    [Fact]
    public async Task Empty_load_rows_means_unlimited()
    {
        var vm = CreateViewModel();
        vm.AddCommand.Execute(null);
        var editor = vm.Editor!;
        editor.Name = "w";
        editor.ConnectionString = "Data Source=x.db";
        editor.LoadMaxRowsText = string.Empty;
        editor.LoadMaxMiBText = "2048";
        editor.LoadTimeoutMinutesText = "5";

        await editor.SaveCommand.ExecuteAsync(null);

        var saved = await _store.FindAsync("w", Ct);
        Assert.Equal(new LoadLimits(null, 2048L * 1024 * 1024, TimeSpan.FromMinutes(5)), saved!.LoadCeiling);
    }

    [Fact]
    public async Task Test_connection_uses_unsaved_values_and_typed_password()
    {
        Profile? tested = null;
        string? secret = null;
        _runner.OnTestConnection = (p, s, _) =>
        {
            tested = p;
            secret = s;
            return Task.CompletedTask;
        };
        var vm = CreateViewModel();
        vm.AddCommand.Execute(null);
        var editor = vm.Editor!;
        editor.Name = "draft";
        editor.Kind = DatabaseKind.MySql;
        editor.ConnectionString = "Server=db;Database=app;User ID=me";
        editor.Password = "typed";

        await editor.TestConnectionCommand.ExecuteAsync(null);

        Assert.Equal(ConnectionTestState.Succeeded, editor.TestState);
        Assert.Equal("Connection succeeded.", editor.TestMessage);
        Assert.Equal("draft", tested!.Name);
        Assert.Equal(DatabaseKind.MySql, tested.Kind);
        Assert.Equal("Server=db;Database=app;User ID=me", tested.ConnectionString);
        Assert.Equal("typed", secret);
        Assert.Empty(await _store.ListAsync(Ct)); // testing does not save
    }

    [Fact]
    public async Task Test_connection_falls_back_to_the_stored_secret()
    {
        var profile = TestProfiles.Sqlite("local");
        await _store.SaveAsync(profile, Ct);
        await _secrets.SetAsync(profile.Id, "stored", Ct);
        string? secret = null;
        _runner.OnTestConnection = (_, s, _) =>
        {
            secret = s;
            return Task.CompletedTask;
        };
        var editor = await OpenAsync(profile);

        await editor.TestConnectionCommand.ExecuteAsync(null);

        Assert.Equal("stored", secret);
    }

    [Fact]
    public async Task Test_connection_failure_shows_code_and_message()
    {
        _runner.OnTestConnection = (_, _, _) =>
            throw new LocalMcpException(ErrorCode.ConnectionFailed, "password authentication failed for user \"me\"");
        var vm = CreateViewModel();
        vm.AddCommand.Execute(null);
        vm.Editor!.Name = "draft";
        vm.Editor.ConnectionString = "Host=db";

        await vm.Editor.TestConnectionCommand.ExecuteAsync(null);

        Assert.Equal(ConnectionTestState.Failed, vm.Editor.TestState);
        Assert.Equal("CONNECTION_FAILED: password authentication failed for user \"me\"", vm.Editor.TestMessage);
    }

    [Fact]
    public async Task Test_connection_reports_a_timeout()
    {
        _runner.OnTestConnection = (_, _, _) => throw new OperationCanceledException();
        var vm = CreateViewModel();
        vm.AddCommand.Execute(null);
        vm.Editor!.Name = "draft";
        vm.Editor.ConnectionString = "Host=db";

        await vm.Editor.TestConnectionCommand.ExecuteAsync(null);

        Assert.Equal(ConnectionTestState.Failed, vm.Editor.TestState);
        Assert.StartsWith("TIMEOUT:", vm.Editor.TestMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pasted_url_hook_moves_the_password_out_of_the_connection_string()
    {
        _splitter.Result = new ConnectionInputSplit("Host=db;Username=me", "frompaste");
        var vm = CreateViewModel();
        vm.AddCommand.Execute(null);
        var editor = vm.Editor!;
        editor.Name = "pasted";
        editor.ConnectionString = "postgres://me:frompaste@db/app";

        editor.SplitConnectionInput();

        Assert.Equal("Host=db;Username=me", editor.ConnectionString);
        Assert.Equal("frompaste", editor.Password);
        Assert.NotNull(editor.InfoMessage);

        _splitter.Result = null;
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Equal("frompaste", await _secrets.GetAsync(editor.Id, Ct));
        Assert.Equal("Host=db;Username=me", (await _store.FindAsync("pasted", Ct))!.ConnectionString);
    }

    private static Profile Postgres(string name = "pg") =>
        new() { Name = name, Kind = DatabaseKind.PostgreSql, ConnectionString = "Host=db;Username=u;SSL Mode=VerifyFull;SSL Key=C:\\c.key" };

    [Fact]
    public async Task Add_saves_both_secrets_under_their_kinds()
    {
        var vm = CreateViewModel();
        vm.AddCommand.Execute(null);
        var editor = vm.Editor!;
        editor.Name = "pg";
        editor.Kind = DatabaseKind.PostgreSql;
        editor.ConnectionString = "Host=db;Username=u;SSL Key=C:\\c.key";
        editor.Password = "s3cret";
        editor.ClientKeyPassword = "k3y";

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Null(editor.ErrorMessage);
        Assert.Equal("s3cret", await _secrets.GetAsync(editor.Id, SecretKind.Password, Ct));
        Assert.Equal("k3y", await _secrets.GetAsync(editor.Id, SecretKind.ClientKeyPassword, Ct));
        Assert.DoesNotContain("k3y", (await _store.FindAsync("pg", Ct))!.ConnectionString, StringComparison.Ordinal);
        Assert.Equal(string.Empty, editor.Password);
        Assert.Equal(string.Empty, editor.ClientKeyPassword);
        Assert.True(editor.HasStoredSecret);
        Assert.True(editor.HasStoredClientKeyPassword);
        Assert.Contains("Leave empty to keep", editor.ClientKeyPasswordHint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Selecting_a_profile_shows_whether_a_client_key_password_is_stored_but_never_its_value()
    {
        var withKey = Postgres("with-key");
        var without = Postgres("without");
        await _store.SaveAsync(withKey, Ct);
        await _store.SaveAsync(without, Ct);
        await _secrets.SetAsync(withKey.Id, SecretKind.ClientKeyPassword, "hidden-key", Ct);

        var editor = await OpenAsync(withKey);
        Assert.True(editor.SupportsClientKeyPassword);
        Assert.True(editor.HasStoredClientKeyPassword);
        Assert.False(editor.HasStoredSecret);
        Assert.Equal(string.Empty, editor.ClientKeyPassword);

        var other = await OpenAsync(without);
        Assert.False(other.HasStoredClientKeyPassword);
        Assert.Contains("None is stored", other.ClientKeyPasswordHint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Empty_key_password_box_keeps_the_stored_one_while_the_password_changes()
    {
        var profile = Postgres();
        await _store.SaveAsync(profile, Ct);
        await _secrets.SetAsync(profile.Id, SecretKind.Password, "old", Ct);
        await _secrets.SetAsync(profile.Id, SecretKind.ClientKeyPassword, "old-key", Ct);
        var editor = await OpenAsync(profile);

        editor.Password = "new";
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal("new", await _secrets.GetAsync(profile.Id, SecretKind.Password, Ct));
        Assert.Equal("old-key", await _secrets.GetAsync(profile.Id, SecretKind.ClientKeyPassword, Ct));
        Assert.True(editor.HasStoredClientKeyPassword);
    }

    [Fact]
    public async Task New_key_password_replaces_only_the_key_password()
    {
        var profile = Postgres();
        await _store.SaveAsync(profile, Ct);
        await _secrets.SetAsync(profile.Id, SecretKind.Password, "old", Ct);
        await _secrets.SetAsync(profile.Id, SecretKind.ClientKeyPassword, "old-key", Ct);
        var editor = await OpenAsync(profile);

        editor.ClientKeyPassword = "new-key";
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal("old", await _secrets.GetAsync(profile.Id, SecretKind.Password, Ct));
        Assert.Equal("new-key", await _secrets.GetAsync(profile.Id, SecretKind.ClientKeyPassword, Ct));
    }

    [Fact]
    public async Task Remove_stored_key_password_option_deletes_only_the_key_password()
    {
        var profile = Postgres();
        await _store.SaveAsync(profile, Ct);
        await _secrets.SetAsync(profile.Id, SecretKind.Password, "old", Ct);
        await _secrets.SetAsync(profile.Id, SecretKind.ClientKeyPassword, "old-key", Ct);
        var editor = await OpenAsync(profile);

        editor.RemoveStoredClientKeyPassword = true;
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal("old", await _secrets.GetAsync(profile.Id, SecretKind.Password, Ct));
        Assert.Null(await _secrets.GetAsync(profile.Id, SecretKind.ClientKeyPassword, Ct));
        Assert.False(editor.HasStoredClientKeyPassword);
        Assert.False(editor.RemoveStoredClientKeyPassword);
        Assert.True(editor.HasStoredSecret);
    }

    [Fact]
    public async Task Sqlite_has_no_key_password_and_a_stale_one_is_removed_on_save()
    {
        var profile = TestProfiles.Sqlite("local");
        await _store.SaveAsync(profile, Ct);
        await _secrets.SetAsync(profile.Id, SecretKind.ClientKeyPassword, "stale", Ct);
        var editor = await OpenAsync(profile);
        Assert.False(editor.SupportsClientKeyPassword);

        editor.ClientKeyPassword = "ignored";
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Null(editor.ErrorMessage);
        Assert.Null(await _secrets.GetAsync(profile.Id, SecretKind.ClientKeyPassword, Ct));
        Assert.False(editor.HasStoredClientKeyPassword);
    }

    [Fact]
    public void Kind_decides_whether_the_key_password_box_is_shown()
    {
        var vm = CreateViewModel();
        vm.AddCommand.Execute(null);
        var editor = vm.Editor!;
        var changed = new List<string?>();
        editor.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Assert.True(editor.SupportsClientKeyPassword); // a new profile starts as PostgreSQL
        Assert.Contains("SSL Key", editor.ClientKeyPasswordHint, StringComparison.Ordinal);
        editor.Kind = DatabaseKind.Sqlite;
        Assert.False(editor.SupportsClientKeyPassword);
        editor.Kind = DatabaseKind.MySql;
        Assert.True(editor.SupportsClientKeyPassword);
        Assert.Contains("Certificate File", editor.ClientKeyPasswordHint, StringComparison.Ordinal);
        Assert.Equal(2, changed.Count(n => n == nameof(ProfileEditorViewModel.SupportsClientKeyPassword)));
        Assert.Equal(2, changed.Count(n => n == nameof(ProfileEditorViewModel.ClientKeyPasswordHint)));
    }

    [Fact]
    public async Task Test_connection_passes_both_typed_secrets()
    {
        var runner = new SecretsRecordingRunner();
        var vm = new ProfilesViewModel(_store, _secrets, runner, _splitter, _confirm);
        vm.AddCommand.Execute(null);
        var editor = vm.Editor!;
        editor.Name = "draft";
        editor.Kind = DatabaseKind.MySql;
        editor.ConnectionString = "Server=db;Certificate File=C:\\c.pfx";
        editor.Password = "typed";
        editor.ClientKeyPassword = "typed-key";

        await editor.TestConnectionCommand.ExecuteAsync(null);

        Assert.Equal(ConnectionTestState.Succeeded, editor.TestState);
        var (profile, secrets) = Assert.Single(runner.Tests);
        Assert.Equal("draft", profile.Name);
        Assert.Equal(new ProfileSecrets("typed", "typed-key"), secrets);
        Assert.Null(await _secrets.GetAsync(editor.Id, SecretKind.ClientKeyPassword, Ct)); // testing does not save
    }

    [Fact]
    public async Task Test_connection_falls_back_to_both_stored_secrets_unless_removal_is_ticked()
    {
        var profile = Postgres();
        await _store.SaveAsync(profile, Ct);
        await _secrets.SetAsync(profile.Id, SecretKind.Password, "stored", Ct);
        await _secrets.SetAsync(profile.Id, SecretKind.ClientKeyPassword, "stored-key", Ct);
        var runner = new SecretsRecordingRunner();
        var vm = new ProfilesViewModel(_store, _secrets, runner, _splitter, _confirm);
        await vm.LoadAsync();
        vm.SelectedProfile = vm.Profiles.Single();
        await vm.EditorLoading;
        var editor = vm.Editor!;

        await editor.TestConnectionCommand.ExecuteAsync(null);
        editor.RemoveStoredClientKeyPassword = true;
        await editor.TestConnectionCommand.ExecuteAsync(null);
        editor.RemoveStoredClientKeyPassword = false;
        editor.ClientKeyPassword = "typed-key";
        editor.RemoveStoredPassword = true;
        await editor.TestConnectionCommand.ExecuteAsync(null);

        Assert.Equal(
            [new ProfileSecrets("stored", "stored-key"), new ProfileSecrets("stored", null), new ProfileSecrets(null, "typed-key")],
            runner.Tests.Select(t => t.Secrets));
    }

    [Fact]
    public async Task Test_connection_for_sqlite_passes_no_key_password()
    {
        var profile = TestProfiles.Sqlite("local");
        await _store.SaveAsync(profile, Ct);
        await _secrets.SetAsync(profile.Id, SecretKind.ClientKeyPassword, "stale", Ct);
        var runner = new SecretsRecordingRunner();
        var vm = new ProfilesViewModel(_store, _secrets, runner, _splitter, _confirm);
        await vm.LoadAsync();
        vm.SelectedProfile = vm.Profiles.Single();
        await vm.EditorLoading;

        await vm.Editor!.TestConnectionCommand.ExecuteAsync(null);

        Assert.Equal(ProfileSecrets.None, Assert.Single(runner.Tests).Secrets);
    }

    [Fact]
    public async Task Pasted_input_hook_moves_the_client_key_password_to_its_box()
    {
        _splitter.Result = new ConnectionInputSplit("Host=db;Username=me;SSL Key=C:\\c.key", "frompaste", "keyfrompaste");
        var vm = CreateViewModel();
        vm.AddCommand.Execute(null);
        var editor = vm.Editor!;
        editor.Name = "pasted";
        editor.ConnectionString = "postgres://me:frompaste@db/app?sslkey=C:%5Cc.key&sslpassword=keyfrompaste";

        editor.SplitConnectionInput();

        Assert.Equal("Host=db;Username=me;SSL Key=C:\\c.key", editor.ConnectionString);
        Assert.Equal("frompaste", editor.Password);
        Assert.Equal("keyfrompaste", editor.ClientKeyPassword);
        Assert.Contains("client certificate key password", editor.InfoMessage, StringComparison.Ordinal);

        _splitter.Result = null;
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Equal("frompaste", await _secrets.GetAsync(editor.Id, SecretKind.Password, Ct));
        Assert.Equal("keyfrompaste", await _secrets.GetAsync(editor.Id, SecretKind.ClientKeyPassword, Ct));
    }

    [Fact]
    public async Task Removing_a_profile_removes_both_secrets()
    {
        var profile = Postgres();
        await _store.SaveAsync(profile, Ct);
        await _secrets.SetAsync(profile.Id, SecretKind.Password, "pw", Ct);
        await _secrets.SetAsync(profile.Id, SecretKind.ClientKeyPassword, "kp", Ct);
        var vm = CreateViewModel();
        await vm.LoadAsync();
        vm.SelectedProfile = vm.Profiles.Single();
        await vm.EditorLoading;

        await vm.RemoveCommand.ExecuteAsync(null);

        Assert.Equal(ProfileSecrets.None, await ((ISecretStore)_secrets).GetAllAsync(profile.Id, Ct));
    }

    private async Task<ProfileEditorViewModel> OpenAsync(Profile profile)
    {
        var vm = CreateViewModel();
        await vm.LoadAsync();
        vm.SelectedProfile = vm.Profiles.Single(p => p.Id == profile.Id);
        await vm.EditorLoading;
        return vm.Editor!;
    }

    private sealed class FakeConfirmation : IConfirmationPrompt
    {
        public bool Answer { get; set; } = true;

        public int Calls { get; private set; }

        public bool Confirm(string title, string message)
        {
            Calls++;
            return Answer;
        }
    }

    /// <summary>Records <see cref="IQueryRunner.TestConnectionAsync(Profile, ProfileSecrets, CancellationToken)"/> calls; nothing else is used here.</summary>
    private sealed class SecretsRecordingRunner : IQueryRunner
    {
        public List<(Profile Profile, ProfileSecrets Secrets)> Tests { get; } = [];

        public Task TestConnectionAsync(Profile profile, ProfileSecrets secrets, CancellationToken cancellationToken)
        {
            Tests.Add((profile, secrets));
            return Task.CompletedTask;
        }

        public Task TestConnectionAsync(Profile profile, string? secret, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The editor used the password-only overload.");

        public Task<QueryResult> QueryAsync(StatementRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ExecResult> ExecAsync(StatementRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<TableInfo>> ListTablesAsync(string profile, string? schema, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<TableDescription> DescribeAsync(string profile, string table, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<SchemaResult> SchemaAsync(string profile, string? schema, RequestedLimits? limits, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<T> StreamAsync<T>(StreamRequest request, Func<StreamContext, CancellationToken, Task<T>> consume, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FakeSplitter : IConnectionInputSplitter
    {
        public ConnectionInputSplit? Result { get; set; }

        public ConnectionInputSplit? TrySplit(DatabaseKind kind, string input) => Result;
    }

    private sealed class ThrowingProfileStore(LocalMcpException error) : IProfileStore
    {
        public event EventHandler? Changed { add { } remove { } }

        public Task<IReadOnlyList<Profile>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Profile>>([]);

        public Task<Profile?> FindAsync(string name, CancellationToken cancellationToken = default) =>
            Task.FromResult<Profile?>(null);

        public Task SaveAsync(Profile profile, CancellationToken cancellationToken = default) => throw error;

        public Task RemoveAsync(Guid id, CancellationToken cancellationToken = default) => throw error;
    }
}
