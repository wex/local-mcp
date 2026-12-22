using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data.Sqlite;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Runtime;

namespace LocalMcp.App.Features.Profiles;

internal enum ConnectionTestState
{
    None,
    Running,
    Succeeded,
    Failed,
}

/// <summary>One write mode with the explanation shown next to its radio button.</summary>
internal sealed record WriteModeOption(WriteMode Mode, string Title, string Explanation);

/// <summary>
/// Edits one profile, new or existing (SPEC 8.1, 8.2). Neither secret (the database password
/// and, for PostgreSQL and MySQL, the client certificate key password) is ever read back
/// from the secret store into the editor: an empty password box keeps the stored one.
/// </summary>
/// <remarks>
/// A SQLite database can be picked from disk. In a portable copy (PLAN 7j) a file picked in
/// the project's files folder is named by its path in the project (<c>files\data\shop.db</c>),
/// so the profile keeps working when the project folder moves, and the editor says which of
/// the two kinds of path the profile has.
/// </remarks>
internal sealed partial class ProfileEditorViewModel : ObservableObject
{
    private const long KiB = 1024;
    private const long MiB = 1024 * 1024;

    private readonly IProfileStore _profiles;
    private readonly ISecretStore _secrets;
    private readonly IQueryRunner _runner;
    private readonly IConnectionInputSplitter _splitter;
    private readonly IApiSourceStore? _apis;
    private readonly AppPaths? _paths;
    private readonly IDatabaseFilePicker? _picker;

    /// <param name="apis">
    /// The API sources, whose names profiles may not take (PLAN 7g: one namespace). The profile
    /// store cannot check them itself (the API source store depends on it), so the editor does.
    /// </param>
    /// <param name="paths">This copy's paths; without them the editor behaves as in an installed copy.</param>
    /// <param name="picker">The file dialog for a SQLite database; without it there is no Browse button.</param>
    public ProfileEditorViewModel(
        Profile? existing,
        bool hasStoredSecret,
        bool hasStoredClientKeyPassword,
        IProfileStore profiles,
        ISecretStore secrets,
        IQueryRunner runner,
        IConnectionInputSplitter splitter,
        IApiSourceStore? apis = null,
        AppPaths? paths = null,
        IDatabaseFilePicker? picker = null)
    {
        _profiles = profiles;
        _secrets = secrets;
        _runner = runner;
        _splitter = splitter;
        _apis = apis;
        _paths = paths is { IsPortable: true } ? paths : null;
        _picker = picker;

        var p = existing ?? new Profile { Name = string.Empty, Kind = DatabaseKind.PostgreSql, ConnectionString = string.Empty };
        Id = p.Id;
        IsNew = existing is null;
        HasStoredSecret = hasStoredSecret;
        HasStoredClientKeyPassword = hasStoredClientKeyPassword;

        Name = p.Name;
        Description = p.Description;
        Kind = p.Kind;
        ConnectionString = p.ConnectionString;
        WriteMode = p.WriteMode;
        EnabledForAgents = p.EnabledForAgents;
        MaxRowsText = Format(p.QueryCeiling.MaxRows);
        MaxKiBText = Format(DivideRoundingUp(p.QueryCeiling.MaxBytes, KiB));
        TimeoutSecondsText = Format((long)Math.Ceiling(p.QueryCeiling.Timeout.TotalSeconds));
        LoadMaxRowsText = p.LoadCeiling.MaxRows is { } rows ? Format(rows) : string.Empty;
        LoadMaxMiBText = Format(DivideRoundingUp(p.LoadCeiling.MaxBytes, MiB));
        LoadTimeoutMinutesText = Format((long)Math.Ceiling(p.LoadCeiling.Timeout.TotalMinutes));
    }

    /// <summary>Raised after a successful save, with the profile as stored.</summary>
    public event EventHandler<Profile>? Saved;

    public Guid Id { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Heading))]
    public partial bool IsNew { get; private set; }

    public string Heading => T.Get(IsNew ? "Profiles.HeadingNew" : "Profiles.HeadingEdit");

    /// <summary>Instance properties so the view can bind to them.</summary>
    public IReadOnlyList<DatabaseKind> Kinds { get; } = Enum.GetValues<DatabaseKind>();

    public IReadOnlyList<WriteModeOption> WriteModes { get; } = CreateWriteModes();

    /// <summary>The write modes with their text in the current UI language.</summary>
    internal static IReadOnlyList<WriteModeOption> CreateWriteModes() =>
    [
        new(WriteMode.Never, T.Get("Profiles.WriteNeverTitle"), T.Get("Profiles.WriteNeverExplanation")),
        new(WriteMode.Ask, T.Get("Profiles.WriteAskTitle"), T.Get("Profiles.WriteAskExplanation")),
        new(WriteMode.Allow, T.Get("Profiles.WriteAllowTitle"), T.Get("Profiles.WriteAllowExplanation")),
    ];

    [ObservableProperty]
    public partial string Name { get; set; }

    [ObservableProperty]
    public partial string Description { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionStringExample))]
    [NotifyPropertyChangedFor(nameof(SupportsClientKeyPassword))]
    [NotifyPropertyChangedFor(nameof(ClientKeyPasswordHint))]
    [NotifyPropertyChangedFor(nameof(CanBrowseDatabase))]
    [NotifyPropertyChangedFor(nameof(DatabaseTravelNote))]
    [NotifyPropertyChangedFor(nameof(DatabaseStaysNote))]
    public partial DatabaseKind Kind { get; set; }

    /// <summary>An example connection string; the keywords are the driver's and stay as they are.</summary>
    public string ConnectionStringExample => Kind switch
    {
        DatabaseKind.PostgreSql => T.Format("Profiles.ConnectionStringExample", "Host=localhost;Port=5432;Database=shop;Username=reader"),
        DatabaseKind.MySql => T.Format("Profiles.ConnectionStringExample", "Server=localhost;Port=3306;Database=shop;User ID=reader"),
        DatabaseKind.Sqlite when _paths is not null => T.Format("Profiles.ConnectionStringExample", @"Data Source=files\data\shop.db"),
        DatabaseKind.Sqlite => T.Format("Profiles.ConnectionStringExample", @"Data Source=C:\data\shop.db"),
        _ => string.Empty,
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DatabaseTravelNote))]
    [NotifyPropertyChangedFor(nameof(DatabaseStaysNote))]
    public partial string ConnectionString { get; set; }

    /// <summary>Whether the database is a file the user can pick: SQLite only.</summary>
    public bool CanBrowseDatabase => Kind == DatabaseKind.Sqlite && _picker is not null;

    /// <summary>
    /// Says that the database travels with the project; null unless this is a portable copy and
    /// the SQLite database is named by a valid path in the project's files folder.
    /// </summary>
    public string? DatabaseTravelNote =>
        _paths is not null && Kind == DatabaseKind.Sqlite && SqliteDatabasePath.IsInProject(_paths, ConnectionString)
            ? T.Get("Profiles.SqliteTravels")
            : null;

    /// <summary>
    /// Says that the profile works on this computer only; null unless this is a portable copy
    /// and the SQLite database is named by a full path.
    /// </summary>
    public string? DatabaseStaysNote =>
        _paths is not null && Kind == DatabaseKind.Sqlite
        && SqliteDatabasePath.TryGetDataSource(ConnectionString, out var dataSource) && Path.IsPathFullyQualified(dataSource)
            ? T.Get("Profiles.SqliteStays")
            : null;

    /// <summary>A new password typed by the user. Empty means "keep the stored one".</summary>
    [ObservableProperty]
    public partial string Password { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PasswordHint))]
    public partial bool HasStoredSecret { get; private set; }

    /// <summary>Remove the stored password on save (only meaningful when the password box is empty).</summary>
    [ObservableProperty]
    public partial bool RemoveStoredPassword { get; set; }

    public string PasswordHint => T.Get(HasStoredSecret ? "Profiles.PasswordHintStored" : "Profiles.PasswordHintNone");

    /// <summary>
    /// True for the kinds whose driver can use an encrypted client certificate key
    /// (PostgreSQL <c>SSL Password</c>, MySQL <c>CertificatePassword</c>); SQLite has none.
    /// </summary>
    public bool SupportsClientKeyPassword => Kind is DatabaseKind.PostgreSql or DatabaseKind.MySql;

    /// <summary>
    /// A new client certificate key password typed by the user (or split out of a pasted
    /// connection string). Empty means "keep the stored one".
    /// </summary>
    [ObservableProperty]
    public partial string ClientKeyPassword { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ClientKeyPasswordHint))]
    public partial bool HasStoredClientKeyPassword { get; private set; }

    /// <summary>Remove the stored client certificate key password on save (only meaningful when its box is empty).</summary>
    [ObservableProperty]
    public partial bool RemoveStoredClientKeyPassword { get; set; }

    public string ClientKeyPasswordHint =>
        T.Get(Kind == DatabaseKind.MySql ? "Profiles.ClientKeyHintMySql" : "Profiles.ClientKeyHintPostgreSql")
        + " "
        + T.Get(HasStoredClientKeyPassword ? "Profiles.ClientKeyHintStored" : "Profiles.ClientKeyHintNone");

    [ObservableProperty]
    public partial WriteMode WriteMode { get; set; }

    [ObservableProperty]
    public partial bool EnabledForAgents { get; set; }

    [ObservableProperty]
    public partial string MaxRowsText { get; set; }

    [ObservableProperty]
    public partial string MaxKiBText { get; set; }

    [ObservableProperty]
    public partial string TimeoutSecondsText { get; set; }

    [ObservableProperty]
    public partial string LoadMaxRowsText { get; set; }

    [ObservableProperty]
    public partial string LoadMaxMiBText { get; set; }

    [ObservableProperty]
    public partial string LoadTimeoutMinutesText { get; set; }

    /// <summary>Validation or save error shown under the form; null when there is none.</summary>
    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    /// <summary>Neutral feedback (saved, password moved out of the connection string).</summary>
    [ObservableProperty]
    public partial string? InfoMessage { get; private set; }

    [ObservableProperty]
    public partial ConnectionTestState TestState { get; private set; }

    [ObservableProperty]
    public partial string? TestMessage { get; private set; }

    /// <summary>
    /// Runs the connection-input hook on the connection string: a password found there moves
    /// to <see cref="Password"/>, a client certificate key password to
    /// <see cref="ClientKeyPassword"/>. Called when the field loses focus and before test or save.
    /// </summary>
    public void SplitConnectionInput()
    {
        if (string.IsNullOrWhiteSpace(ConnectionString))
        {
            return;
        }

        var split = _splitter.TrySplit(Kind, ConnectionString);
        if (split is null)
        {
            return;
        }

        ConnectionString = split.ConnectionString;
        var password = !string.IsNullOrEmpty(split.Password);
        var clientKey = !string.IsNullOrEmpty(split.ClientKeyPassword) && SupportsClientKeyPassword;
        if (password)
        {
            Password = split.Password!;
        }

        if (clientKey)
        {
            ClientKeyPassword = split.ClientKeyPassword!;
        }

        InfoMessage = (password, clientKey) switch
        {
            (true, true) => T.Get("Profiles.MovedBothPasswords"),
            (true, false) => T.Get("Profiles.MovedPassword"),
            (false, true) => T.Get("Profiles.MovedClientKeyPassword"),
            _ => InfoMessage,
        };
    }

    /// <summary>
    /// Lets the user pick the SQLite database file and names it in the connection string,
    /// keeping the string's other settings. In a portable copy a file in the project's files
    /// folder is named by its path in the project.
    /// </summary>
    [RelayCommand]
    private void BrowseDatabase()
    {
        if (_picker is null || Kind != DatabaseKind.Sqlite || _picker.PickDatabase(InitialDatabaseFolder()) is not { } picked)
        {
            return;
        }

        var dataSource = _paths is not null && ProjectPaths.TryMakeRelative(_paths, picked, out var relative) ? relative : picked;
        ConnectionString = SqliteDatabasePath.WithDataSource(ConnectionString, dataSource);
        ErrorMessage = null;
    }

    /// <summary>Where the file dialog opens: next to the database named now, or in a portable copy the project's files folder.</summary>
    private string? InitialDatabaseFolder()
    {
        if (SqliteDatabasePath.TryGetDataSource(ConnectionString, out var dataSource))
        {
            if (_paths is not null && ProjectPaths.TryResolve(_paths, dataSource, out var inProject))
            {
                return Path.GetDirectoryName(inProject);
            }

            if (Path.IsPathFullyQualified(dataSource))
            {
                return Path.GetDirectoryName(dataSource);
            }
        }

        return _paths?.ProjectFilesDirectory;
    }

    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        ErrorMessage = null;
        SplitConnectionInput();
        if (!TryBuildProfile(out var profile, out var error))
        {
            TestState = ConnectionTestState.Failed;
            TestMessage = error;
            return;
        }

        TestState = ConnectionTestState.Running;
        TestMessage = T.Get("Profiles.Connecting");
        try
        {
            var secrets = await ResolveSecretsForTestAsync().ConfigureAwait(true);

            // The pipeline applies the profile's timeout; this is a backstop so the button
            // never stays busy forever.
            using var cts = new CancellationTokenSource(profile.QueryCeiling.Timeout + TimeSpan.FromSeconds(15));
            await _runner.TestConnectionAsync(profile, secrets, cts.Token).ConfigureAwait(true);
            TestState = ConnectionTestState.Succeeded;
            TestMessage = T.Get("Profiles.ConnectionSucceeded");
        }
        catch (LocalMcpException ex)
        {
            TestState = ConnectionTestState.Failed;
            TestMessage = $"{ex.Code.ToWire()}: {CoreText.ForUser(ex)}";
        }
        catch (OperationCanceledException)
        {
            TestState = ConnectionTestState.Failed;
            TestMessage = T.Format("Profiles.TestTimedOut", ErrorCode.Timeout.ToWire());
        }
#pragma warning disable CA1031 // Any failure of the test is reported to the user, never thrown.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            TestState = ConnectionTestState.Failed;
            TestMessage = T.Format("Profiles.TestUnexpectedError", ErrorCode.Internal.ToWire(), ex.GetType().Name);
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        ErrorMessage = null;
        InfoMessage = null;
        SplitConnectionInput();
        if (!TryBuildProfile(out var profile, out var error))
        {
            ErrorMessage = error;
            return;
        }

        if (await ApiNamedAsync(profile.Name).ConfigureAwait(true) is { } api)
        {
            ErrorMessage = T.Format("Profiles.NameTakenByApi", api);
            return;
        }

        try
        {
            await _profiles.SaveAsync(profile).ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            ErrorMessage = ex.Code == ErrorCode.Usage ? CoreText.ForUser(ex) : $"{ex.Code.ToWire()}: {CoreText.ForUser(ex)}";
            return;
        }

        try
        {
            if (Password.Length > 0)
            {
                await _secrets.SetAsync(Id, Password).ConfigureAwait(true);
                HasStoredSecret = true;
            }
            else if (RemoveStoredPassword && HasStoredSecret)
            {
                await _secrets.RemoveAsync(Id).ConfigureAwait(true);
                HasStoredSecret = false;
            }
        }
        catch (LocalMcpException ex)
        {
            ErrorMessage = T.Format("Profiles.PasswordNotStored", CoreText.ForUser(ex));
            return;
        }

        try
        {
            if (!SupportsClientKeyPassword)
            {
                // SQLite has no client certificate; do not keep a key password it can never use.
                if (HasStoredClientKeyPassword)
                {
                    await _secrets.RemoveAsync(Id, SecretKind.ClientKeyPassword).ConfigureAwait(true);
                    HasStoredClientKeyPassword = false;
                }
            }
            else if (ClientKeyPassword.Length > 0)
            {
                await _secrets.SetAsync(Id, SecretKind.ClientKeyPassword, ClientKeyPassword).ConfigureAwait(true);
                HasStoredClientKeyPassword = true;
            }
            else if (RemoveStoredClientKeyPassword && HasStoredClientKeyPassword)
            {
                await _secrets.RemoveAsync(Id, SecretKind.ClientKeyPassword).ConfigureAwait(true);
                HasStoredClientKeyPassword = false;
            }
        }
        catch (LocalMcpException ex)
        {
            ErrorMessage = T.Format("Profiles.ClientKeyPasswordNotStored", CoreText.ForUser(ex));
            return;
        }

        Password = string.Empty;
        RemoveStoredPassword = false;
        ClientKeyPassword = string.Empty;
        RemoveStoredClientKeyPassword = false;
        IsNew = false;
        InfoMessage = T.Get("Profiles.Saved");
        Saved?.Invoke(this, profile);
    }

    /// <summary>
    /// The name of the API source called <paramref name="name"/> (case-insensitive), or null. An
    /// API source store that is missing or cannot be read does not stop the save: the API store
    /// refuses its own changes until its file is fixed.
    /// </summary>
    private async Task<string?> ApiNamedAsync(string name)
    {
        if (_apis is null)
        {
            return null;
        }

        try
        {
            return (await _apis.FindAsync(name).ConfigureAwait(true))?.Name;
        }
        catch (LocalMcpException)
        {
            return null;
        }
    }

    /// <summary>The typed secrets, falling back to the stored ones unless the user asked to remove them.</summary>
    private async Task<ProfileSecrets> ResolveSecretsForTestAsync()
    {
        var password = await ResolveSecretForTestAsync(SecretKind.Password, Password, RemoveStoredPassword).ConfigureAwait(true);
        var clientKeyPassword = SupportsClientKeyPassword
            ? await ResolveSecretForTestAsync(SecretKind.ClientKeyPassword, ClientKeyPassword, RemoveStoredClientKeyPassword).ConfigureAwait(true)
            : null;
        return new ProfileSecrets(password, clientKeyPassword);
    }

    private async Task<string?> ResolveSecretForTestAsync(SecretKind kind, string typed, bool remove)
    {
        if (typed.Length > 0)
        {
            return typed;
        }

        if (IsNew || remove)
        {
            return null;
        }

        return await _secrets.GetAsync(Id, kind).ConfigureAwait(true);
    }

    /// <summary>Builds the profile from the current field values; false with a message when a field is invalid.</summary>
    internal bool TryBuildProfile(out Profile profile, out string? error)
    {
        profile = null!;
        var errors = new List<string>();

        var name = Name.Trim();
        if (name.Length == 0)
        {
            errors.Add(T.Get("Profiles.NameRequired"));
        }

        if (string.IsNullOrWhiteSpace(ConnectionString))
        {
            errors.Add(T.Get("Profiles.ConnectionStringRequired"));
        }

        var maxRows = ParsePositive(MaxRowsText, T.Get("Profiles.MaxRows"), errors, int.MaxValue);
        var maxKiB = ParsePositive(MaxKiBText, T.Get("Profiles.FieldMaxResultKiB"), errors, long.MaxValue / KiB);
        var timeoutSeconds = ParsePositive(TimeoutSecondsText, T.Get("Profiles.FieldQueryTimeout"), errors, 24 * 3600);
        long? loadRows = string.IsNullOrWhiteSpace(LoadMaxRowsText)
            ? null
            : ParsePositive(LoadMaxRowsText, T.Get("Profiles.FieldLoadRows"), errors, long.MaxValue);
        var loadMiB = ParsePositive(LoadMaxMiBText, T.Get("Profiles.FieldLoadMiB"), errors, long.MaxValue / MiB);
        var loadMinutes = ParsePositive(LoadTimeoutMinutesText, T.Get("Profiles.FieldLoadTimeout"), errors, 7 * 24 * 60);

        if (errors.Count > 0)
        {
            error = string.Join(Environment.NewLine, errors);
            return false;
        }

        profile = new Profile
        {
            Id = Id,
            Name = name,
            Description = Description.Trim(),
            Kind = Kind,
            ConnectionString = ConnectionString.Trim(),
            WriteMode = WriteMode,
            EnabledForAgents = EnabledForAgents,
            QueryCeiling = new QueryLimits((int)maxRows, maxKiB * KiB, TimeSpan.FromSeconds(timeoutSeconds)),
            LoadCeiling = new LoadLimits(loadRows, loadMiB * MiB, TimeSpan.FromMinutes(loadMinutes)),
        };
        error = null;
        return true;
    }

    private static long ParsePositive(string text, string label, List<string> errors, long max)
    {
        if (!long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var value) || value <= 0)
        {
            errors.Add(T.Format("Profiles.MustBePositive", label));
            return 0;
        }

        if (value > max)
        {
            errors.Add(T.Format("Profiles.AtMost", label, max));
            return 0;
        }

        return value;
    }

    private static long DivideRoundingUp(long value, long unit) => (value + unit - 1) / unit;

    private static string Format(long value) => value.ToString(CultureInfo.CurrentCulture);
}
