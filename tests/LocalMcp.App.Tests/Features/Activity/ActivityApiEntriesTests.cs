using LocalMcp.App.Features.Activity;
using LocalMcp.App.Localization;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.App.Tests.Features.Activity;

/// <summary>API calls on the Activity page (PLAN 7g): the HTTP status, the request and its body, and the API as the entry's source.</summary>
public sealed class ActivityApiEntriesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private readonly RecordingActivityLog _log = new();
    private readonly FakeTimeProvider _time = new(Now);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ActivityEntry Entry(
        string tool,
        string? profile = "crm-api",
        string? statement = null,
        string? parameters = null,
        string? arguments = null,
        int? status = null,
        int minutesAgo = 1,
        ErrorCode? error = null) => new()
        {
            Timestamp = Now - TimeSpan.FromMinutes(minutesAgo),
            Client = "claude-code",
            SessionId = "s1",
            Origin = ClientOrigin.Pipe,
            Tool = tool,
            Profile = profile,
            Statement = statement,
            ParametersJson = parameters,
            ArgumentsJson = arguments,
            HttpStatus = status,
            Error = error,
            ElapsedMs = 12,
        };

    [Fact]
    public void An_api_request_shows_its_status_request_and_body()
    {
        var row = new ActivityRow(Entry("api_request", statement: "POST https://api.example.com/v1/orders", parameters: """{"customer":42,"note":"Hyvää päivää"}""", status: 201));

        Assert.True(row.IsApi);
        Assert.False(row.IsGraphQl);
        Assert.Equal("201", row.HttpStatus);
        Assert.True(row.HasHttpStatus);
        Assert.Equal("(HTTP 201)", row.HttpStatusText);
        Assert.Equal("crm-api", row.Profile);
        Assert.Equal("OK", row.Outcome);
        Assert.Equal("POST https://api.example.com/v1/orders", row.Statement);
        Assert.Equal("POST https://api.example.com/v1/orders", row.StatementPreview);
        Assert.Equal("Request", row.StatementLabel);
        Assert.Equal("Body", row.ParametersLabel);
        Assert.Contains("\"note\": \"Hyvää päivää\"", row.Parameters, StringComparison.Ordinal);
    }

    [Fact]
    public void A_non_2xx_answer_is_an_ok_call_with_its_status()
    {
        var row = new ActivityRow(Entry("api_get", statement: "GET https://api.example.com/v1/customers/7", status: 404));

        Assert.Equal("OK", row.Outcome);
        Assert.False(row.IsFailure);
        Assert.Equal("404", row.HttpStatus);
        Assert.Equal("(HTTP 404)", row.HttpStatusText);
    }

    [Fact]
    public void A_graphql_call_shows_its_document_and_variables()
    {
        var row = new ActivityRow(Entry("graphql", profile: "gql", statement: "mutation { addNote(text: \"x\") { id } }", parameters: """{"id":1}""", status: 200));

        Assert.True(row.IsApi);
        Assert.True(row.IsGraphQl);
        Assert.Equal("GraphQL query or mutation", row.StatementLabel);
        Assert.Equal("Variables", row.ParametersLabel);
        Assert.Equal("200", row.HttpStatus);
    }

    [Theory]
    [InlineData("api_get")]
    [InlineData("api_request")]
    [InlineData("graphql")]
    [InlineData("api_describe")]
    [InlineData("list_apis")]
    [InlineData("run_js/api_get")]
    [InlineData("run_js/api_request")]
    [InlineData("run_js/graphql")]
    [InlineData("run_saved_script/api.graphql")]
    public void Api_tools_and_scripts_api_calls_are_api_entries_even_without_a_status(string tool)
    {
        var row = new ActivityRow(Entry(tool, error: ErrorCode.UnknownApi));

        Assert.True(row.IsApi);
        Assert.Equal(string.Empty, row.HttpStatus);
        Assert.Equal(string.Empty, row.HttpStatusText);
        Assert.Equal(ErrorCode.UnknownApi.ToWire(), row.Outcome);
    }

    [Fact]
    public void A_workspace_load_from_an_api_is_an_api_entry_and_one_from_a_profile_is_not()
    {
        var fromApi = new ActivityRow(Entry("workspace_load", statement: "GET https://api.example.com/v1/orders", arguments: """{"api":"crm-api","table":"orders","paginate":"link"}""", status: 200));
        var fromProfile = new ActivityRow(Entry("workspace_load", profile: "shop", statement: "SELECT * FROM orders", arguments: """{"table":"orders"}"""));

        Assert.True(fromApi.IsApi);
        Assert.Equal("Request", fromApi.StatementLabel);
        Assert.False(fromProfile.IsApi);
        Assert.Equal("Statement", fromProfile.StatementLabel);
        Assert.Equal("Parameters", fromProfile.ParametersLabel);
    }

    [Theory]
    [InlineData("db_query")]
    [InlineData("db_exec")]
    [InlineData("run_js/query")]
    [InlineData("run_js")]
    [InlineData("list_profiles")]
    public void Old_and_database_entries_look_as_before(string tool)
    {
        var row = new ActivityRow(Entry(tool, profile: "shop", statement: "SELECT 1", parameters: "[1]"));

        Assert.False(row.IsApi);
        Assert.False(row.HasHttpStatus);
        Assert.Equal(string.Empty, row.HttpStatus);
        Assert.Equal(string.Empty, row.HttpStatusText);
        Assert.Equal("Statement", row.StatementLabel);
        Assert.Equal("Parameters", row.ParametersLabel);
        Assert.Equal("OK", row.Outcome);
    }

    [Fact]
    public async Task Api_entries_are_listed_and_the_profile_filter_matches_the_api()
    {
        await _log.AppendAsync(Entry("db_query", profile: "shop", statement: "SELECT 1", minutesAgo: 3), Ct);
        await _log.AppendAsync(Entry("api_get", statement: "GET https://api.example.com/v1/customers", status: 200, minutesAgo: 2), Ct);
        await _log.AppendAsync(Entry("graphql", profile: "gql", statement: "{ me { id } }", status: 200, minutesAgo: 1), Ct);
        using var vm = new ActivityViewModel(_log, _time);

        await vm.LoadAsync();

        Assert.Equal(["graphql", "api_get", "db_query"], vm.Entries.Select(r => r.Tool));
        Assert.Equal(["200", "200", string.Empty], vm.Entries.Select(r => r.HttpStatus));
        Assert.Equal(["crm-api", "gql", "shop"], vm.ProfileOptions);

        vm.ProfileFilter = "CRM-API";
        await vm.RefreshAsync();

        Assert.Equal("CRM-API", vm.CurrentFilter.Profile);
        Assert.True(ActivityViewModel.Matches(vm.CurrentFilter, vm.Entries.Single().Entry));
        Assert.Equal("api_get", Assert.Single(vm.Entries).Tool);

        // A live API entry passes the same filter; another source's does not.
        await _log.AppendAsync(Entry("api_request", statement: "POST https://api.example.com/v1/orders", status: 201, minutesAgo: 0), Ct);
        await _log.AppendAsync(Entry("api_request", profile: "billing-api", statement: "POST https://billing.example.com/x", status: 500, minutesAgo: 0), Ct);

        Assert.Equal(["api_request", "api_get"], vm.Entries.Select(r => r.Tool));
        Assert.Equal("201", vm.Entries[0].HttpStatus);
    }

    [Fact]
    public void The_labels_are_in_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");

        Assert.Equal("Profiili tai rajapinta", T.Get("Activity.Profile"));
        Assert.Equal("HTTP", T.Get("Activity.HttpStatus"));

        var request = new ActivityRow(Entry("api_request", statement: "PUT https://api.example.com/v1/a", parameters: "{}", status: 204));
        Assert.Equal("Pyyntö", request.StatementLabel);
        Assert.Equal("Sisältö", request.ParametersLabel);
        Assert.Equal("(HTTP 204)", request.HttpStatusText);

        var graphQl = new ActivityRow(Entry("graphql", statement: "{ me { id } }"));
        Assert.Equal("GraphQL-kysely tai -mutaatio", graphQl.StatementLabel);
        Assert.Equal("Muuttujat", graphQl.ParametersLabel);

        var sql = new ActivityRow(Entry("db_query", profile: "shop", statement: "SELECT 1"));
        Assert.Equal("Lause", sql.StatementLabel);
        Assert.Equal("Parametrit", sql.ParametersLabel);
    }
}
