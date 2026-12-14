using LocalMcp.Core.Apis;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Profiles;

namespace LocalMcp.Core.Packages;

/// <summary>
/// Turns an API source into an <see cref="ApiTemplate"/> and back (PLAN 7i). What travels: the
/// name, description, kind, base URL, the authentication kind with the fields of that kind that
/// are not secret (header or parameter name, user name or client id, token URL, scope,
/// audience), allowed and read POST paths, the default headers when the user leaves them in,
/// allowed request headers, the OpenAPI URL, the ceilings and the rate. The secret, the id, the
/// write mode and the enabled state never do.
/// </summary>
/// <remarks>
/// A template from a package is untrusted: <see cref="Read"/> takes it apart field by field
/// and <see cref="Validate"/> runs the API store's own rules on it, plus caps on the free text,
/// so nothing a store would refuse ever reaches the preview.
/// </remarks>
internal static class ApiTemplates
{
    /// <summary>The longest description a template may carry (the store sets none; a package does).</summary>
    public const int MaxDescriptionLength = 16_000;

    /// <summary>The longest authentication field or OpenAPI URL.</summary>
    public const int MaxTextLength = 2048;

    /// <summary>The template of <paramref name="source"/>; its default headers only when <paramref name="includeHeaders"/>.</summary>
    public static ApiTemplate From(ApiSource source, bool includeHeaders)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new ApiTemplate(
            source.Name,
            source.Description ?? string.Empty,
            source.Kind,
            source.BaseUrl,
            AuthOf(source.Auth ?? new ApiAuth()),
            [.. source.AllowedPaths ?? []],
            [.. source.ReadPostPaths ?? []],
            includeHeaders && source.DefaultHeaders is { } headers
                ? new SortedDictionary<string, string>(headers.ToDictionary(h => h.Key, h => h.Value, StringComparer.Ordinal), StringComparer.Ordinal)
                : new SortedDictionary<string, string>(StringComparer.Ordinal),
            [.. source.AllowedRequestHeaders ?? []],
            string.IsNullOrWhiteSpace(source.OpenApiUrl) ? null : source.OpenApiUrl.Trim(),
            source.ResponseCeiling,
            source.LoadCeiling,
            source.RequestsPerMinute);
    }

    /// <summary>
    /// A new API source from a template, as an import creates it: a new id, turned off for
    /// agents, write mode never. Its secret is set by the user on the APIs page.
    /// </summary>
    public static ApiSource ToSource(ApiTemplate template, string name)
    {
        ArgumentNullException.ThrowIfNull(template);
        return new ApiSource
        {
            Id = Guid.NewGuid(),
            Name = name,
            Description = template.Description,
            Kind = template.Kind,
            BaseUrl = template.BaseUrl,
            Auth = template.Auth,
            AllowedPaths = template.AllowedPaths,
            ReadPostPaths = template.ReadPostPaths,
            DefaultHeaders = template.DefaultHeaders,
            AllowedRequestHeaders = template.AllowedRequestHeaders,
            OpenApiUrl = template.OpenApiUrl,
            WriteMode = WriteMode.Never,
            ResponseCeiling = template.ResponseCeiling,
            LoadCeiling = template.LoadCeiling,
            RequestsPerMinute = template.RequestsPerMinute,
            EnabledForAgents = false,
        };
    }

    /// <summary>
    /// The API store's rules (<see cref="ApiSourceValidator"/>) and the package's text caps.
    /// Throws <see cref="LocalMcpException"/> with <see cref="ErrorCode.Usage"/> and the reason.
    /// </summary>
    public static void Validate(ApiTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (template.Description.Length > MaxDescriptionLength || template.Description.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
        {
            throw CoreText.Error(ErrorCode.Usage, "Package.ApiDescriptionInvalid", MaxDescriptionLength);
        }

        var auth = template.Auth;
        foreach (var text in new[] { auth.Name, auth.UserName, auth.TokenUrl, auth.Scope, auth.Audience, template.OpenApiUrl })
        {
            if (text is { Length: > MaxTextLength })
            {
                throw CoreText.Error(ErrorCode.Usage, "Package.ApiTextTooLong", MaxTextLength);
            }
        }

        ApiSourceValidator.Validate(ToSource(template, template.Name));
    }

    /// <summary>The authentication of the kind, with only that kind's fields.</summary>
    public static ApiAuth AuthOf(ApiAuth auth)
    {
        ArgumentNullException.ThrowIfNull(auth);
        return auth.Kind switch
        {
            ApiAuthKind.ApiKeyHeader or ApiAuthKind.ApiKeyQuery => new ApiAuth { Kind = auth.Kind, Name = auth.Name },
            ApiAuthKind.Basic => new ApiAuth { Kind = auth.Kind, UserName = auth.UserName },
            ApiAuthKind.ClientCredentials => new ApiAuth { Kind = auth.Kind, UserName = auth.UserName, TokenUrl = auth.TokenUrl, Scope = auth.Scope, Audience = auth.Audience },
            _ => new ApiAuth { Kind = auth.Kind },
        };
    }

    public static ApiTemplateDto? ToDto(ApiTemplate template) => new()
    {
        Name = template.Name,
        Description = template.Description,
        Kind = template.Kind.ToString(),
        BaseUrl = template.BaseUrl,
        Auth = new ApiTemplateAuthDto
        {
            Kind = template.Auth.Kind.ToString(),
            Name = template.Auth.Name,
            UserName = template.Auth.UserName,
            TokenUrl = template.Auth.TokenUrl,
            Scope = template.Auth.Scope,
            Audience = template.Auth.Audience,
        },
        AllowedPaths = [.. template.AllowedPaths],
        ReadPostPaths = [.. template.ReadPostPaths],
        DefaultHeaders = template.DefaultHeaders.ToDictionary(h => h.Key, h => (string?)h.Value, StringComparer.Ordinal),
        AllowedRequestHeaders = [.. template.AllowedRequestHeaders],
        OpenApiUrl = template.OpenApiUrl,
        ResponseCeiling = new ApiTemplateLimitsDto { MaxBytes = template.ResponseCeiling.MaxBytes, TimeoutMs = Milliseconds(template.ResponseCeiling.Timeout) },
        LoadCeiling = new ApiTemplateLimitsDto { MaxRows = template.LoadCeiling.MaxRows, MaxBytes = template.LoadCeiling.MaxBytes, TimeoutMs = Milliseconds(template.LoadCeiling.Timeout) },
        RequestsPerMinute = template.RequestsPerMinute,
    };

    /// <summary>
    /// A template from <c>apis.json</c>, checked by <see cref="Validate"/>. Every failure is a
    /// package refusal naming the API and the reason.
    /// </summary>
    public static ApiTemplate Read(ApiTemplateDto? dto)
    {
        if (dto?.Name is not { } name || !ProfileValidator.IsValidName(name))
        {
            throw PackageReader.Refused(CoreText.Message("Package.ApiNoName"));
        }

        try
        {
            var kind = Parse<ApiKind>(dto.Kind) ?? throw CoreText.Error(ErrorCode.Usage, "ApiSource.UnknownKind");
            var authDto = dto.Auth ?? new ApiTemplateAuthDto { Kind = nameof(ApiAuthKind.None) };
            var authKind = Parse<ApiAuthKind>(authDto.Kind) ?? throw CoreText.Error(ErrorCode.Usage, "ApiSource.UnknownAuthKind");
            var auth = AuthOf(new ApiAuth
            {
                Kind = authKind,
                Name = authDto.Name,
                UserName = authDto.UserName,
                TokenUrl = authDto.TokenUrl,
                Scope = authDto.Scope,
                Audience = authDto.Audience,
            });

            var headers = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (header, value) in dto.DefaultHeaders ?? [])
            {
                headers[header] = value ?? throw CoreText.Error(ErrorCode.Usage, "ApiSource.BadHeaderValue", PackageReader.Shown(header), ApiHeaderRules.MaxValueLength);
            }

            var template = new ApiTemplate(
                name,
                dto.Description ?? string.Empty,
                kind,
                dto.BaseUrl ?? string.Empty,
                auth,
                NoNulls(dto.AllowedPaths, "ApiSource.BadPath"),
                NoNulls(dto.ReadPostPaths, "ApiSource.BadPath"),
                headers,
                NoNulls(dto.AllowedRequestHeaders, "ApiSource.BadHeaderName"),
                string.IsNullOrWhiteSpace(dto.OpenApiUrl) ? null : dto.OpenApiUrl.Trim(),
                dto.ResponseCeiling is { } r
                    ? new ApiLimits(r.MaxBytes ?? 0, Time(r.TimeoutMs))
                    : ApiLimits.Default,
                dto.LoadCeiling is { } l
                    ? new LoadLimits(l.MaxRows, l.MaxBytes ?? 0, Time(l.TimeoutMs))
                    : LoadLimits.Default,
                dto.RequestsPerMinute ?? 60);
            Validate(template);
            return template;
        }
        catch (LocalMcpException ex) when (ex.Code == ErrorCode.Usage)
        {
            throw PackageReader.Refused(CoreText.Message("Package.ApiInvalid", name, ex.Message), ex);
        }
    }

    private static long Milliseconds(TimeSpan time) => (long)Math.Ceiling(time.TotalMilliseconds);

    /// <summary>
    /// A time from whole milliseconds. Values beyond what any ceiling allows become one
    /// millisecond over it, so the validator refuses them with its own message instead of
    /// an overflow.
    /// </summary>
    private static TimeSpan Time(long? milliseconds)
    {
        var max = (long)ProfileValidator.MaxTimeout.TotalMilliseconds + 1;
        return TimeSpan.FromMilliseconds(Math.Clamp(milliseconds ?? 0, -1, max));
    }

    private static List<string> NoNulls(List<string?>? items, string error)
    {
        var result = new List<string>();
        foreach (var item in items ?? [])
        {
            result.Add(item ?? throw CoreText.Error(ErrorCode.Usage, error, string.Empty));
        }

        return result;
    }

    /// <summary>An enumeration value by name only: <see cref="Enum.TryParse{TEnum}(string?, bool, out TEnum)"/> also takes numbers.</summary>
    private static T? Parse<T>(string? value)
        where T : struct, Enum =>
        value is { Length: > 0 and <= 64 } && char.IsAsciiLetter(value[0]) && value.All(char.IsAsciiLetterOrDigit)
            && Enum.TryParse<T>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : null;
}
