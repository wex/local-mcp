using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.App.Features.Apis;

/// <summary>One choice of a combo box: a value with its text in the UI language.</summary>
internal sealed record ApiChoice<TValue>(TValue Value, string Title);

/// <summary>
/// Edits one API source, new or existing (PLAN 7g). The secret (API key, token, password or
/// client secret) is never read back into the editor: an empty secret box keeps the stored one.
/// Test uses a typed secret without saving it, or the stored one when none is typed (PLAN 7i).
/// The store validates the source on save; the checks here only catch what can be told from
/// the fields alone.
/// </summary>
internal sealed partial class ApiSourceEditorViewModel : ObservableObject
{
    /// <summary>The GraphQL query the test sends: every endpoint answers it, and it reads nothing.</summary>
    public const string TestGraphQlQuery = "{ __typename }";

    /// <summary>Characters of the response body shown after a test.</summary>
    internal const int ExcerptLength = 400;

    private const long KiB = 1024;
    private const long MiB = 1024 * 1024;

    private readonly IApiSourceStore _sources;
    private readonly ISecretStore _secrets;
    private readonly IApiClient _client;

    public ApiSourceEditorViewModel(
        ApiSource? existing,
        bool hasStoredSecret,
        IApiSourceStore sources,
        ISecretStore secrets,
        IApiClient client)
    {
        _sources = sources;
        _secrets = secrets;
        _client = client;

        var s = existing ?? new ApiSource { Name = string.Empty, Kind = ApiKind.Rest, BaseUrl = string.Empty };
        Id = s.Id;
        IsNew = existing is null;
        HasStoredSecret = hasStoredSecret;

        Name = s.Name;
        Description = s.Description;
        Kind = s.Kind;
        BaseUrl = s.BaseUrl;
        AuthKind = s.Auth.Kind;
        AuthName = s.Auth.Name ?? string.Empty;
        AuthUserName = s.Auth.UserName ?? string.Empty;
        TokenUrl = s.Auth.TokenUrl ?? string.Empty;
        Scope = s.Auth.Scope ?? string.Empty;
        Audience = s.Auth.Audience ?? string.Empty;
        AllowedPathsText = Lines(s.AllowedPaths);
        ReadPostPathsText = Lines(s.ReadPostPaths);
        DefaultHeadersText = Lines(s.DefaultHeaders.Select(h => $"{h.Key}: {h.Value}"));
        AllowedRequestHeadersText = Lines(s.AllowedRequestHeaders);
        OpenApiUrl = s.OpenApiUrl ?? string.Empty;
        WriteMode = s.WriteMode;
        EnabledForAgents = s.EnabledForAgents;
        MaxKiBText = Format(DivideRoundingUp(s.ResponseCeiling.MaxBytes, KiB));
        TimeoutSecondsText = Format((long)Math.Ceiling(s.ResponseCeiling.Timeout.TotalSeconds));
        LoadMaxRowsText = s.LoadCeiling.MaxRows is { } rows ? Format(rows) : string.Empty;
        LoadMaxMiBText = Format(DivideRoundingUp(s.LoadCeiling.MaxBytes, MiB));
        LoadTimeoutMinutesText = Format((long)Math.Ceiling(s.LoadCeiling.Timeout.TotalMinutes));
        RequestsPerMinuteText = Format(s.RequestsPerMinute);
    }

    /// <summary>Raised after a successful save, with the source as stored.</summary>
    public event EventHandler<ApiSource>? Saved;

    /// <summary>Raised when the store refused a save for a reason other than validation (the file may be unusable).</summary>
    public event EventHandler? StoreFailed;

    public Guid Id { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Heading))]
    public partial bool IsNew { get; private set; }

    public string Heading => T.Get(IsNew ? "Apis.HeadingNew" : "Apis.HeadingEdit");

    public IReadOnlyList<ApiChoice<ApiKind>> Kinds { get; } =
    [
        new(ApiKind.Rest, KindLabel(ApiKind.Rest)),
        new(ApiKind.GraphQl, KindLabel(ApiKind.GraphQl)),
    ];

    public IReadOnlyList<ApiChoice<ApiAuthKind>> AuthKinds { get; } =
        [.. Enum.GetValues<ApiAuthKind>().Select(k => new ApiChoice<ApiAuthKind>(k, AuthKindLabel(k)))];

    public IReadOnlyList<WriteModeOption> WriteModes { get; } = CreateWriteModes();

    /// <summary>The write modes with their text for APIs, in the current UI language.</summary>
    internal static IReadOnlyList<WriteModeOption> CreateWriteModes() =>
    [
        new(WriteMode.Never, T.Get("Apis.WriteNeverTitle"), T.Get("Apis.WriteNeverExplanation")),
        new(WriteMode.Ask, T.Get("Apis.WriteAskTitle"), T.Get("Apis.WriteAskExplanation")),
        new(WriteMode.Allow, T.Get("Apis.WriteAllowTitle"), T.Get("Apis.WriteAllowExplanation")),
    ];

    /// <summary>The name of an API kind; protocol names are not translated.</summary>
    public static string KindLabel(ApiKind kind) => kind switch
    {
        ApiKind.Rest => "REST",
        ApiKind.GraphQl => "GraphQL",
        _ => kind.ToString(),
    };

    public static string AuthKindLabel(ApiAuthKind kind) => kind switch
    {
        ApiAuthKind.None => T.Get("Apis.AuthNone"),
        ApiAuthKind.ApiKeyHeader => T.Get("Apis.AuthApiKeyHeader"),
        ApiAuthKind.ApiKeyQuery => T.Get("Apis.AuthApiKeyQuery"),
        ApiAuthKind.Bearer => T.Get("Apis.AuthBearer"),
        ApiAuthKind.Basic => T.Get("Apis.AuthBasic"),
        ApiAuthKind.ClientCredentials => T.Get("Apis.AuthClientCredentials"),
        _ => kind.ToString(),
    };

    [ObservableProperty]
    public partial string Name { get; set; }

    [ObservableProperty]
    public partial string Description { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRest))]
    [NotifyPropertyChangedFor(nameof(BaseUrlLabel))]
    [NotifyPropertyChangedFor(nameof(BaseUrlHint))]
    [NotifyPropertyChangedFor(nameof(TestHint))]
    public partial ApiKind Kind { get; set; }

    /// <summary>True for REST: allowed paths, read POST paths, the OpenAPI URL and the test path apply.</summary>
    public bool IsRest => Kind == ApiKind.Rest;

    public string BaseUrlLabel => T.Get(IsRest ? "Apis.BaseUrlRest" : "Apis.BaseUrlGraphQl");

    public string BaseUrlHint => T.Get(IsRest ? "Apis.BaseUrlRestHint" : "Apis.BaseUrlGraphQlHint");

    [ObservableProperty]
    public partial string BaseUrl { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsAuthName))]
    [NotifyPropertyChangedFor(nameof(AuthNameLabel))]
    [NotifyPropertyChangedFor(nameof(ShowsUserName))]
    [NotifyPropertyChangedFor(nameof(UserNameLabel))]
    [NotifyPropertyChangedFor(nameof(ShowsClientCredentials))]
    [NotifyPropertyChangedFor(nameof(ShowsSecret))]
    [NotifyPropertyChangedFor(nameof(SecretLabel))]
    [NotifyPropertyChangedFor(nameof(SecretHint))]
    public partial ApiAuthKind AuthKind { get; set; }

    /// <summary>API key in a header or query parameter: the name of either.</summary>
    public bool ShowsAuthName => AuthKind is ApiAuthKind.ApiKeyHeader or ApiAuthKind.ApiKeyQuery;

    public string AuthNameLabel => T.Get(AuthKind == ApiAuthKind.ApiKeyQuery ? "Apis.AuthQueryParameterName" : "Apis.AuthHeaderName");

    /// <summary>Basic: the user name; client credentials: the client id.</summary>
    public bool ShowsUserName => AuthKind is ApiAuthKind.Basic or ApiAuthKind.ClientCredentials;

    public string UserNameLabel => T.Get(AuthKind == ApiAuthKind.ClientCredentials ? "Apis.AuthClientId" : "Apis.AuthUserName");

    /// <summary>Client credentials: token URL, scope and audience.</summary>
    public bool ShowsClientCredentials => AuthKind == ApiAuthKind.ClientCredentials;

    /// <summary>Every kind but none has a secret.</summary>
    public bool ShowsSecret => AuthKind != ApiAuthKind.None;

    public string SecretLabel => AuthKind switch
    {
        ApiAuthKind.ApiKeyHeader or ApiAuthKind.ApiKeyQuery => T.Get("Apis.SecretApiKey"),
        ApiAuthKind.Bearer => T.Get("Apis.SecretToken"),
        ApiAuthKind.Basic => T.Get("Apis.SecretPassword"),
        ApiAuthKind.ClientCredentials => T.Get("Apis.SecretClientSecret"),
        _ => string.Empty,
    };

    public string SecretHint => T.Get(HasStoredSecret ? "Apis.SecretHintStored" : "Apis.SecretHintNone");

    [ObservableProperty]
    public partial string AuthName { get; set; }

    [ObservableProperty]
    public partial string AuthUserName { get; set; }

    [ObservableProperty]
    public partial string TokenUrl { get; set; }

    [ObservableProperty]
    public partial string Scope { get; set; }

    [ObservableProperty]
    public partial string Audience { get; set; }

    /// <summary>A new secret typed by the user. Empty means "keep the stored one".</summary>
    [ObservableProperty]
    public partial string Secret { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SecretHint))]
    public partial bool HasStoredSecret { get; private set; }

    /// <summary>Allowed path prefixes, one per line; empty allows every path under the base.</summary>
    [ObservableProperty]
    public partial string AllowedPathsText { get; set; }

    /// <summary>POST path prefixes that only read, one per line.</summary>
    [ObservableProperty]
    public partial string ReadPostPathsText { get; set; }

    /// <summary>Headers sent with every request, <c>Name: value</c> per line.</summary>
    [ObservableProperty]
    public partial string DefaultHeadersText { get; set; }

    /// <summary>Extra request header names an agent may set, one per line.</summary>
    [ObservableProperty]
    public partial string AllowedRequestHeadersText { get; set; }

    [ObservableProperty]
    public partial string OpenApiUrl { get; set; }

    [ObservableProperty]
    public partial WriteMode WriteMode { get; set; }

    [ObservableProperty]
    public partial bool EnabledForAgents { get; set; }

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

    [ObservableProperty]
    public partial string RequestsPerMinuteText { get; set; }

    /// <summary>Validation or save error shown under the form; null when there is none.</summary>
    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    [ObservableProperty]
    public partial string? InfoMessage { get; private set; }

    /// <summary>REST: the path the test sends a GET to, relative to the base.</summary>
    [ObservableProperty]
    public partial string TestPath { get; set; } = "/";

    public string TestHint => IsRest ? T.Get("Apis.TestHintRest") : T.Format("Apis.TestHintGraphQl", TestGraphQlQuery);

    [ObservableProperty]
    public partial ConnectionTestState TestState { get; private set; }

    /// <summary>The test's outcome: status, content type and time, or the error.</summary>
    [ObservableProperty]
    public partial string? TestMessage { get; private set; }

    /// <summary>The start of the response body (already redacted by the client), or null.</summary>
    [ObservableProperty]
    public partial string? TestExcerpt { get; private set; }

    [RelayCommand]
    private async Task TestAsync()
    {
        ErrorMessage = null;
        TestExcerpt = null;
        if (!TryBuildSource(out var source, out var error))
        {
            TestState = ConnectionTestState.Failed;
            TestMessage = error;
            return;
        }

        var path = string.IsNullOrWhiteSpace(TestPath) ? "/" : TestPath.Trim();
        TestState = ConnectionTestState.Running;
        TestMessage = T.Get("Apis.Testing");
        try
        {
            // A secret typed here (not saved yet) goes to the client for this call only; the
            // client treats it like a stored one, redaction included (PLAN 7i). Without one,
            // the client reads the stored secret by the source's id. Test never stores it.
            // The client applies the source's timeout; the token is a backstop so the button
            // never stays busy forever.
            var options = new ApiCallOptions(source.ResponseCeiling)
            {
                SecretOverride = ShowsSecret && Secret.Length > 0 ? Secret : null,
            };
            using var cts = new CancellationTokenSource(source.ResponseCeiling.Timeout + TimeSpan.FromSeconds(15));
            var response = Kind == ApiKind.GraphQl
                ? await _client.GraphQlAsync(source, new GraphQlRequest(TestGraphQlQuery), options, cts.Token).ConfigureAwait(true)
                : await _client.SendAsync(source, new ApiRequest("GET", path), options, cts.Token).ConfigureAwait(true);
            TestState = response.Status is >= 200 and < 300 ? ConnectionTestState.Succeeded : ConnectionTestState.Failed;
            TestMessage = T.Format(
                "Apis.TestResult",
                response.Status,
                response.ContentType ?? T.Get("Apis.TestNoContentType"),
                response.ElapsedMs);
            TestExcerpt = Excerpt(response);
        }
        catch (LocalMcpException ex)
        {
            TestState = ConnectionTestState.Failed;
            TestMessage = $"{ex.Code.ToWire()}: {CoreText.ForUser(ex)}";
        }
        catch (OperationCanceledException)
        {
            TestState = ConnectionTestState.Failed;
            TestMessage = T.Format("Apis.TestTimedOut", ErrorCode.Timeout.ToWire());
        }
#pragma warning disable CA1031 // Any failure of the test is reported to the user, never thrown.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            TestState = ConnectionTestState.Failed;
            TestMessage = T.Format("Apis.TestUnexpectedError", ErrorCode.Internal.ToWire(), ex.GetType().Name);
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        ErrorMessage = null;
        InfoMessage = null;
        if (!TryBuildSource(out var source, out var error))
        {
            ErrorMessage = error;
            return;
        }

        try
        {
            await _sources.SaveAsync(source).ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            if (ex.Code == ErrorCode.Usage)
            {
                ErrorMessage = CoreText.ForUser(ex);
            }
            else
            {
                ErrorMessage = $"{ex.Code.ToWire()}: {CoreText.ForUser(ex)}";
                StoreFailed?.Invoke(this, EventArgs.Empty);
            }

            return;
        }

        try
        {
            if (!ShowsSecret)
            {
                // No authentication: do not keep a secret nothing uses.
                if (HasStoredSecret)
                {
                    await _secrets.RemoveAsync(Id, SecretKind.Password).ConfigureAwait(true);
                    HasStoredSecret = false;
                }
            }
            else if (Secret.Length > 0)
            {
                await _secrets.SetAsync(Id, SecretKind.Password, Secret).ConfigureAwait(true);
                HasStoredSecret = true;
            }
        }
        catch (LocalMcpException ex)
        {
            IsNew = false;
            ErrorMessage = T.Format("Apis.SecretNotStored", CoreText.ForUser(ex));
            Saved?.Invoke(this, source);
            return;
        }

        Secret = string.Empty;
        IsNew = false;
        InfoMessage = T.Get("Apis.Saved");
        Saved?.Invoke(this, source);
    }

    /// <summary>Builds the source from the current field values; false with a message when a field is invalid.</summary>
    internal bool TryBuildSource(out ApiSource source, out string? error)
    {
        source = null!;
        var errors = new List<string>();

        var name = Name.Trim();
        if (name.Length == 0)
        {
            errors.Add(T.Get("Apis.NameRequired"));
        }

        var baseUrl = BaseUrl.Trim();
        if (baseUrl.Length == 0)
        {
            errors.Add(T.Get("Apis.BaseUrlRequired"));
        }
        else if (CheckUrl(baseUrl, BaseUrlLabel) is { } urlError)
        {
            errors.Add(urlError);
        }

        var auth = BuildAuth(errors);

        var defaultHeaders = ParseHeaders(DefaultHeadersText, errors);
        var allowedHeaders = SplitLines(AllowedRequestHeadersText);
        foreach (var header in allowedHeaders.Where(h => !HeaderName().IsMatch(h)))
        {
            errors.Add(T.Format("Apis.HeaderNameInvalid", header));
        }

        var openApi = IsRest ? OpenApiUrl.Trim() : string.Empty;

        var maxKiB = ParsePositive(MaxKiBText, T.Get("Apis.FieldMaxResponseKiB"), errors, long.MaxValue / KiB);
        var timeoutSeconds = ParsePositive(TimeoutSecondsText, T.Get("Apis.FieldTimeout"), errors, 24 * 3600);
        long? loadRows = string.IsNullOrWhiteSpace(LoadMaxRowsText)
            ? null
            : ParsePositive(LoadMaxRowsText, T.Get("Apis.FieldLoadRows"), errors, long.MaxValue);
        var loadMiB = ParsePositive(LoadMaxMiBText, T.Get("Apis.FieldLoadMiB"), errors, long.MaxValue / MiB);
        var loadMinutes = ParsePositive(LoadTimeoutMinutesText, T.Get("Apis.FieldLoadTimeout"), errors, 7 * 24 * 60);
        var perMinute = ParsePositive(RequestsPerMinuteText, T.Get("Apis.FieldRequestsPerMinute"), errors, 6000);

        if (errors.Count > 0)
        {
            error = string.Join(Environment.NewLine, errors);
            return false;
        }

        source = new ApiSource
        {
            Id = Id,
            Name = name,
            Description = Description.Trim(),
            Kind = Kind,
            BaseUrl = baseUrl,
            Auth = auth,

            // Paths and the OpenAPI document are REST settings; a GraphQL source keeps none.
            AllowedPaths = IsRest ? SplitLines(AllowedPathsText) : [],
            ReadPostPaths = IsRest ? SplitLines(ReadPostPathsText) : [],
            DefaultHeaders = defaultHeaders,
            AllowedRequestHeaders = allowedHeaders,
            OpenApiUrl = openApi.Length == 0 ? null : openApi,
            WriteMode = WriteMode,
            ResponseCeiling = new ApiLimits(maxKiB * KiB, TimeSpan.FromSeconds(timeoutSeconds)),
            LoadCeiling = new LoadLimits(loadRows, loadMiB * MiB, TimeSpan.FromMinutes(loadMinutes)),
            RequestsPerMinute = (int)perMinute,
            EnabledForAgents = EnabledForAgents,
        };
        error = null;
        return true;
    }

    /// <summary>The authentication settings of the chosen kind; the other kinds' fields are left out.</summary>
    private ApiAuth BuildAuth(List<string> errors)
    {
        var name = AuthName.Trim();
        var userName = AuthUserName.Trim();
        var tokenUrl = TokenUrl.Trim();

        if (ShowsAuthName)
        {
            if (name.Length == 0)
            {
                errors.Add(T.Format("Apis.FieldRequired", AuthNameLabel));
            }
            else if (AuthKind == ApiAuthKind.ApiKeyHeader && !HeaderName().IsMatch(name))
            {
                errors.Add(T.Format("Apis.HeaderNameInvalid", name));
            }
            else if (AuthKind == ApiAuthKind.ApiKeyQuery && name.Any(c => char.IsWhiteSpace(c) || c is '&' or '=' or '#' or '?' or '/'))
            {
                errors.Add(T.Format("Apis.ParameterNameInvalid", name));
            }
        }

        if (ShowsUserName && userName.Length == 0)
        {
            errors.Add(T.Format("Apis.FieldRequired", UserNameLabel));
        }

        if (ShowsClientCredentials)
        {
            if (tokenUrl.Length == 0)
            {
                errors.Add(T.Format("Apis.FieldRequired", T.Get("Apis.AuthTokenUrl")));
            }
            else if (CheckUrl(tokenUrl, T.Get("Apis.AuthTokenUrl")) is { } urlError)
            {
                errors.Add(urlError);
            }
        }

        // Basic may have an empty password; every other kind needs its secret.
        if (ShowsSecret && AuthKind != ApiAuthKind.Basic && Secret.Length == 0 && !HasStoredSecret)
        {
            errors.Add(T.Format("Apis.FieldRequired", SecretLabel));
        }

        return AuthKind switch
        {
            ApiAuthKind.ApiKeyHeader or ApiAuthKind.ApiKeyQuery => new ApiAuth { Kind = AuthKind, Name = name },
            ApiAuthKind.Bearer => new ApiAuth { Kind = AuthKind },
            ApiAuthKind.Basic => new ApiAuth { Kind = AuthKind, UserName = userName },
            ApiAuthKind.ClientCredentials => new ApiAuth
            {
                Kind = AuthKind,
                UserName = userName,
                TokenUrl = tokenUrl,
                Scope = Scope.Trim() is { Length: > 0 } scope ? scope : null,
                Audience = Audience.Trim() is { Length: > 0 } audience ? audience : null,
            },
            _ => new ApiAuth(),
        };
    }

    /// <summary>
    /// An absolute <c>https</c> URL, or <c>http</c> to a loopback address; null when it is one.
    /// The store checks the rest (user info, query, fragment).
    /// </summary>
    private static string? CheckUrl(string text, string label)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return T.Format("Apis.UrlInvalid", label);
        }

        return uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback ? T.Format("Apis.UrlNotHttps", label) : null;
    }

    private static Dictionary<string, string> ParseHeaders(string text, List<string> errors)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in SplitLines(text))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            var name = colon > 0 ? line[..colon].Trim() : string.Empty;
            if (colon <= 0 || !HeaderName().IsMatch(name))
            {
                errors.Add(T.Format("Apis.HeaderLineInvalid", line));
            }
            else if (!headers.TryAdd(name, line[(colon + 1)..].Trim()))
            {
                errors.Add(T.Format("Apis.HeaderTwice", name));
            }
        }

        return headers;
    }

    private static string? Excerpt(ApiResponse response)
    {
        var body = response.Json?.ToJsonString() ?? response.Text;
        if (string.IsNullOrEmpty(body))
        {
            return null;
        }

        return body.Length > ExcerptLength || response.Truncated ? body[..Math.Min(body.Length, ExcerptLength)] + "…" : body;
    }

    private static List<string> SplitLines(string text) =>
        [.. text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Distinct(StringComparer.Ordinal)];

    private static string Lines(IEnumerable<string> lines) => string.Join(Environment.NewLine, lines);

    private static long ParsePositive(string text, string label, List<string> errors, long max)
    {
        if (!long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var value) || value <= 0)
        {
            errors.Add(T.Format("Apis.MustBePositive", label));
            return 0;
        }

        if (value > max)
        {
            errors.Add(T.Format("Apis.AtMost", label, max));
            return 0;
        }

        return value;
    }

    private static long DivideRoundingUp(long value, long unit) => (value + unit - 1) / unit;

    private static string Format(long value) => value.ToString(CultureInfo.CurrentCulture);

    /// <summary>An HTTP header (or query parameter) name: an RFC 9110 token.</summary>
    [GeneratedRegex(@"^[!#$%&'*+.^_`|~0-9A-Za-z-]+$")]
    private static partial Regex HeaderName();
}
