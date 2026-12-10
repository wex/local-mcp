using System.Text;
using System.Text.Encodings.Web;
using LocalMcp.Core.Localization;
using Microsoft.AspNetCore.Http;

namespace LocalMcp.Server.Transport.Remote.OAuth;

/// <summary>
/// The few HTML pages the authorization endpoint shows: plain, scriptless, every value HTML-encoded,
/// not cacheable, not frameable, no referrer. The user reads them, so they are in the UI language
/// (<see cref="CoreText.ForUser(string?)"/>); the English strings go to the app log.
/// </summary>
internal static class OAuthPages
{
    /// <summary>Applied to every page and JSON response of the authorization server.</summary>
    public static void NoStore(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers.Pragma = "no-cache";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
    }

    /// <summary>Writes a page with <paramref name="status"/>. <paramref name="paragraphs"/> are plain text (encoded here).</summary>
    /// <param name="context">The request.</param>
    /// <param name="status">HTTP status.</param>
    /// <param name="title">Heading (plain text; a <see cref="CoreText.Message"/> shows in the UI language).</param>
    /// <param name="paragraphs">Body paragraphs (plain text, like <paramref name="title"/>).</param>
    /// <param name="code">A short code shown large, or null.</param>
    /// <param name="refreshUrl">A same-origin relative URL the page reloads to after a second, or null.</param>
    public static Task WriteAsync(HttpContext context, int status, string title, IEnumerable<string> paragraphs, string? code = null, string? refreshUrl = null)
    {
        var html = HtmlEncoder.Default;
        var body = new StringBuilder();
        body.Append("<!DOCTYPE html><html lang=\"").Append(html.Encode(CoreText.Get("OAuthPage.HtmlLang"))).Append("\"><head><meta charset=\"utf-8\">")
            .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">")
            .Append("<meta name=\"referrer\" content=\"no-referrer\">");
        if (refreshUrl is not null)
        {
            body.Append("<meta http-equiv=\"refresh\" content=\"1; url=").Append(html.Encode(refreshUrl)).Append("\">");
        }

        body.Append("<title>local-mcp</title><style>")
            .Append("body{font-family:system-ui,sans-serif;max-width:34rem;margin:4rem auto;padding:0 1rem;line-height:1.5;color:#222}")
            .Append(".code{font:700 2.4rem ui-monospace,monospace;letter-spacing:.15em;margin:1.5rem 0}")
            .Append("</style></head><body><h1>").Append(html.Encode(CoreText.ForUser(title))).Append("</h1>");
        if (code is not null)
        {
            body.Append("<p class=\"code\">").Append(html.Encode(code)).Append("</p>");
        }

        foreach (var paragraph in paragraphs)
        {
            body.Append("<p>").Append(html.Encode(CoreText.ForUser(paragraph))).Append("</p>");
        }

        body.Append("</body></html>");

        var response = context.Response;
        response.StatusCode = status;
        NoStore(response);
        response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        response.Headers.XFrameOptions = "DENY";
        response.ContentType = "text/html; charset=utf-8";
        return response.WriteAsync(body.ToString(), Encoding.UTF8, context.RequestAborted);
    }
}
