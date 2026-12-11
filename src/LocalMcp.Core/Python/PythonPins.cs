namespace LocalMcp.Core.Python;

/// <summary>
/// The uv release and CPython version the app uses (PLAN 7h, step 10-0). Updating them is a
/// code change, like cloudflared's signer: a new uv needs its zip's SHA-256 checked by hand
/// and its signer confirmed (<c>Get-AuthenticodeSignature uv.exe</c>).
/// </summary>
public static class PythonPins
{
    public const string UvVersion = "0.13.14";

    /// <summary>The release asset for 64-bit Windows (it runs under emulation on Arm64).</summary>
    public const string UvAsset = "uv-x86_64-pc-windows-msvc.zip";

    /// <summary>SHA-256 of <see cref="UvAsset"/>, lower-case hex; checked before the zip is opened.</summary>
    public const string UvSha256 = "6590eab7ee7abf178b34ac8213e3b9ecff61c79c04a4f84cc381481cd0269113";

    /// <summary>The subject common name of the Authenticode signer of <c>uv.exe</c> (the chain must be valid too).</summary>
    public const string UvSigner = "OpenAI OpCo, LLC";

    /// <summary>The CPython version uv installs and runs (a uv request: the newest 3.14.x it knows).</summary>
    public const string PythonVersion = "3.14";

    /// <summary>Largest download accepted (the zip is about 16 MB).</summary>
    public const long MaxDownloadBytes = 64L * 1024 * 1024;

    /// <summary>Largest <c>uv.exe</c> accepted from the zip (about 50 MB unpacked).</summary>
    public const long MaxUvExeBytes = 160L * 1024 * 1024;

    public static Uri UvDownloadUrl { get; } = new($"https://github.com/astral-sh/uv/releases/download/{UvVersion}/{UvAsset}");
}
