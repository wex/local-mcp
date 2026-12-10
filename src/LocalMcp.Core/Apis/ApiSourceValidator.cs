using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Profiles;

namespace LocalMcp.Core.Apis;

/// <summary>
/// The rules <see cref="IApiSourceStore.SaveAsync"/> enforces (PLAN 7g). Every failure is a
/// <see cref="LocalMcpException"/> with <see cref="ErrorCode.Usage"/> and a message the UI shows
/// in its language (<see cref="CoreText"/>). Name uniqueness is the store's job.
/// </summary>
internal static class ApiSourceValidator
{
    public const int MaxPrefixes = 100;
    public const int MaxHeaders = 50;
    public const int MinRequestsPerMinute = 1;
    public const int MaxRequestsPerMinute = 6000;

    /// <summary>The largest response ceiling: what one response may put into the model's context.</summary>
    public const long MaxResponseBytes = 16L * 1024 * 1024;

    public static void Validate(ApiSource source)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (source.Id == Guid.Empty)
        {
            throw Usage("ApiSource.NoId");
        }

        if (!ProfileValidator.IsValidName(source.Name))
        {
            throw Usage("ApiSource.BadName", ProfileValidator.MaxNameLength);
        }

        if (!Enum.IsDefined(source.Kind))
        {
            throw Usage("ApiSource.UnknownKind");
        }

        if (!Enum.IsDefined(source.WriteMode))
        {
            throw Usage("ApiSource.UnknownWriteMode");
        }

        CheckBaseUrl(source.BaseUrl);
        var auth = source.Auth ?? throw Usage("ApiSource.UnknownAuthKind");
        CheckAuth(auth);
        CheckPrefixes(source.AllowedPaths);
        CheckPrefixes(source.ReadPostPaths);
        CheckDefaultHeaders(source.DefaultHeaders, auth);
        CheckAllowedRequestHeaders(source.AllowedRequestHeaders, auth);
        CheckOpenApiUrl(source.OpenApiUrl, source.BaseUrl);
        CheckLimits(source.ResponseCeiling, source.LoadCeiling);

        if (source.RequestsPerMinute is < MinRequestsPerMinute or > MaxRequestsPerMinute)
        {
            throw Usage("ApiSource.RateRange", MinRequestsPerMinute, MaxRequestsPerMinute);
        }
    }

    private static void CheckBaseUrl(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw Usage("ApiSource.BaseUrlEmpty");
        }

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || string.IsNullOrEmpty(uri.IdnHost))
        {
            throw Usage("ApiSource.BaseUrlNotAbsolute");
        }

        if (uri.UserInfo.Length > 0)
        {
            throw Usage("ApiSource.BaseUrlUserInfo");
        }

        if (uri.Query.Length > 0 || uri.Fragment.Length > 0 || baseUrl.Contains('?', StringComparison.Ordinal) || baseUrl.Contains('#', StringComparison.Ordinal))
        {
            throw Usage("ApiSource.BaseUrlQuery");
        }

        if (!ApiUrls.IsAllowedEndpoint(baseUrl, allowQuery: false, out _))
        {
            throw uri.Scheme == Uri.UriSchemeHttp ? Usage("ApiSource.BaseUrlNotHttps") : Usage("ApiSource.BaseUrlNotAbsolute");
        }

        // The base path itself must be one the guard can join to.
        if (ApiUrls.Canonicalize(uri.AbsolutePath, out _) is null)
        {
            throw Usage("ApiSource.BaseUrlNotAbsolute");
        }
    }

    private static void CheckAuth(ApiAuth auth)
    {
        if (!Enum.IsDefined(auth.Kind))
        {
            throw Usage("ApiSource.UnknownAuthKind");
        }

        foreach (var text in new[] { auth.Name, auth.UserName, auth.Scope, auth.Audience, auth.TokenUrl })
        {
            if (text is not null && text.Any(char.IsControl))
            {
                throw Usage("ApiSource.AuthTextInvalid");
            }
        }

        switch (auth.Kind)
        {
            case ApiAuthKind.ApiKeyHeader:
                if (string.IsNullOrWhiteSpace(auth.Name))
                {
                    throw Usage("ApiSource.AuthNameMissing");
                }

                if (!ApiHeaderRules.IsToken(auth.Name))
                {
                    throw Usage("ApiSource.BadHeaderName", ApiUrls.Shorten(auth.Name, 60));
                }

                // The key may go in Authorization (for schemes such as "Token <key>"); never in the others.
                if (ApiHeaderRules.IsForbidden(auth.Name) && !string.Equals(auth.Name, "Authorization", StringComparison.OrdinalIgnoreCase))
                {
                    throw Usage("ApiSource.AuthHeaderForbidden", auth.Name);
                }

                break;

            case ApiAuthKind.ApiKeyQuery:
                if (string.IsNullOrWhiteSpace(auth.Name))
                {
                    throw Usage("ApiSource.AuthNameMissing");
                }

                // Letters, digits and '-', '_', '.', '~', '[', ']': nothing that would need encoding or split the query.
                if (auth.Name.Length > 256 || !auth.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~' or '[' or ']'))
                {
                    throw Usage("ApiSource.AuthQueryNameInvalid", ApiUrls.Shorten(auth.Name, 60));
                }

                break;

            case ApiAuthKind.Basic:
                if (string.IsNullOrEmpty(auth.UserName))
                {
                    throw Usage("ApiSource.UserNameMissing");
                }

                if (auth.UserName.Contains(':', StringComparison.Ordinal))
                {
                    throw Usage("ApiSource.UserNameInvalid");
                }

                break;

            case ApiAuthKind.ClientCredentials:
                if (string.IsNullOrWhiteSpace(auth.UserName))
                {
                    throw Usage("ApiSource.ClientIdMissing");
                }

                if (!ApiUrls.IsAllowedEndpoint(auth.TokenUrl, allowQuery: true, out _))
                {
                    throw Usage("ApiSource.TokenUrlInvalid");
                }

                break;

            default:
                break;
        }
    }

    private static void CheckPrefixes(IReadOnlyList<string>? prefixes)
    {
        if (prefixes is null)
        {
            throw Usage("ApiSource.BadPath", string.Empty);
        }

        if (prefixes.Count > MaxPrefixes)
        {
            throw Usage("ApiSource.TooManyPaths", MaxPrefixes);
        }

        foreach (var prefix in prefixes)
        {
            if (ApiUrls.NormalizePrefix(prefix, out _) is null)
            {
                throw Usage("ApiSource.BadPath", ApiUrls.Shorten(prefix, 100));
            }
        }
    }

    private static void CheckDefaultHeaders(IReadOnlyDictionary<string, string>? headers, ApiAuth auth)
    {
        if (headers is null)
        {
            return;
        }

        if (headers.Count > MaxHeaders)
        {
            throw Usage("ApiSource.TooManyHeaders", MaxHeaders);
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers)
        {
            CheckHeaderName(name, auth);
            if (!seen.Add(name))
            {
                throw Usage("ApiSource.DuplicateHeader", name);
            }

            if (!ApiHeaderRules.IsValidValue(value))
            {
                throw Usage("ApiSource.BadHeaderValue", name, ApiHeaderRules.MaxValueLength);
            }
        }
    }

    private static void CheckAllowedRequestHeaders(IReadOnlyList<string>? names, ApiAuth auth)
    {
        if (names is null)
        {
            return;
        }

        if (names.Count > MaxHeaders)
        {
            throw Usage("ApiSource.TooManyHeaders", MaxHeaders);
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            CheckHeaderName(name, auth);
            if (!seen.Add(name))
            {
                throw Usage("ApiSource.DuplicateHeader", name);
            }
        }
    }

    private static void CheckHeaderName(string? name, ApiAuth auth)
    {
        if (!ApiHeaderRules.IsToken(name))
        {
            throw Usage("ApiSource.BadHeaderName", ApiUrls.Shorten(name, 60));
        }

        if (ApiHeaderRules.IsForbidden(name!)
            || (auth.Kind == ApiAuthKind.ApiKeyHeader && string.Equals(name, auth.Name, StringComparison.OrdinalIgnoreCase)))
        {
            throw Usage("ApiSource.ForbiddenHeader", name);
        }
    }

    private static void CheckOpenApiUrl(string? openApiUrl, string baseUrl)
    {
        if (string.IsNullOrEmpty(openApiUrl))
        {
            return;
        }

        if (Uri.TryCreate(openApiUrl, UriKind.Absolute, out var absolute) && (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps))
        {
            if (!ApiUrls.IsAllowedEndpoint(openApiUrl, allowQuery: true, out var uri)
                || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri)
                || !ApiUrls.SameOrigin(uri!, baseUri))
            {
                throw Usage("ApiSource.OpenApiUrlInvalid");
            }

            return;
        }

        if (!OpenApiRelative.TrySplit(openApiUrl, out _, out _))
        {
            throw Usage("ApiSource.OpenApiUrlInvalid");
        }
    }

    private static void CheckLimits(ApiLimits? response, LoadLimits? load)
    {
        if (response is null)
        {
            throw Usage("ApiSource.ResponseLimitsMissing");
        }

        if (response.MaxBytes is <= 0 or > MaxResponseBytes)
        {
            throw Usage("ApiSource.ResponseBytesRange", MaxResponseBytes);
        }

        if (response.Timeout <= TimeSpan.Zero || response.Timeout > ProfileValidator.MaxTimeout)
        {
            throw Usage("ApiSource.ResponseTimeoutRange");
        }

        if (load is null)
        {
            throw Usage("Profile.LoadLimitsMissing");
        }

        if (load.MaxRows is <= 0 || load.MaxBytes <= 0)
        {
            throw Usage("Profile.LoadLimitsPositive");
        }

        if (load.Timeout <= TimeSpan.Zero || load.Timeout > ProfileValidator.MaxTimeout)
        {
            throw Usage("Profile.LoadTimeoutRange");
        }
    }

    private static LocalMcpException Usage(string name, params object?[] args) => CoreText.Error(ErrorCode.Usage, name, args);
}

/// <summary>An OpenAPI URL given as a path under the base, with an optional query.</summary>
internal static class OpenApiRelative
{
    public static bool TrySplit(string text, out string path, out string query)
    {
        var question = text.IndexOf('?', StringComparison.Ordinal);
        path = question < 0 ? text : text[..question];
        query = question < 0 ? string.Empty : text[(question + 1)..];
        return ApiUrls.Canonicalize(path, out _) is not null
            && !query.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '#')
            && query.Length <= ApiUrls.MaxQueryLength;
    }
}
