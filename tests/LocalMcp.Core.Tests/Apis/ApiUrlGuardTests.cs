using LocalMcp.Core.Apis;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Tests.Apis;

/// <summary>The URL guard (PLAN 7g, "Only the configured place").</summary>
public sealed class ApiUrlGuardTests
{
    private static string Display(ApiSource source, string path, params (string Key, string Value)[] query)
    {
        using var kit = new ApiKit();
        return kit.Client.DisplayUrl(source, new ApiRequest("GET", path) { Query = query.Select(q => new KeyValuePair<string, string>(q.Key, q.Value)).ToList() });
    }

    [Theory]
    [InlineData("customers", "https://api.example.com/v1/customers")]
    [InlineData("/customers", "https://api.example.com/v1/customers")]
    [InlineData("customers/42/", "https://api.example.com/v1/customers/42/")]
    [InlineData("", "https://api.example.com/v1")]
    [InlineData("/", "https://api.example.com/v1/")]
    [InlineData("search/foo bar", "https://api.example.com/v1/search/foo%20bar")]
    [InlineData("names/äiti", "https://api.example.com/v1/names/%C3%A4iti")]
    [InlineData("items/%7euser", "https://api.example.com/v1/items/~user")]
    [InlineData("items/a%3ab", "https://api.example.com/v1/items/a%3Ab")]
    [InlineData("v1/items:batchGet", "https://api.example.com/v1/v1/items:batchGet")]
    [InlineData("files/report.final.json", "https://api.example.com/v1/files/report.final.json")]
    public void Paths_are_joined_to_the_base_and_normalised(string path, string expected)
    {
        Assert.Equal(expected, Display(ApiKit.Rest(), path));
    }

    [Fact]
    public void A_base_with_a_trailing_slash_joins_the_same_way()
    {
        Assert.Equal("https://api.example.com/v1/customers", Display(ApiKit.Rest("https://api.example.com/v1/"), "customers"));
        Assert.Equal("https://api.example.com/customers", Display(ApiKit.Rest("https://api.example.com"), "customers"));
    }

    [Fact]
    public void Query_parameters_are_encoded()
    {
        var url = Display(ApiKit.Rest(), "search", ("q", "a&b=c d/ä"), ("tag", "x+y"), ("empty", string.Empty));
        Assert.Equal("https://api.example.com/v1/search?q=a%26b%3Dc%20d%2F%C3%A4&tag=x%2By&empty=", url);
    }

    [Theory]
    [InlineData("../admin")]
    [InlineData("customers/../../admin")]
    [InlineData("./customers")]
    [InlineData("customers/.")]
    [InlineData("customers/%2e%2e/admin")]
    [InlineData("customers/%2E%2E")]
    [InlineData("customers/.%2e/admin")]
    [InlineData("customers%2F..%2Fadmin")]
    [InlineData("customers%2fadmin")]
    [InlineData("customers%5C..%5Cadmin")]
    [InlineData("customers\\..\\admin")]
    [InlineData("customers/%252F")]
    [InlineData("customers/%C0%AF")]
    [InlineData("customers/%E0%80%AE")]
    [InlineData("customers/%zz")]
    [InlineData("customers/%2")]
    [InlineData("customers/%00")]
    [InlineData("customers//orders")]
    [InlineData("customers?x=1")]
    [InlineData("customers#top")]
    [InlineData("https://evil.example/steal")]
    [InlineData("//evil.example/steal")]
    [InlineData("http://api.example.com/v1/customers")]
    [InlineData("proxy/https://evil.example")]
    [InlineData("customers\r\nHost: evil")]
    [InlineData("customers\u0000")]
    public void Paths_that_could_leave_the_base_are_refused(string path)
    {
        var e = Expect.Fails(() => Display(ApiKit.Rest(), path), ErrorCode.Usage);
        Assert.Contains("cannot be used", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("customers", true)]
    [InlineData("customers/42", true)]
    [InlineData("/customers/42/orders", true)]
    [InlineData("orders", true)]
    [InlineData("customersecrets", false)]
    [InlineData("Customers", false)]
    [InlineData("admin", false)]
    [InlineData("", false)]
    [InlineData("custom%65rs", true)]
    public void Allowed_paths_match_on_segment_boundaries(string path, bool allowed)
    {
        var source = ApiKit.Rest(configure: s => s with { AllowedPaths = ["/customers", "orders/"] });
        if (allowed)
        {
            Assert.StartsWith("https://api.example.com/v1/", Display(source, path), StringComparison.Ordinal);
        }
        else
        {
            var e = Expect.Fails(() => Display(source, path), ErrorCode.Usage);
            Assert.Contains("is not under the paths", e.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_api_key_query_parameter_is_redacted_in_the_display_url_and_cannot_be_given()
    {
        var source = ApiKit.Rest(configure: s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.ApiKeyQuery, Name = "api_key" } });
        Assert.Equal("https://api.example.com/v1/items?page=2&api_key=[redacted]", Display(source, "items", ("page", "2")));
        Assert.Equal("https://api.example.com/v1/items?api_key=[redacted]", Display(source, "items"));

        var e = Expect.Fails(() => Display(source, "items", ("API_KEY", "mine")), ErrorCode.Usage);
        Assert.Contains("carries the API key", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_query_parameter_needs_a_name()
    {
        Expect.Fails(() => Display(ApiKit.Rest(), "items", (string.Empty, "x")), ErrorCode.Usage);
    }

    [Fact]
    public async Task A_refused_path_never_reaches_the_network()
    {
        using var kit = new ApiKit();
        await Expect.FailsAsync(() => kit.GetAsync(ApiKit.Rest(), "../admin"), ErrorCode.Usage);
        await Expect.FailsAsync(() => kit.GetAsync(ApiKit.Rest(), "https://evil.example/"), ErrorCode.Usage);
        Assert.Empty(kit.Handler.Seen);
    }

    [Fact]
    public async Task The_request_goes_exactly_to_the_joined_url()
    {
        using var kit = new ApiKit();
        await kit.GetAsync(ApiKit.Rest(), "search/a b", query: [new("q", "x y")]);
        Assert.Equal("https://api.example.com/v1/search/a%20b?q=x%20y", kit.Handler.Seen.Single().Uri.AbsoluteUri);
    }

    [Theory]
    [InlineData("http://localhost:8080/api", true)]
    [InlineData("http://127.0.0.1:8080/api", true)]
    [InlineData("http://127.200.3.4/api", true)]
    [InlineData("http://[::1]:8080/api", true)]
    [InlineData("https://intranet.local/api", true)]
    [InlineData("https://10.0.0.5/api", true)]
    [InlineData("http://intranet.local/api", false)]
    [InlineData("http://10.0.0.5/api", false)]
    [InlineData("http://128.0.0.1/api", false)]
    [InlineData("ftp://api.example.com/", false)]
    [InlineData("https://user:pw@api.example.com/", false)]
    [InlineData("https://api.example.com/?key=1", false)]
    [InlineData("https://api.example.com/#x", false)]
    [InlineData("/v1", false)]
    public void Base_urls_are_https_or_http_to_loopback(string url, bool valid)
    {
        Assert.Equal(valid, ApiUrls.IsAllowedEndpoint(url, allowQuery: false, out _));
    }

    [Fact]
    public void Link_and_redirect_targets_stay_on_the_origin_and_under_the_base()
    {
        var source = ApiKit.Rest(configure: s => s with { AllowedPaths = ["/customers"] });
        var current = new Uri("https://api.example.com/v1/customers?page=1");

        Assert.Equal("https://api.example.com/v1/customers?page=2", ApiUrls.FromApi(source, current, "?page=2", true)!.Text);
        Assert.Equal("https://api.example.com/v1/customers/7", ApiUrls.FromApi(source, current, "/v1/customers/7", true)!.Text);
        Assert.Equal("https://api.example.com/v1/customers/7", ApiUrls.FromApi(source, current, "customers/7", true)!.Text);

        Assert.Null(ApiUrls.FromApi(source, current, "https://evil.example/v1/customers", true));
        Assert.Null(ApiUrls.FromApi(source, current, "//evil.example/v1/customers", true));
        Assert.Null(ApiUrls.FromApi(source, current, "http://api.example.com/v1/customers", true));
        Assert.Null(ApiUrls.FromApi(source, current, "https://api.example.com:8443/v1/customers", true));
        Assert.Null(ApiUrls.FromApi(source, current, "https://user@api.example.com/v1/customers", true));
        Assert.Null(ApiUrls.FromApi(source, current, "/v2/customers", true));
        Assert.Null(ApiUrls.FromApi(source, current, "/v1/admin", true));
        Assert.Null(ApiUrls.FromApi(source, current, "/v1/customers/../admin", true));
        Assert.Null(ApiUrls.FromApi(source, current, "/v1/customers%2F..%2Fadmin", true));
        Assert.NotNull(ApiUrls.FromApi(source, current, "/v1/admin", false));
    }

    [Fact]
    public void A_link_drops_an_echoed_api_key()
    {
        var source = ApiKit.Rest(configure: s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.ApiKeyQuery, Name = "key" } });
        var target = ApiUrls.FromApi(source, new Uri("https://api.example.com/v1/items"), "/v1/items?page=2&key=SECRET-VALUE&x=1", true)!;
        Assert.Equal("page=2&x=1", target.Query);
        Assert.DoesNotContain("SECRET", ApiUrls.Display(source, target), StringComparison.Ordinal);
    }

    [Fact]
    public void Query_strings_parse_back_to_pairs()
    {
        var pairs = ApiUrls.ParseQuery("a=1&b=x%20y&c=p+q&flag&=v");
        KeyValuePair<string, string>[] expected = [new("a", "1"), new("b", "x y"), new("c", "p q"), new("flag", string.Empty), new(string.Empty, "v")];
        Assert.Equal(expected, pairs);
    }
}
