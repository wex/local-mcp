using System.Net;
using System.Text.Json.Nodes;
using LocalMcp.App.Features.Apis;
using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Tests.Features.Profiles;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Features.Apis;

[EnglishUi]
public sealed class ApisViewModelTests
{
    private readonly ApisPage _page = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_list_shows_every_source_with_its_kind_and_write_mode()
    {
        await _page.Store.SaveAsync(TestApis.Rest("b-rest") with { WriteMode = WriteMode.Ask }, Ct);
        await _page.Store.SaveAsync(TestApis.GraphQl("a-gql"), Ct);
        var vm = _page.Create();

        await vm.LoadAsync();

        Assert.Equal(["a-gql", "b-rest"], vm.Sources.Select(s => s.Name));
        Assert.Equal("GraphQL  ·  write: Never", ApiSourceSummaryConverter.Summary(vm.Sources[0]));
        Assert.Equal("REST  ·  write: Ask", ApiSourceSummaryConverter.Summary(vm.Sources[1]));
        Assert.Null(vm.Editor);
        Assert.True(vm.IsEditable);
        Assert.Null(vm.FileProblem);
    }

    [Fact]
    public async Task Add_saves_the_source_and_its_secret_separately()
    {
        var vm = _page.Create();
        await vm.LoadAsync();

        vm.AddCommand.Execute(null);
        var editor = vm.Editor!;
        Assert.True(editor.IsNew);
        Assert.Equal("New API", editor.Heading);
        editor.Name = "crm";
        editor.Description = "Customers and deals.";
        editor.Kind = ApiKind.Rest;
        editor.BaseUrl = " https://crm.example.com/api ";
        editor.AuthKind = ApiAuthKind.ApiKeyHeader;
        editor.AuthName = "X-Api-Key";
        editor.Secret = "k3y";
        editor.AllowedPathsText = "/v1/customers\r\n\r\n/v1/deals\n";
        editor.ReadPostPathsText = "/v1/search";
        editor.DefaultHeadersText = "Accept-Version: 2\nX-Tenant:  acme ";
        editor.AllowedRequestHeadersText = "Prefer";
        editor.OpenApiUrl = "/openapi.json";
        editor.WriteMode = WriteMode.Ask;
        editor.MaxKiBText = "64";
        editor.TimeoutSecondsText = "10";
        editor.LoadMaxRowsText = "1000";
        editor.LoadMaxMiBText = "50";
        editor.LoadTimeoutMinutesText = "5";
        editor.RequestsPerMinuteText = "120";
        editor.EnabledForAgents = false;

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Null(editor.ErrorMessage);
        Assert.Equal("Saved.", editor.InfoMessage);
        var saved = Assert.Single(await _page.Store.ListAsync(Ct));
        Assert.Equal(editor.Id, saved.Id);
        Assert.Equal("crm", saved.Name);
        Assert.Equal("Customers and deals.", saved.Description);
        Assert.Equal("https://crm.example.com/api", saved.BaseUrl);
        Assert.Equal(new ApiAuth { Kind = ApiAuthKind.ApiKeyHeader, Name = "X-Api-Key" }, saved.Auth);
        Assert.Equal(["/v1/customers", "/v1/deals"], saved.AllowedPaths);
        Assert.Equal(["/v1/search"], saved.ReadPostPaths);
        Assert.Equal("2", saved.DefaultHeaders["Accept-Version"]);
        Assert.Equal("acme", saved.DefaultHeaders["X-Tenant"]);
        Assert.Equal(["Prefer"], saved.AllowedRequestHeaders);
        Assert.Equal("/openapi.json", saved.OpenApiUrl);
        Assert.Equal(WriteMode.Ask, saved.WriteMode);
        Assert.Equal(new ApiLimits(64 * 1024, TimeSpan.FromSeconds(10)), saved.ResponseCeiling);
        Assert.Equal(new LoadLimits(1000, 50L * 1024 * 1024, TimeSpan.FromMinutes(5)), saved.LoadCeiling);
        Assert.Equal(120, saved.RequestsPerMinute);
        Assert.False(saved.EnabledForAgents);

        // The secret is in the secret store only, and not kept in the editor.
        Assert.Equal("k3y", await _page.Secrets.GetAsync(saved.Id, SecretKind.Password, Ct));
        Assert.DoesNotContain("k3y", System.Text.Json.JsonSerializer.Serialize(saved), StringComparison.Ordinal);
        Assert.Equal(string.Empty, editor.Secret);
        Assert.True(editor.HasStoredSecret);
        Assert.False(editor.IsNew);
        Assert.Equal("Edit API", editor.Heading);
        Assert.Same(editor, vm.Editor);
        Assert.Equal(saved.Id, vm.SelectedSource?.Id);
        Assert.True(vm.RemoveCommand.CanExecute(null));
    }

    [Fact]
    public async Task Selecting_a_source_never_shows_the_stored_secret()
    {
        var source = TestApis.Rest(auth: new ApiAuth { Kind = ApiAuthKind.Basic, UserName = "me" });
        await _page.Store.SaveAsync(source, Ct);
        await _page.Secrets.SetAsync(source.Id, SecretKind.Password, "hidden", Ct);

        var (_, editor) = await _page.OpenAsync(source);

        Assert.Equal("shop-api", editor.Name);
        Assert.Equal("https://api.example.com/v1", editor.BaseUrl);
        Assert.Equal(ApiAuthKind.Basic, editor.AuthKind);
        Assert.Equal("me", editor.AuthUserName);
        Assert.Equal(string.Empty, editor.Secret);
        Assert.True(editor.HasStoredSecret);
        Assert.Contains("Leave empty to keep it", editor.SecretHint, StringComparison.Ordinal);
        Assert.DoesNotContain(typeof(ApiSourceEditorViewModel).GetProperties(), p => p.PropertyType == typeof(string) && p.GetValue(editor) is "hidden");
    }

    [Fact]
    public async Task Saving_with_an_empty_secret_keeps_the_stored_one()
    {
        var source = TestApis.Rest();
        await _page.Store.SaveAsync(source, Ct);
        await _page.Secrets.SetAsync(source.Id, SecretKind.Password, "old", Ct);
        var (_, editor) = await _page.OpenAsync(source);

        editor.Description = "Changed.";
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Null(editor.ErrorMessage);
        Assert.Equal("Changed.", (await _page.Store.FindAsync("shop-api", Ct))!.Description);
        Assert.Equal("old", await _page.Secrets.GetAsync(source.Id, SecretKind.Password, Ct));
        Assert.True(editor.HasStoredSecret);
    }

    [Fact]
    public async Task A_typed_secret_replaces_the_stored_one()
    {
        var source = TestApis.Rest();
        await _page.Store.SaveAsync(source, Ct);
        await _page.Secrets.SetAsync(source.Id, SecretKind.Password, "old", Ct);
        var (_, editor) = await _page.OpenAsync(source);

        editor.Secret = "new";
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal("new", await _page.Secrets.GetAsync(source.Id, SecretKind.Password, Ct));
        Assert.Equal(string.Empty, editor.Secret);
    }

    [Fact]
    public async Task Choosing_no_authentication_removes_the_stored_secret_on_save()
    {
        var source = TestApis.Rest();
        await _page.Store.SaveAsync(source, Ct);
        await _page.Secrets.SetAsync(source.Id, SecretKind.Password, "old", Ct);
        var (_, editor) = await _page.OpenAsync(source);

        editor.AuthKind = ApiAuthKind.None;
        editor.Secret = "ignored";
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Null(editor.ErrorMessage);
        Assert.Null(await _page.Secrets.GetAsync(source.Id, SecretKind.Password, Ct));
        Assert.False(editor.HasStoredSecret);
        Assert.Equal(new ApiAuth(), (await _page.Store.FindAsync("shop-api", Ct))!.Auth);
    }

    [Fact]
    public async Task Remove_deletes_the_source_and_its_secret_after_confirmation()
    {
        var keep = TestApis.Rest("keep");
        var gone = TestApis.Rest("gone");
        await _page.Store.SaveAsync(keep, Ct);
        await _page.Store.SaveAsync(gone, Ct);
        await _page.Secrets.SetAsync(keep.Id, SecretKind.Password, "kept", Ct);
        await _page.Secrets.SetAsync(gone.Id, SecretKind.Password, "pw", Ct);
        var (vm, _) = await _page.OpenAsync(gone);

        await vm.RemoveCommand.ExecuteAsync(null);

        var (title, message) = Assert.Single(_page.Confirm.Asked);
        Assert.Equal("Remove API", title);
        Assert.Contains("'gone'", message, StringComparison.Ordinal);
        Assert.Null(await _page.Store.FindAsync("gone", Ct));
        Assert.Null(await _page.Secrets.GetAsync(gone.Id, SecretKind.Password, Ct));
        Assert.Equal("kept", await _page.Secrets.GetAsync(keep.Id, SecretKind.Password, Ct));
        Assert.Null(vm.Editor);
        Assert.Equal(["keep"], vm.Sources.Select(s => s.Name));
    }

    [Fact]
    public async Task Remove_does_nothing_when_not_confirmed()
    {
        var source = TestApis.Rest();
        await _page.Store.SaveAsync(source, Ct);
        await _page.Secrets.SetAsync(source.Id, SecretKind.Password, "pw", Ct);
        var (vm, _) = await _page.OpenAsync(source);
        _page.Confirm.Answer = false;

        await vm.RemoveCommand.ExecuteAsync(null);

        Assert.NotNull(await _page.Store.FindAsync("shop-api", Ct));
        Assert.Equal("pw", await _page.Secrets.GetAsync(source.Id, SecretKind.Password, Ct));
        Assert.NotNull(vm.Editor);
    }

    [Fact]
    public async Task Remove_is_disabled_for_an_unsaved_source()
    {
        var vm = _page.Create();
        await vm.LoadAsync();
        vm.AddCommand.Execute(null);

        Assert.False(vm.RemoveCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(ApiAuthKind.None, false, false, false, false, "")]
    [InlineData(ApiAuthKind.ApiKeyHeader, true, false, false, true, "API key")]
    [InlineData(ApiAuthKind.ApiKeyQuery, true, false, false, true, "API key")]
    [InlineData(ApiAuthKind.Bearer, false, false, false, true, "Token")]
    [InlineData(ApiAuthKind.Basic, false, true, false, true, "Password")]
    [InlineData(ApiAuthKind.ClientCredentials, false, true, true, true, "Client secret")]
    public void Each_authentication_kind_shows_its_own_fields(
        ApiAuthKind kind, bool name, bool userName, bool clientCredentials, bool secret, string secretLabel)
    {
        var editor = NewEditor();
        var changed = new List<string?>();
        editor.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        editor.AuthKind = kind;

        Assert.Equal(name, editor.ShowsAuthName);
        Assert.Equal(userName, editor.ShowsUserName);
        Assert.Equal(clientCredentials, editor.ShowsClientCredentials);
        Assert.Equal(secret, editor.ShowsSecret);
        Assert.Equal(secretLabel, editor.SecretLabel);
        if (kind != ApiAuthKind.None)
        {
            Assert.Contains(nameof(ApiSourceEditorViewModel.ShowsSecret), changed);
            Assert.Contains(nameof(ApiSourceEditorViewModel.SecretLabel), changed);
        }
    }

    [Fact]
    public void Field_labels_follow_the_authentication_kind_and_the_api_kind()
    {
        var editor = NewEditor();

        editor.AuthKind = ApiAuthKind.ApiKeyHeader;
        Assert.Equal("Header name", editor.AuthNameLabel);
        editor.AuthKind = ApiAuthKind.ApiKeyQuery;
        Assert.Equal("Query parameter name", editor.AuthNameLabel);
        editor.AuthKind = ApiAuthKind.Basic;
        Assert.Equal("User name", editor.UserNameLabel);
        editor.AuthKind = ApiAuthKind.ClientCredentials;
        Assert.Equal("Client ID", editor.UserNameLabel);

        Assert.True(editor.IsRest);
        Assert.Equal("Base URL", editor.BaseUrlLabel);
        editor.Kind = ApiKind.GraphQl;
        Assert.False(editor.IsRest);
        Assert.Equal("Endpoint", editor.BaseUrlLabel);
        Assert.Contains("{ __typename }", editor.TestHint, StringComparison.Ordinal);
        Assert.Equal(Enum.GetValues<ApiAuthKind>(), editor.AuthKinds.Select(k => k.Value));
        Assert.Equal("OAuth 2 client credentials", editor.AuthKinds.Single(k => k.Value == ApiAuthKind.ClientCredentials).Title);
    }

    [Theory]
    [InlineData(ApiAuthKind.ApiKeyHeader, "Header name is required.")]
    [InlineData(ApiAuthKind.ApiKeyQuery, "Query parameter name is required.")]
    [InlineData(ApiAuthKind.Basic, "User name is required.")]
    [InlineData(ApiAuthKind.ClientCredentials, "Client ID is required.")]
    [InlineData(ApiAuthKind.ClientCredentials, "Token URL is required.")]
    [InlineData(ApiAuthKind.ClientCredentials, "Client secret is required.")]
    [InlineData(ApiAuthKind.Bearer, "Token is required.")]
    [InlineData(ApiAuthKind.ApiKeyHeader, "API key is required.")]
    public async Task Each_authentication_kind_requires_its_fields(ApiAuthKind kind, string expected)
    {
        var editor = NewEditor();
        editor.AuthKind = kind;

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.NotNull(editor.ErrorMessage);
        Assert.Contains(expected, editor.ErrorMessage.Split(Environment.NewLine));
        Assert.Empty(await _page.Store.ListAsync(Ct));
    }

    [Fact]
    public async Task Basic_may_have_an_empty_password()
    {
        var editor = NewEditor();
        editor.AuthKind = ApiAuthKind.Basic;
        editor.AuthUserName = "me";

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Null(editor.ErrorMessage);
        Assert.Null(await _page.Secrets.GetAsync(editor.Id, SecretKind.Password, Ct));
    }

    [Fact]
    public async Task Only_the_chosen_kinds_authentication_fields_are_saved()
    {
        var editor = NewEditor();
        editor.AuthKind = ApiAuthKind.ClientCredentials;
        editor.AuthName = "X-Leftover";
        editor.AuthUserName = "client-1";
        editor.TokenUrl = "https://login.example.com/oauth/token";
        editor.Scope = "read";
        editor.Audience = " ";
        editor.Secret = "cs";

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Null(editor.ErrorMessage);
        Assert.Equal(
            new ApiAuth { Kind = ApiAuthKind.ClientCredentials, UserName = "client-1", TokenUrl = "https://login.example.com/oauth/token", Scope = "read" },
            (await _page.Store.FindAsync("new-api", Ct))!.Auth);
        Assert.Equal("cs", await _page.Secrets.GetAsync(editor.Id, SecretKind.Password, Ct));
    }

    [Fact]
    public async Task A_graphql_source_keeps_no_rest_settings()
    {
        var editor = NewEditor();
        editor.AllowedPathsText = "/v1";
        editor.ReadPostPathsText = "/search";
        editor.OpenApiUrl = "/openapi.json";
        editor.Kind = ApiKind.GraphQl;
        editor.BaseUrl = "https://api.example.com/graphql";

        await editor.SaveCommand.ExecuteAsync(null);

        var saved = (await _page.Store.FindAsync("new-api", Ct))!;
        Assert.Equal(ApiKind.GraphQl, saved.Kind);
        Assert.Empty(saved.AllowedPaths);
        Assert.Empty(saved.ReadPostPaths);
        Assert.Null(saved.OpenApiUrl);
        Assert.Equal("/v1", editor.AllowedPathsText); // kept in the editor for a switch back
    }

    [Theory]
    [InlineData("", "The URL of the API is required.")]
    [InlineData("api.example.com", "Base URL must be a full https:// address.")]
    [InlineData("ftp://api.example.com", "Base URL must be a full https:// address.")]
    [InlineData("http://api.example.com", "Base URL must use https (http only to this computer).")]
    public async Task The_base_url_is_checked_before_the_store(string url, string expected)
    {
        var editor = NewEditor();
        editor.BaseUrl = url;

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal(expected, editor.ErrorMessage);
        Assert.Empty(await _page.Store.ListAsync(Ct));
    }

    [Theory]
    [InlineData("http://localhost:8080/api")]
    [InlineData("http://127.0.0.1/api")]
    [InlineData("https://internal.corp/api")]
    public async Task Https_and_loopback_http_pass_the_client_side_check(string url)
    {
        var editor = NewEditor();
        editor.BaseUrl = url;

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Null(editor.ErrorMessage);
    }

    [Fact]
    public async Task Field_errors_are_listed_together_without_calling_the_store()
    {
        var editor = NewEditor();
        editor.Name = " ";
        editor.DefaultHeadersText = "no colon here\nX-A: 1\nx-a: 2\nBad Name: 3";
        editor.AllowedRequestHeadersText = "Pre fer";
        editor.MaxKiBText = "lots";
        editor.TimeoutSecondsText = "0";
        editor.RequestsPerMinuteText = "6001";

        await editor.SaveCommand.ExecuteAsync(null);

        var errors = editor.ErrorMessage!.Split(Environment.NewLine);
        Assert.Contains("Name is required.", errors);
        Assert.Contains("'no colon here' is not a header: write \"Name: value\".", errors);
        Assert.Contains("The header x-a is given twice.", errors);
        Assert.Contains("'Bad Name: 3' is not a header: write \"Name: value\".", errors);
        Assert.Contains("'Pre fer' is not a valid header name.", errors);
        Assert.Contains("Max response size (KiB) must be a whole number greater than 0.", errors);
        Assert.Contains("Request timeout (seconds) must be a whole number greater than 0.", errors);
        Assert.Contains(errors, e => e.StartsWith("Requests per minute can be at most 6", StringComparison.Ordinal));
        Assert.Empty(await _page.Store.ListAsync(Ct));
    }

    [Fact]
    public async Task A_store_refusal_is_shown_inline_and_no_secret_is_stored()
    {
        await _page.Store.SaveAsync(TestApis.Rest("taken"), Ct);
        var vm = _page.Create();
        await vm.LoadAsync();
        vm.AddCommand.Execute(null);
        var editor = vm.Editor!;
        Fill(editor, "TAKEN");
        editor.AuthKind = ApiAuthKind.Bearer;
        editor.Secret = "pw";

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal("An API named 'TAKEN' already exists.", editor.ErrorMessage);
        Assert.True(editor.IsNew);
        Assert.Equal("pw", editor.Secret);
        Assert.Null(await _page.Secrets.GetAsync(editor.Id, SecretKind.Password, Ct));
        Assert.Single(await _page.Store.ListAsync(Ct));
    }

    [Theory]
    [InlineData("en-US", "A profile named 'shop' already exists.")]
    [InlineData("fi-FI", "Profiili nimeltä 'shop' on jo olemassa.")]
    public async Task Store_validation_messages_are_shown_in_the_ui_language(string culture, string expected)
    {
        using var _ = UiCulture.Use(culture);
        var store = new FailingApiSourceStore { SaveError = () => CoreText.Error(ErrorCode.Usage, "Profile.NameTaken", "shop") };
        var vm = _page.Create(store);
        vm.AddCommand.Execute(null);
        Fill(vm.Editor!, "shop");

        await vm.Editor!.SaveCommand.ExecuteAsync(null);

        Assert.Equal(expected, vm.Editor.ErrorMessage);
        Assert.True(vm.IsEditable);
    }

    [Fact]
    public async Task Rest_test_sends_a_get_to_the_typed_path_with_the_unsaved_settings()
    {
        _page.Client.OnSend = (_, _) => FakeApiClient.Json(HttpStatusCode.OK, new JsonObject { ["ok"] = true });
        var editor = NewEditor();
        editor.AllowedPathsText = "/v1";
        editor.TestPath = " /v1/status ";

        await editor.TestCommand.ExecuteAsync(null);

        Assert.Equal(ConnectionTestState.Succeeded, editor.TestState);
        Assert.Equal("HTTP 200  ·  application/json  ·  1 ms", editor.TestMessage);
        Assert.Equal("{\"ok\":true}", editor.TestExcerpt);
        var (kind, source, request) = Assert.Single(_page.Client.Calls);
        Assert.Equal("send", kind);
        Assert.Equal("new-api", source.Name);
        Assert.Equal(editor.Id, source.Id);
        Assert.Equal(["/v1"], source.AllowedPaths);
        var get = Assert.IsType<ApiRequest>(request);
        Assert.Equal(("GET", "/v1/status"), (get.Method, get.Path));
        Assert.Empty(get.Headers);
        Assert.Null(get.Body);
        Assert.Empty(await _page.Store.ListAsync(Ct)); // testing does not save
    }

    [Fact]
    public async Task Rest_test_defaults_to_the_root_path()
    {
        var editor = NewEditor();
        editor.TestPath = " ";

        await editor.TestCommand.ExecuteAsync(null);

        Assert.Equal("/", ((ApiRequest)_page.Client.Calls.Single().Request).Path);
    }

    [Fact]
    public async Task An_error_status_is_a_failed_test_that_still_shows_the_answer()
    {
        _page.Client.OnSend = (_, _) => new ApiResponse(401, [], "text/plain", null, "Invalid key [redacted]", false, 22, 87);
        var editor = NewEditor();

        await editor.TestCommand.ExecuteAsync(null);

        Assert.Equal(ConnectionTestState.Failed, editor.TestState);
        Assert.Equal("HTTP 401  ·  text/plain  ·  87 ms", editor.TestMessage);
        Assert.Equal("Invalid key [redacted]", editor.TestExcerpt);
    }

    [Fact]
    public async Task A_long_answer_is_cut_short()
    {
        _page.Client.OnSend = (_, _) => new ApiResponse(200, [], null, null, new string('x', 5000), true, 32769, 5);
        var editor = NewEditor();

        await editor.TestCommand.ExecuteAsync(null);

        Assert.Equal("HTTP 200  ·  no content type  ·  5 ms", editor.TestMessage);
        Assert.Equal(new string('x', ApiSourceEditorViewModel.ExcerptLength) + "…", editor.TestExcerpt);
    }

    [Fact]
    public async Task Graphql_test_sends_the_typename_query()
    {
        _page.Client.OnGraphQl = (_, _) => FakeApiClient.Json(HttpStatusCode.OK, new JsonObject { ["data"] = new JsonObject { ["__typename"] = "Query" } });
        var editor = NewEditor();
        editor.Kind = ApiKind.GraphQl;
        editor.BaseUrl = "https://api.example.com/graphql";

        await editor.TestCommand.ExecuteAsync(null);

        Assert.Equal(ConnectionTestState.Succeeded, editor.TestState);
        Assert.Equal("{\"data\":{\"__typename\":\"Query\"}}", editor.TestExcerpt);
        var (kind, source, request) = Assert.Single(_page.Client.Calls);
        Assert.Equal("graphql", kind);
        Assert.Equal(ApiKind.GraphQl, source.Kind);
        Assert.Equal("{ __typename }", ((GraphQlRequest)request).Query);
    }

    [Fact]
    public async Task Graphql_test_with_an_error_status_fails()
    {
        _page.Client.OnGraphQl = (_, _) => FakeApiClient.Json(HttpStatusCode.Forbidden, new JsonObject { ["errors"] = new JsonArray("forbidden") });
        var editor = NewEditor();
        editor.Kind = ApiKind.GraphQl;

        await editor.TestCommand.ExecuteAsync(null);

        Assert.Equal(ConnectionTestState.Failed, editor.TestState);
        Assert.StartsWith("HTTP 403", editor.TestMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_client_failure_shows_its_code_and_message()
    {
        _page.Client.OnSend = (_, _) => throw new LocalMcpException(ErrorCode.ConnectionFailed, "No such host is known. (api.example.com:443)");
        var editor = NewEditor();

        await editor.TestCommand.ExecuteAsync(null);

        Assert.Equal(ConnectionTestState.Failed, editor.TestState);
        Assert.Equal("CONNECTION_FAILED: No such host is known. (api.example.com:443)", editor.TestMessage);
        Assert.Null(editor.TestExcerpt);
    }

    [Fact]
    public async Task A_graphql_failure_shows_its_code_and_message()
    {
        _page.Client.OnGraphQl = (_, _) => throw new LocalMcpException(ErrorCode.Usage, "Subscriptions are refused.");
        var editor = NewEditor();
        editor.Kind = ApiKind.GraphQl;

        await editor.TestCommand.ExecuteAsync(null);

        Assert.Equal("USAGE: Subscriptions are refused.", editor.TestMessage);
    }

    [Fact]
    public async Task A_cancelled_test_reports_a_timeout_and_other_exceptions_an_internal_error()
    {
        var editor = NewEditor();

        _page.Client.OnSend = (_, _) => throw new OperationCanceledException();
        await editor.TestCommand.ExecuteAsync(null);
        Assert.Equal("TIMEOUT: The API did not answer in time.", editor.TestMessage);

        _page.Client.OnSend = (_, _) => throw new InvalidOperationException("boom");
        await editor.TestCommand.ExecuteAsync(null);
        Assert.Equal(ConnectionTestState.Failed, editor.TestState);
        Assert.Equal("INTERNAL: Unexpected error (InvalidOperationException).", editor.TestMessage);
    }

    [Fact]
    public async Task The_test_uses_a_typed_secret_without_saving_it()
    {
        var editor = NewEditor();
        editor.AuthKind = ApiAuthKind.Bearer;
        editor.Secret = "typed-secret";

        await editor.TestCommand.ExecuteAsync(null);

        Assert.Equal(ConnectionTestState.Succeeded, editor.TestState);
        Assert.Equal("typed-secret", Assert.Single(_page.Recorder.Options).SecretOverride);
        Assert.Single(_page.Client.Calls);
        Assert.Null(await _page.Secrets.GetAsync(editor.Id, SecretKind.Password, Ct));
        Assert.Empty(await _page.Store.ListAsync(Ct));
        Assert.Equal("typed-secret", editor.Secret); // still there for Save
        Assert.False(editor.HasStoredSecret);
        Assert.DoesNotContain("typed-secret", editor.TestMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_typed_secret_wins_over_the_stored_one_and_leaves_it_as_it_was()
    {
        var source = TestApis.Rest();
        await _page.Store.SaveAsync(source, Ct);
        await _page.Secrets.SetAsync(source.Id, SecretKind.Password, "stored", Ct);
        var (_, editor) = await _page.OpenAsync(source);
        editor.Secret = "new-one";

        await editor.TestCommand.ExecuteAsync(null);

        Assert.Equal("new-one", Assert.Single(_page.Recorder.Options).SecretOverride);
        Assert.Equal("stored", await _page.Secrets.GetAsync(source.Id, SecretKind.Password, Ct));
        Assert.True(editor.HasStoredSecret);
    }

    [Fact]
    public async Task The_graphql_test_uses_a_typed_secret_too()
    {
        var editor = NewEditor();
        editor.Kind = ApiKind.GraphQl;
        editor.BaseUrl = "https://api.example.com/graphql";
        editor.AuthKind = ApiAuthKind.ApiKeyHeader;
        editor.AuthName = "X-Api-Key";
        editor.Secret = "gql-key";

        await editor.TestCommand.ExecuteAsync(null);

        Assert.Equal("graphql", Assert.Single(_page.Client.Calls).Kind);
        Assert.Equal("gql-key", Assert.Single(_page.Recorder.Options).SecretOverride);
        Assert.Null(await _page.Secrets.GetAsync(editor.Id, SecretKind.Password, Ct));
    }

    [Fact]
    public async Task Without_authentication_a_leftover_typed_secret_is_not_sent()
    {
        var editor = NewEditor();
        editor.AuthKind = ApiAuthKind.Bearer;
        editor.Secret = "typed";
        editor.AuthKind = ApiAuthKind.None;

        await editor.TestCommand.ExecuteAsync(null);

        Assert.Null(Assert.Single(_page.Recorder.Options).SecretOverride);
    }

    [Fact]
    public async Task The_test_of_a_saved_source_uses_the_stored_secret_through_the_client()
    {
        var source = TestApis.Rest();
        await _page.Store.SaveAsync(source, Ct);
        await _page.Secrets.SetAsync(source.Id, SecretKind.Password, "stored", Ct);
        var (_, editor) = await _page.OpenAsync(source);

        await editor.TestCommand.ExecuteAsync(null);

        Assert.Equal(ConnectionTestState.Succeeded, editor.TestState);
        Assert.Equal(source.Id, _page.Client.Calls.Single().Source.Id);
        Assert.Null(Assert.Single(_page.Recorder.Options).SecretOverride); // the client reads the stored one
        Assert.DoesNotContain("stored", editor.TestMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Field_errors_stop_the_test()
    {
        var editor = NewEditor();
        editor.BaseUrl = "nope";

        await editor.TestCommand.ExecuteAsync(null);

        Assert.Equal(ConnectionTestState.Failed, editor.TestState);
        Assert.Equal("Base URL must be a full https:// address.", editor.TestMessage);
        Assert.Empty(_page.Client.Calls);
    }

    [Theory]
    [InlineData("en-US", "The API sources file cannot be used, so nothing can be changed here until it is fixed. api-sources.json: unexpected character at line 3.")]
    [InlineData("fi-FI", "Rajapintojen tiedostoa ei voi käyttää, joten tällä sivulla ei voi muuttaa mitään ennen kuin tiedosto on korjattu. api-sources.json: unexpected character at line 3.")]
    public async Task An_unusable_file_is_shown_and_disables_editing(string culture, string expected)
    {
        using var _ = UiCulture.Use(culture);
        var store = new FailingApiSourceStore { ListError = () => new LocalMcpException(ErrorCode.Internal, "api-sources.json: unexpected character at line 3.") };
        var vm = _page.Create(store);

        await vm.LoadAsync();

        Assert.Equal(expected, vm.FileProblem);
        Assert.False(vm.IsEditable);
        Assert.False(vm.AddCommand.CanExecute(null));
        Assert.False(vm.RemoveCommand.CanExecute(null));
        Assert.Empty(vm.Sources);
        Assert.Null(vm.Editor);
        Assert.Null(vm.ErrorMessage);

        // Once the file is fixed, a reload clears the problem.
        store.ListError = null;
        await vm.LoadAsync();
        Assert.Null(vm.FileProblem);
        Assert.True(vm.AddCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_save_that_finds_the_file_unusable_disables_the_page()
    {
        var store = new FailingApiSourceStore();
        var vm = _page.Create(store);
        await vm.LoadAsync();
        vm.AddCommand.Execute(null);
        var editor = vm.Editor!;
        Fill(editor, "x");
        store.SaveError = () => new LocalMcpException(ErrorCode.Internal, "api-sources.json cannot be read.");
        store.ListError = store.SaveError;

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal("INTERNAL: api-sources.json cannot be read.", editor.ErrorMessage);
        Assert.False(vm.IsEditable);
        Assert.EndsWith("api-sources.json cannot be read.", vm.FileProblem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_store_failure_other_than_the_file_is_a_message_on_the_list()
    {
        var store = new FailingApiSourceStore { ListError = () => new LocalMcpException(ErrorCode.Cancelled, "Stopped.") };
        var vm = _page.Create(store);

        await vm.LoadAsync();

        Assert.Equal("CANCELLED: Stopped.", vm.ErrorMessage);
        Assert.Null(vm.FileProblem);
        Assert.True(vm.IsEditable);
    }

    [Fact]
    public async Task A_stored_secret_that_cannot_be_read_counts_as_none()
    {
        var source = TestApis.Rest();
        await _page.Store.SaveAsync(source, Ct);
        var vm = new ApisViewModel(_page.Store, new UnreadableSecrets(), _page.Client, _page.Confirm);
        await vm.LoadAsync();

        vm.SelectedSource = vm.Sources.Single();
        await vm.EditorLoading;

        Assert.False(vm.Editor!.HasStoredSecret);
        Assert.Equal("The stored secret could not be read: Another user's secret.", vm.ErrorMessage);
    }

    [Fact]
    public void The_page_comes_right_after_profiles()
    {
        var features = LocalMcp.App.Composition.FeatureCatalog.Discover(typeof(ApisFeature).Assembly);
        var index = features.ToList().FindIndex(f => f is ApisFeature);

        Assert.IsType<ProfilesFeature>(features[index - 1]);
        Assert.Equal("APIs", features[index].Title);
        using var _ = UiCulture.Use("fi-FI");
        Assert.Equal("Rajapinnat", new ApisFeature().Title);
    }

    private ApiSourceEditorViewModel NewEditor()
    {
        var vm = _page.Create();
        vm.AddCommand.Execute(null);
        Fill(vm.Editor!, "new-api");
        return vm.Editor!;
    }

    private static void Fill(ApiSourceEditorViewModel editor, string name)
    {
        editor.Name = name;
        editor.BaseUrl = "https://api.example.com/v1";
        editor.AuthKind = ApiAuthKind.None;
    }

    private sealed class UnreadableSecrets : ISecretStore
    {
        public Task SetAsync(Guid profileId, SecretKind kind, string secret, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<string?> GetAsync(Guid profileId, SecretKind kind, CancellationToken cancellationToken = default) =>
            throw new LocalMcpException(ErrorCode.ConnectionFailed, "Another user's secret.");

        public Task RemoveAsync(Guid profileId, SecretKind kind, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RemoveAsync(Guid profileId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
