using System.IO.Compression;
using System.Security.Cryptography;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Tunnels;

namespace LocalMcp.Core.Python;

/// <summary>Fetches the pinned uv (WP 10A); the Python runtime in LocalMcp.Scripting uses it.</summary>
public interface IUvDownloader
{
    /// <summary>
    /// Downloads the pinned uv release, checks it and puts <c>uv.exe</c> at
    /// <paramref name="uvExePath"/> (replacing what is there). Failures throw
    /// <see cref="LocalMcpException"/>: <see cref="ErrorCode.ConnectionFailed"/> for the download
    /// and the checks, <see cref="ErrorCode.Internal"/> when the file cannot be written; nothing is
    /// left behind.
    /// </summary>
    Task DownloadAsync(string uvExePath, CancellationToken cancellationToken);

    /// <summary>
    /// Checks a <c>uv.exe</c> that is already in place with the signature check of the download:
    /// a valid Authenticode signature by <see cref="PythonPins.UvSigner"/>. The runtime asks
    /// when its folder turns up in another place or on another computer (PLAN 7j). The pinned
    /// SHA-256 is the zip's, so it says nothing about <c>uv.exe</c> itself.
    /// </summary>
    /// <returns>Null when the file passes, otherwise why not, as a sentence for the user.</returns>
    string? CheckSigner(string uvExePath);
}

/// <summary>
/// Downloads <see cref="PythonPins.UvAsset"/> from uv's GitHub release over HTTPS (system
/// proxy), at most <see cref="PythonPins.UvAssetBytes"/>; checks its SHA-256 against
/// <see cref="PythonPins.UvSha256"/> before opening the zip; unpacks only <c>uv.exe</c>; checks
/// that its Authenticode signature is valid and by <see cref="PythonPins.UvSigner"/>; only then
/// moves it into place. A file failing any check is deleted.
/// </summary>
public sealed class UvDownloader : IUvDownloader
{
    private readonly HttpClient _http;
    private readonly IAuthenticodeVerifier _verifier;
    private readonly Uri _source;
    private readonly string _sha256;
    private readonly string _signer;
    private readonly long _maxBytes;

    internal UvDownloader(HttpClient http, IAuthenticodeVerifier verifier, Uri? source = null, string? sha256 = null, string? signer = null, long? maxBytes = null)
    {
        _http = http;
        _verifier = verifier;
        _source = source ?? PythonPins.UvDownloadUrl;
        _sha256 = sha256 ?? PythonPins.UvSha256;
        _signer = signer ?? PythonPins.UvSigner;
        _maxBytes = maxBytes ?? PythonPins.UvAssetBytes;
    }

    /// <summary>The app's downloader: the pins, the shared client, WinVerifyTrust with revocation checks.</summary>
    public static IUvDownloader CreateDefault() => new UvDownloader(PythonHttp.Client, new WinTrustVerifier(checkRevocation: true));

    public async Task DownloadAsync(string uvExePath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(uvExePath);
        var target = Path.GetFullPath(uvExePath);
        var directory = Path.GetDirectoryName(target)!;
        var zip = Path.Combine(directory, $"download-{Guid.NewGuid():N}.zip");

        // Named .exe so the signature check reads it as a program; removed unless it passes every check.
        var exe = Path.Combine(directory, $"download-{Guid.NewGuid():N}.exe");
        try
        {
            Directory.CreateDirectory(directory);
            var hash = await DownloadToAsync(zip, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(hash, _sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw CoreText.Error(ErrorCode.ConnectionFailed, "Python.Download.HashMismatch");
            }

            ExtractUv(zip, exe);
            var check = _verifier.Verify(exe, _signer);
            if (!check.IsTrusted)
            {
                throw CoreText.Error(ErrorCode.ConnectionFailed, "Python.Download.SignatureFailed", check.Problem);
            }

            File.Move(exe, target, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw CoreText.Error(ErrorCode.Internal, ex, "Python.Download.NotSaved", directory, ex.Message);
        }
        finally
        {
            TryDelete(zip);
            TryDelete(exe);
        }
    }

    public string? CheckSigner(string uvExePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(uvExePath);
        try
        {
            var check = _verifier.Verify(Path.GetFullPath(uvExePath), _signer);
            return check.IsTrusted ? null : check.Problem ?? CoreText.Message("Signature.SignerUnreadable", uvExePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    private async Task<string> DownloadToAsync(string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _source);
        request.Headers.UserAgent.ParseAdd("local-mcp");
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw CoreText.Error(ErrorCode.ConnectionFailed, ex, "Python.Download.Failed", ex.Message);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw CoreText.Error(ErrorCode.ConnectionFailed, ex, "Python.Download.Failed", ex.Message);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw CoreText.Error(ErrorCode.ConnectionFailed, "Python.Download.Status", (int)response.StatusCode);
            }

            if (response.Content.Headers.ContentLength > _maxBytes)
            {
                throw CoreText.Error(ErrorCode.ConnectionFailed, "Python.Download.TooLarge");
            }

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (source.ConfigureAwait(false))
            {
                var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
                await using (file.ConfigureAwait(false))
                {
                    var buffer = new byte[81920];
                    long read = 0;
                    while (true)
                    {
                        int n;
                        try
                        {
                            n = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is IOException or HttpRequestException)
                        {
                            // A connection dropped mid-download.
                            throw CoreText.Error(ErrorCode.ConnectionFailed, ex, "Python.Download.Failed", ex.Message);
                        }

                        if (n == 0)
                        {
                            break;
                        }

                        read += n;
                        if (read > _maxBytes)
                        {
                            throw CoreText.Error(ErrorCode.ConnectionFailed, "Python.Download.TooLarge");
                        }

                        sha.AppendData(buffer, 0, n);
                        await file.WriteAsync(buffer.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            return Convert.ToHexStringLower(sha.GetHashAndReset());
        }
    }

    /// <summary>Unpacks the zip's root <c>uv.exe</c>, at most <see cref="PythonPins.MaxUvExeBytes"/>.</summary>
    private static void ExtractUv(string zipPath, string exePath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            var entry = archive.Entries.SingleOrDefault(e => e.FullName is "uv.exe")
                ?? throw CoreText.Error(ErrorCode.ConnectionFailed, "Python.Download.NoUv");
            if (entry.Length > PythonPins.MaxUvExeBytes)
            {
                throw CoreText.Error(ErrorCode.ConnectionFailed, "Python.Download.NoUv");
            }

            using var input = entry.Open();
            using var output = new FileStream(exePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            long written = 0;
            int n;
            while ((n = input.Read(buffer)) > 0)
            {
                written += n;
                if (written > PythonPins.MaxUvExeBytes)
                {
                    throw CoreText.Error(ErrorCode.ConnectionFailed, "Python.Download.NoUv");
                }

                output.Write(buffer, 0, n);
            }
        }
        catch (InvalidDataException ex)
        {
            throw CoreText.Error(ErrorCode.ConnectionFailed, ex, "Python.Download.NoUv");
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
}

/// <summary>The HTTP client for the uv download: one per process, system proxy, redirects (GitHub serves assets from its CDN).</summary>
internal static class PythonHttp
{
    private static readonly Lazy<HttpClient> Shared = new(() => new HttpClient(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 5,
    })
    {
        Timeout = TimeSpan.FromMinutes(10),
    });

    public static HttpClient Client => Shared.Value;
}
