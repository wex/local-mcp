using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Python;
using LocalMcp.Core.Tests.Tunnels;

namespace LocalMcp.Core.Tests.Python;

public sealed class UvDownloaderTests : IDisposable
{
    private static readonly Uri Source = new("https://github.com/astral-sh/uv/releases/download/0.0.0-test/uv-x86_64-pc-windows-msvc.zip");
    private static readonly byte[] UvBytes = [.. "MZ fake uv"u8];

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "local-mcp-tests", Guid.NewGuid().ToString("N"), "uv");
    private readonly FakeVerifier _verifier = new();

    public void Dispose()
    {
        var root = Path.GetDirectoryName(_directory)!;
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private string Target => Path.Combine(_directory, "uv.exe");

    private static byte[] Zip(params (string Name, byte[] Content)[] entries)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(content);
            }
        }

        return memory.ToArray();
    }

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private UvDownloader Downloader(FakeHttpHandler handler, string sha256, long? maxBytes = null) =>
        new(new HttpClient(handler), _verifier, Source, sha256, "Test Signer", maxBytes);

    private static FakeHttpHandler Serving(byte[] body, bool withLength = true, HttpStatusCode status = HttpStatusCode.OK) =>
        new((request, _) =>
        {
            Assert.Equal(Source, request.RequestUri);
            HttpContent content = withLength ? new ByteArrayContent(body) : new StreamContent(new NonSeekableStream(body));
            return new HttpResponseMessage(status) { Content = content };
        });

    private void AssertNothingLeft()
    {
        Assert.False(File.Exists(Target));
        Assert.Empty(Directory.Exists(_directory) ? Directory.GetFiles(_directory) : []);
    }

    [Fact]
    public async Task A_good_zip_puts_the_signed_uv_in_place()
    {
        var zip = Zip(("uv.exe", UvBytes), ("uvx.exe", [1, 2, 3]), ("uvw.exe", [4]));

        await Downloader(Serving(zip), Sha(zip)).DownloadAsync(Target, TestContext.Current.CancellationToken);

        Assert.Equal(UvBytes, await File.ReadAllBytesAsync(Target, TestContext.Current.CancellationToken));
        Assert.Equal(["uv.exe"], Directory.GetFiles(_directory).Select(Path.GetFileName));
        var (checkedPath, signer) = Assert.Single(_verifier.Checked);
        Assert.Equal("Test Signer", signer);
        Assert.EndsWith(".exe", checkedPath, StringComparison.Ordinal);
        Assert.NotEqual(Target, checkedPath); // checked before it was moved into place
    }

    [Fact]
    public async Task The_pins_are_the_default()
    {
        Assert.Equal("https://github.com/astral-sh/uv/releases/download/0.13.14/uv-x86_64-pc-windows-msvc.zip", PythonPins.UvDownloadUrl.AbsoluteUri);
        Assert.Equal(64, PythonPins.UvSha256.Length);

        var zip = Zip(("uv.exe", UvBytes));
        var handler = new FakeHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) });
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => new UvDownloader(new HttpClient(handler), _verifier).DownloadAsync(Target, TestContext.Current.CancellationToken));

        Assert.Equal(PythonPins.UvDownloadUrl, Assert.Single(handler.Requests).Request.RequestUri);
        Assert.Equal(ErrorCode.ConnectionFailed, ex.Code); // our zip is not the pinned one
    }

    [Fact]
    public async Task A_bad_hash_is_refused_before_the_zip_is_opened()
    {
        var zip = Zip(("uv.exe", UvBytes));

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => Downloader(Serving(zip), new string('0', 64)).DownloadAsync(Target, TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.ConnectionFailed, ex.Code);
        Assert.Contains("SHA-256", ex.Message, StringComparison.Ordinal);
        Assert.Empty(_verifier.Checked);
        AssertNothingLeft();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_oversize_download_is_stopped(bool withLength)
    {
        var zip = Zip(("uv.exe", RandomNumberGenerator.GetBytes(8192)));

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => Downloader(Serving(zip, withLength), Sha(zip), maxBytes: 4096).DownloadAsync(Target, TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.ConnectionFailed, ex.Code);
        Assert.Contains("larger than expected", ex.Message, StringComparison.Ordinal);
        AssertNothingLeft();
    }

    [Fact]
    public async Task A_wrong_signer_is_refused_and_the_file_deleted()
    {
        _verifier.Trusted = false;
        var zip = Zip(("uv.exe", UvBytes));

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => Downloader(Serving(zip), Sha(zip)).DownloadAsync(Target, TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.ConnectionFailed, ex.Code);
        Assert.Contains("signature check", ex.Message, StringComparison.Ordinal);
        Assert.Single(_verifier.Checked);
        AssertNothingLeft();
    }

    [Fact]
    public async Task A_wrong_signer_leaves_an_earlier_uv_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_directory);
        await File.WriteAllBytesAsync(Target, [9, 9], ct);
        _verifier.Trusted = false;
        var zip = Zip(("uv.exe", UvBytes));

        await Assert.ThrowsAsync<LocalMcpException>(() => Downloader(Serving(zip), Sha(zip)).DownloadAsync(Target, ct));

        Assert.Equal([9, 9], await File.ReadAllBytesAsync(Target, ct));
    }

    [Theory]
    [InlineData("bin/uv.exe")]
    [InlineData("uvx.exe")]
    public async Task A_zip_without_uv_at_its_root_is_refused(string name)
    {
        var zip = Zip((name, UvBytes));

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => Downloader(Serving(zip), Sha(zip)).DownloadAsync(Target, TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.ConnectionFailed, ex.Code);
        Assert.Contains("uv.exe", ex.Message, StringComparison.Ordinal);
        AssertNothingLeft();
    }

    [Fact]
    public async Task Not_a_zip_is_refused()
    {
        byte[] body = [.. "not a zip"u8];

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => Downloader(Serving(body), Sha(body)).DownloadAsync(Target, TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.ConnectionFailed, ex.Code);
        AssertNothingLeft();
    }

    [Fact]
    public async Task An_HTTP_error_is_CONNECTION_FAILED()
    {
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => Downloader(Serving([], status: HttpStatusCode.NotFound), Sha([])).DownloadAsync(Target, TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.ConnectionFailed, ex.Code);
        Assert.Contains("404", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unreachable_server_is_CONNECTION_FAILED()
    {
        var handler = new FakeHttpHandler((_, _) => throw new HttpRequestException("No such host is known."));

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => Downloader(handler, Sha([])).DownloadAsync(Target, TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.ConnectionFailed, ex.Code);
        Assert.Contains("No such host", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Checking_the_signer_of_a_uv_in_place_uses_the_pinned_signer_and_changes_nothing()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllBytes(Target, UvBytes);
        var downloader = Downloader(new FakeHttpHandler((_, _) => throw new InvalidOperationException("No request is made.")), Sha([]));

        var problem = downloader.CheckSigner(Target);

        Assert.Null(problem);
        Assert.Equal((Target, "Test Signer"), Assert.Single(_verifier.Checked));
        Assert.Equal(UvBytes, File.ReadAllBytes(Target));
    }

    [Fact]
    public void A_uv_in_place_that_fails_the_signature_check_says_why_and_is_left_for_the_caller()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllBytes(Target, UvBytes);
        _verifier.Trusted = false;
        var downloader = Downloader(new FakeHttpHandler((_, _) => throw new InvalidOperationException("No request is made.")), Sha([]));

        var problem = downloader.CheckSigner(Target);

        Assert.Contains("has no Authenticode signature", problem, StringComparison.Ordinal);
        Assert.True(File.Exists(Target));
    }

    [Fact]
    public void The_real_check_refuses_a_uv_that_is_not_signed()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "WinVerifyTrust is Windows only.");
        Directory.CreateDirectory(_directory);
        File.WriteAllBytes(Target, UvBytes);

        var problem = UvDownloader.CreateDefault().CheckSigner(Target);

        Assert.NotNull(problem);
        Assert.Contains("uv.exe", problem, StringComparison.Ordinal);
    }

    private sealed class NonSeekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
