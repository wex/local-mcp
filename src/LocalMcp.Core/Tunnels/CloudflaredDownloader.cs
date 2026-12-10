using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.Core.Tunnels;

/// <summary>
/// Downloads cloudflared from its GitHub releases (cloudflared is Apache-2.0; decision 0002
/// allows the app to download it, on the user's click only). The release must be served from
/// <c>github.com/cloudflare/cloudflared</c>; the file must match the SHA-256 the release
/// publishes (GitHub's asset digest and the checksum list in the release notes, whichever
/// exist; they must agree) and carry Cloudflare's Authenticode signature, or it is deleted.
/// </summary>
internal sealed partial class CloudflaredDownloader(HttpClient http, AgentLocator locator, IAuthenticodeVerifier verifier, Uri? releaseApi = null)
{
    public static readonly Uri LatestReleaseApi = new("https://api.github.com/repos/cloudflare/cloudflared/releases/latest");

    /// <summary>Where the asset must come from.</summary>
    public const string DownloadPrefix = "https://github.com/cloudflare/cloudflared/releases/download/";

    /// <summary>Largest download accepted (cloudflared is about 60 MB).</summary>
    public const long MaxBytes = 200L * 1024 * 1024;

    public static string AssetName => RuntimeInformation.OSArchitecture == Architecture.X86
        ? "cloudflared-windows-386.exe"
        : "cloudflared-windows-amd64.exe";

    public async Task<string> DownloadAsync(IProgress<double>? progress, CancellationToken ct)
    {
        var (url, size, expectedHash) = await FindAssetAsync(ct).ConfigureAwait(false);
        var target = locator.DownloadedCloudflared;
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        // Named .exe so the signature check reads it as a program; removed unless it passes every check.
        var temp = Path.Combine(directory, $"download-{Guid.NewGuid():N}.exe");
        try
        {
            var hash = await DownloadToAsync(url, size, temp, progress, ct).ConfigureAwait(false);
            if (expectedHash is not null && !string.Equals(hash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                throw CoreText.Error(ErrorCode.ConnectionFailed, "Download.HashMismatch");
            }

            var check = verifier.Verify(temp, PinnedSigners.Cloudflare);
            if (!check.IsTrusted)
            {
                throw CoreText.Error(ErrorCode.ConnectionFailed, "Download.SignatureFailed", check.Problem);
            }

            File.Move(temp, target, overwrite: true);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw CoreText.Error(ErrorCode.Internal, ex, "Download.NotSaved", directory, ex.Message);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    /// <summary>The asset's URL, size and published SHA-256 (lower case), from the latest release.</summary>
    internal async Task<(Uri Url, long Size, string? Sha256)> FindAssetAsync(CancellationToken ct)
    {
        JsonObject release;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, releaseApi ?? LatestReleaseApi);
            request.Headers.UserAgent.ParseAdd("local-mcp");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw CoreText.Error(ErrorCode.ConnectionFailed, "Download.GitHubStatus", (int)response.StatusCode);
            }

            release = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) as JsonObject
                ?? throw new JsonException("not an object");
        }
        catch (HttpRequestException ex)
        {
            throw CoreText.Error(ErrorCode.ConnectionFailed, ex, "Download.GitHubUnreachable", ex.Message);
        }
        catch (JsonException ex)
        {
            throw CoreText.Error(ErrorCode.ConnectionFailed, ex, "Download.ReleaseNotUnderstood");
        }

        var asset = (release["assets"] as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(a => a["name"]?.GetValueKind() == JsonValueKind.String && (string?)a["name"] == AssetName)
            ?? throw CoreText.Error(ErrorCode.ConnectionFailed, "Download.NoAsset", AssetName);
        var link = asset["browser_download_url"]?.GetValueKind() == JsonValueKind.String ? (string?)asset["browser_download_url"] : null;
        if (link is null || !link.StartsWith(DownloadPrefix, StringComparison.Ordinal) || !Uri.TryCreate(link, UriKind.Absolute, out var url))
        {
            throw CoreText.Error(ErrorCode.ConnectionFailed, "Download.WrongSite");
        }

        var size = asset["size"]?.GetValueKind() == JsonValueKind.Number ? (long)asset["size"]! : 0;
        if (size > MaxBytes)
        {
            throw CoreText.Error(ErrorCode.ConnectionFailed, "Download.TooLarge");
        }

        string? fromDigest = null;
        if (asset["digest"]?.GetValueKind() == JsonValueKind.String && (string?)asset["digest"] is { } digest
            && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && Hex64().IsMatch(digest[7..]))
        {
            fromDigest = digest[7..].ToLowerInvariant();
        }

        string? fromNotes = null;
        if (release["body"]?.GetValueKind() == JsonValueKind.String && (string?)release["body"] is { } body)
        {
            var match = Regex.Match(body, Regex.Escape(AssetName) + @"\s*:\s*([0-9A-Fa-f]{64})\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            if (match.Success)
            {
                fromNotes = match.Groups[1].Value.ToLowerInvariant();
            }
        }

        if (fromDigest is not null && fromNotes is not null && fromDigest != fromNotes)
        {
            throw CoreText.Error(ErrorCode.ConnectionFailed, "Download.TwoHashes");
        }

        return (url, size, fromDigest ?? fromNotes);
    }

    private async Task<string> DownloadToAsync(Uri url, long size, string path, IProgress<double>? progress, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("local-mcp");
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw CoreText.Error(ErrorCode.ConnectionFailed, ex, "Download.Failed", ex.Message);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw CoreText.Error(ErrorCode.ConnectionFailed, "Download.GitHubStatusDownloading", (int)response.StatusCode);
            }

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var total = response.Content.Headers.ContentLength ?? size;
            var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using (source.ConfigureAwait(false))
            {
                var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
                await using (file.ConfigureAwait(false))
                {
                    var buffer = new byte[81920];
                    long read = 0;
                    int n;
                    while ((n = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        read += n;
                        if (read > MaxBytes)
                        {
                            throw CoreText.Error(ErrorCode.ConnectionFailed, "Download.Stopped");
                        }

                        sha.AppendData(buffer, 0, n);
                        await file.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                        if (total > 0)
                        {
                            progress?.Report(Math.Min(1.0, (double)read / total));
                        }
                    }
                }
            }

            return Convert.ToHexStringLower(sha.GetHashAndReset());
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [GeneratedRegex("^[0-9A-Fa-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Hex64();
}
