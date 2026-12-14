namespace LocalMcp.Core.Python;

/// <summary>
/// The uv release and CPython version the app uses (PLAN 7h, 7i): the one place they are
/// written. Moving them is a code change: <c>build/update-uv-pin.ps1</c> checks a uv release
/// (SHA-256, Authenticode signer) and prints the values for this class, and
/// <c>docs/python-runtime.md</c> says what else to do. An app whose pins differ from what is
/// installed reports <see cref="Contracts.PythonRuntimeState.UpdateNeeded"/> until the user
/// installs the new ones.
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

    /// <summary>The size of <see cref="UvAsset"/> in bytes; a download growing beyond it is stopped.</summary>
    public const long UvAssetBytes = 16057989;

    /// <summary>
    /// The CPython version uv installs and runs, a full version (major.minor.patch) that the
    /// pinned uv can install: <c>uv python list 3.14 --only-downloads</c> shows them, and the pin
    /// script prints the newest.
    /// </summary>
    public const string PythonVersion = "3.14.10";

    /// <summary>Largest <c>uv.exe</c> accepted from the zip (about 50 MB unpacked).</summary>
    public const long MaxUvExeBytes = 160L * 1024 * 1024;

    public static Uri UvDownloadUrl { get; } = new($"https://github.com/astral-sh/uv/releases/download/{UvVersion}/{UvAsset}");
}
