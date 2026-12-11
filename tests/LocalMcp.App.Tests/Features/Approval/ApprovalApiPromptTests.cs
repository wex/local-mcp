using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LocalMcp.App.Features.Approval;
using LocalMcp.App.Tests.Features.Clients;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.App.Tests.Features.Approval;

/// <summary>The approval prompt for writes to API sources (PLAN 7g): HTTP requests and GraphQL mutations.</summary>
public sealed class ApprovalApiPromptTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private const string OrderUrl = "POST https://api.example.com/v1/orders?key=[redacted]";

    private const string Mutation = "mutation AddNote($text: String!) { addNote(text: $text) { id } }";

    private static ApprovalRequest Http(string body = """{"customer":42,"note":"Hyvää päivää","lines":[{"sku":"A-1","qty":2}]}""", ClientOrigin origin = ClientOrigin.Pipe, TimeSpan? left = null, bool runsOnRetry = false) =>
        new("claude-code", "s1", "api_request", "crm-api", OrderUrl, body, origin, left is { } l ? Now + l : null, runsOnRetry, ApprovalKind.Http);

    private static ApprovalRequest GraphQl(string variables = """{"text":"Call back"}""", ClientOrigin origin = ClientOrigin.Pipe, TimeSpan? left = null, bool runsOnRetry = false) =>
        new("claude-code", "s1", "graphql", "gql", Mutation, variables, origin, left is { } l ? Now + l : null, runsOnRetry, ApprovalKind.GraphQl);

    private static ApprovalPromptViewModel Prompt(ApprovalRequest request) => new(request, Now, new FakeTimeProvider(Now));

    [Fact]
    public void An_http_write_shows_the_api_the_method_and_url_and_the_body_as_indented_json()
    {
        using var prompt = Prompt(Http());

        Assert.True(prompt.IsApi);
        Assert.Equal("Allow a write to the API 'crm-api'?", prompt.Title);
        Assert.Equal("API", prompt.ProfileLabel);
        Assert.Equal("crm-api", prompt.Profile);
        Assert.Equal("api_request", prompt.Tool);
        Assert.Equal(OrderUrl, prompt.Statement);
        Assert.Equal("Request (method and URL)", prompt.StatementLabel);
        Assert.Equal("Body", prompt.ParametersLabel);
        Assert.Equal("An agent wants to send a request that changes data. The request is sent only if you allow it.", prompt.Intro);
        Assert.Equal("local-mcp: approve a write", prompt.WindowTitle);

        // Indented, with readable letters (not ä escapes).
        Assert.True(prompt.HasParameters);
        Assert.Equal(
            """
            {
              "customer": 42,
              "note": "Hyvää päivää",
              "lines": [
                {
                  "sku": "A-1",
                  "qty": 2
                }
              ]
            }
            """.ReplaceLineEndings("\n"),
            prompt.Parameters.ReplaceLineEndings("\n"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("")]
    public void An_http_write_without_a_body_says_so(string body)
    {
        using var prompt = Prompt(Http(body));

        Assert.False(prompt.HasParameters);
        Assert.Equal(string.Empty, prompt.Parameters);
        Assert.Equal("(no body)", prompt.NoParametersText);
    }

    [Fact]
    public void Form_fields_and_text_bodies_are_shown_as_they_are_sent()
    {
        using var form = Prompt(Http("""{"name":"Ada","city":"Turku"}"""));
        Assert.Contains("\"city\": \"Turku\"", form.Parameters, StringComparison.Ordinal);

        using var empty = Prompt(Http("{}"));
        Assert.True(empty.HasParameters);
        Assert.Equal("{}", empty.Parameters);

        using var broken = Prompt(Http("not json"));
        Assert.Equal("not json", broken.Parameters);
    }

    [Fact]
    public void A_graphql_mutation_shows_the_document_and_the_variables_and_says_it_changes_data()
    {
        using var prompt = Prompt(GraphQl());

        Assert.True(prompt.IsApi);
        Assert.Equal("Allow a GraphQL mutation to the API 'gql'?", prompt.Title);
        Assert.Equal("API", prompt.ProfileLabel);
        Assert.Equal(Mutation, prompt.Statement);
        Assert.Equal("Mutation", prompt.StatementLabel);
        Assert.Equal("Variables", prompt.ParametersLabel);
        Assert.Contains("GraphQL mutation, which changes data", prompt.Intro, StringComparison.Ordinal);
        Assert.Equal(
            """
            {
              "text": "Call back"
            }
            """.ReplaceLineEndings("\n"),
            prompt.Parameters.ReplaceLineEndings("\n"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("")]
    public void A_graphql_mutation_without_variables_says_so(string variables)
    {
        using var prompt = Prompt(GraphQl(variables));

        Assert.False(prompt.HasParameters);
        Assert.Equal("(no variables)", prompt.NoParametersText);
    }

    [Fact]
    public void Remote_api_writes_are_marked_count_down_and_say_the_identical_request_goes_through_on_retry()
    {
        using var http = Prompt(Http(origin: ClientOrigin.Remote, left: TimeSpan.FromMinutes(10), runsOnRetry: true));

        Assert.True(http.IsRemote);
        Assert.Equal("Allow a remote client to write to the API 'crm-api'?", http.Title);
        Assert.Equal("local-mcp: approve a write from a remote client", http.WindowTitle);
        Assert.StartsWith("Remote client", http.OriginText, StringComparison.Ordinal);
        Assert.Equal("Time left: 10:00", http.TimeLeft);
        Assert.True(http.RunsOnRetry);
        Assert.Contains("send exactly the same request again", http.RetryText, StringComparison.Ordinal);
        Assert.Contains("before the time runs out", http.TimeoutNote, StringComparison.Ordinal);
        Assert.Equal("claude-code wants to change data through the API 'crm-api'. Open the approval prompt to allow or deny it.", http.NotificationText);

        using var graphQl = Prompt(GraphQl(origin: ClientOrigin.Remote, left: TimeSpan.FromSeconds(20)));
        Assert.Equal("Allow a remote client's GraphQL mutation to the API 'gql'?", graphQl.Title);
        Assert.Equal("Time left: 0:20", graphQl.TimeLeft);
        Assert.Contains("script waits only this long", graphQl.TimeoutNote, StringComparison.Ordinal);
    }

    [Fact]
    public void The_sql_prompt_is_unchanged()
    {
        using var prompt = Prompt(new ApprovalRequest("code", "s1", "db_exec", "shop", "DELETE FROM t WHERE id = ?", "[1]", ClientOrigin.Remote, Now + TimeSpan.FromMinutes(1), RunsOnRetry: true));

        Assert.False(prompt.IsApi);
        Assert.Equal(ApprovalKind.Sql, prompt.Kind);
        Assert.Equal("Allow a remote client to write to 'shop'?", prompt.Title);
        Assert.Equal("Profile", prompt.ProfileLabel);
        Assert.Equal("An agent wants to change data. The statement runs only if you allow it.", prompt.Intro);
        Assert.Equal(string.Empty, prompt.StatementLabel);
        Assert.Equal("Parameters", prompt.ParametersLabel);
        Assert.Equal("(none)", prompt.NoParametersText);
        Assert.Equal(ApprovalPromptViewModel.RetryNote, prompt.RetryText);
        Assert.Equal("code wants to change data in 'shop'. Open the approval prompt to allow or deny it.", prompt.NotificationText);

        // Parameters: an empty array is none; JSON null stays as it was shown before.
        using var none = Prompt(new ApprovalRequest("code", "s1", "db_exec", "shop", "DELETE FROM t", "[]"));
        Assert.False(none.HasParameters);
        using var jsonNull = Prompt(new ApprovalRequest("code", "s1", "db_exec", "shop", "DELETE FROM t", "null"));
        Assert.Equal("null", jsonNull.Parameters);
    }

    [Fact]
    public void Api_prompts_are_in_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");
        using var http = Prompt(Http("null", ClientOrigin.Remote, TimeSpan.FromMinutes(2), runsOnRetry: true));
        using var graphQl = Prompt(GraphQl());

        Assert.Equal("Hyväksytäänkö etäasiakkaan kirjoitus rajapintaan ”crm-api”?", http.Title);
        Assert.Equal("Rajapinta", http.ProfileLabel);
        Assert.Equal("Pyyntö (metodi ja osoite)", http.StatementLabel);
        Assert.Equal("Sisältö", http.ParametersLabel);
        Assert.Equal("(ei sisältöä)", http.NoParametersText);
        Assert.StartsWith("Agentti haluaa lähettää pyynnön", http.Intro, StringComparison.Ordinal);
        Assert.StartsWith("Agentille kerrotaan, että sen pitää lähettää täsmälleen sama pyyntö", http.RetryText, StringComparison.Ordinal);
        Assert.Equal("Aikaa jäljellä: 2:00", http.TimeLeft);
        Assert.Contains("rajapinnan ”crm-api” kautta", http.NotificationText, StringComparison.Ordinal);

        Assert.Equal("Hyväksytäänkö GraphQL-mutaatio rajapintaan ”gql”?", graphQl.Title);
        Assert.Equal("Mutaatio", graphQl.StatementLabel);
        Assert.Equal("Muuttujat", graphQl.ParametersLabel);
        Assert.Contains("GraphQL-mutaation, joka muuttaa tietoja", graphQl.Intro, StringComparison.Ordinal);

        // The request itself is not translated.
        Assert.Equal(OrderUrl, http.Statement);
        Assert.Equal(Mutation, graphQl.Statement);
    }

    [Theory]
    [InlineData("en-US", "Allow a remote client to write to the API 'crm-api'?", "Request (method and URL)", "Body")]
    [InlineData("fi-FI", "Hyväksytäänkö etäasiakkaan kirjoitus rajapintaan ”crm-api”?", "Pyyntö (metodi ja osoite)", "Sisältö")]
    public void The_http_prompt_renders_the_request_and_the_body(string culture, string title, string requestLabel, string bodyLabel)
    {
        ShellTestSupport.RunOnSta(() =>
        {
            PageRendering.UseCulture(culture);
            using var prompt = Prompt(Http(origin: ClientOrigin.Remote, left: TimeSpan.FromMinutes(10), runsOnRetry: true));
            var (page, texts, boxes) = Render(prompt);

            Assert.DoesNotContain(texts, t => t.Contains("[[", StringComparison.Ordinal));
            Assert.Contains(title, texts);
            Assert.Contains(requestLabel, texts);
            Assert.Contains(bodyLabel, texts);
            Assert.Contains("crm-api", texts);
            Assert.Contains(prompt.RetryText, texts);
            Assert.Contains(OrderUrl, boxes);
            Assert.Contains(boxes, b => b.Contains("\"note\": \"Hyvää päivää\"", StringComparison.Ordinal));
            Assert.Empty(PageRendering.Clipped(page));
            PageRendering.Screenshot(page, $"approval-http-{culture}");
        });
    }

    [Theory]
    [InlineData("en-US", "Allow a GraphQL mutation to the API 'gql'?", "(no variables)")]
    [InlineData("fi-FI", "Hyväksytäänkö GraphQL-mutaatio rajapintaan ”gql”?", "(ei muuttujia)")]
    public void The_graphql_prompt_renders_the_document_and_says_there_are_no_variables(string culture, string title, string noVariables)
    {
        ShellTestSupport.RunOnSta(() =>
        {
            PageRendering.UseCulture(culture);
            using var prompt = Prompt(GraphQl("{}"));
            var (page, texts, boxes) = Render(prompt);

            Assert.Contains(title, texts);
            Assert.Contains(noVariables, texts);
            Assert.Contains(Mutation, boxes);
            Assert.Empty(PageRendering.Clipped(page));
            PageRendering.Screenshot(page, $"approval-graphql-{culture}");
        });
    }

    [Fact]
    public void The_sql_prompt_renders_without_a_request_heading()
    {
        ShellTestSupport.RunOnSta(() =>
        {
            PageRendering.UseCulture("en-US");
            using var prompt = Prompt(new ApprovalRequest("code", "s1", "db_exec", "shop", "DELETE FROM t WHERE id = ?", "[1]"));
            var (_, texts, boxes) = Render(prompt);

            Assert.Contains("Allow a write to 'shop'?", texts);
            Assert.Contains("Profile", texts);
            Assert.Contains("Parameters", texts);
            Assert.DoesNotContain("Request (method and URL)", texts);
            Assert.Contains("DELETE FROM t WHERE id = ?", boxes);
        });
    }

    /// <summary>The window's content laid out at the window's size, its visible texts and its text boxes' text.</summary>
    private static (FrameworkElement Page, List<string> Texts, List<string> Boxes) Render(ApprovalPromptViewModel prompt)
    {
        var window = new ApprovalWindow(prompt);
        var content = (FrameworkElement)window.Content;
        window.Content = null;
        content.DataContext = prompt;

        // The window's client area, about the size less its frame and title bar.
        var page = PageRendering.Layout(new Border { Width = window.Width - 32, Height = window.Height - 40, Child = content }, window.Width);
        if (prompt.IsApi)
        {
            // The request and its body keep room to be read: two lines at least, more for the body.
            var boxes = TextBoxes(page).ToList();
            Assert.Equal(2, boxes.Count);
            Assert.All(boxes, b => Assert.True(b.ActualHeight >= 36, $"A text box is {b.ActualHeight:0} px high."));
            if (prompt.Kind == ApprovalKind.Http)
            {
                Assert.True(boxes[1].ActualHeight >= 80, $"The body box is {boxes[1].ActualHeight:0} px high.");
            }
        }

        return (page, PageRendering.Texts(page).ToList(), TextBoxes(page).Select(b => b.Text).ToList());
    }

    /// <summary>The visible text boxes (the Python prompt's source listing is collapsed in the others).</summary>
    internal static IEnumerable<TextBox> TextBoxes(DependencyObject root)
    {
        if (root is UIElement element && element.Visibility != Visibility.Visible)
        {
            yield break;
        }

        if (root is TextBox box)
        {
            yield return box;
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            foreach (var child in TextBoxes(VisualTreeHelper.GetChild(root, i)))
            {
                yield return child;
            }
        }
    }
}
