using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;

namespace LocalMcp.Core.Tunnels;

/// <summary>The signers the app accepts for each tunnel agent (decision 0002, 4: "checks its Authenticode signature and signer").</summary>
internal static class PinnedSigners
{
    /// <summary>
    /// The subject common name of ngrok's Windows code-signing certificate. Determined from
    /// ngrok's announcement of its EV certificate (https://ngrok.com/blog/windows-ev-certificate,
    /// 2026-02-24), which names the signer "ngrok, Inc." with a DigiCert EV certificate; to be
    /// confirmed by hand on an installed <c>ngrok.exe</c> (<c>Get-AuthenticodeSignature</c>).
    /// </summary>
    public const string Ngrok = "ngrok, Inc.";

    /// <summary>
    /// The subject common name of Cloudflare's code-signing certificate on <c>cloudflared.exe</c>
    /// ("Cloudflare, Inc.", a DigiCert EV certificate, as third-party file reports show); to be
    /// confirmed by hand on a downloaded copy.
    /// </summary>
    public const string Cloudflare = "Cloudflare, Inc.";
}

/// <summary>The outcome of a signature check: the signer's common name when it is valid and pinned, otherwise why not.</summary>
internal sealed record SignatureCheck(bool IsTrusted, string? Signer, string? Problem)
{
    public static SignatureCheck Trusted(string signer) => new(true, signer, null);

    public static SignatureCheck Refused(string problem, string? signer = null) => new(false, signer, problem);
}

/// <summary>Checks a program's Authenticode signature and its signer before it is started.</summary>
internal interface IAuthenticodeVerifier
{
    /// <summary>Whether <paramref name="path"/> carries a valid embedded Authenticode signature whose signer's common name is <paramref name="expectedSigner"/>.</summary>
    SignatureCheck Verify(string path, string expectedSigner);
}

/// <summary>
/// <see cref="IAuthenticodeVerifier"/> on <c>WinVerifyTrust</c> (Authenticode policy, no UI,
/// MD2/MD4 refused): the file's embedded signature must chain to a trusted root, and the leaf
/// signer's subject common name must equal the pinned name exactly (ordinal). Catalog-signed
/// files have no embedded signature and are refused, which is right for downloaded agents.
/// </summary>
internal sealed class WinTrustVerifier(bool checkRevocation = true) : IAuthenticodeVerifier
{
    public SignatureCheck Verify(string path, string expectedSigner)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(expectedSigner);
        if (!OperatingSystem.IsWindows())
        {
            return SignatureCheck.Refused("Signatures can be checked only on Windows.");
        }

        if (!File.Exists(path))
        {
            return SignatureCheck.Refused($"{path} does not exist.");
        }

        return VerifyOnWindows(Path.GetFullPath(path), expectedSigner);
    }

    [SupportedOSPlatform("windows")]
    private SignatureCheck VerifyOnWindows(string path, string expectedSigner)
    {
        var pathPointer = Marshal.StringToHGlobalUni(path);
        var fileInfo = new NativeMethods.WinTrustFileInfo
        {
            CbStruct = (uint)Marshal.SizeOf<NativeMethods.WinTrustFileInfo>(),
            FilePath = pathPointer,
        };
        var filePointer = Marshal.AllocHGlobal(Marshal.SizeOf<NativeMethods.WinTrustFileInfo>());
        Marshal.StructureToPtr(fileInfo, filePointer, false);
        var action = NativeMethods.GenericVerifyV2;
        var data = new NativeMethods.WinTrustData
        {
            CbStruct = (uint)Marshal.SizeOf<NativeMethods.WinTrustData>(),
            UiChoice = NativeMethods.WtdUiNone,
            RevocationChecks = checkRevocation ? NativeMethods.WtdRevokeWholeChain : NativeMethods.WtdRevokeNone,
            UnionChoice = NativeMethods.WtdChoiceFile,
            FileInfo = filePointer,
            StateAction = NativeMethods.WtdStateActionVerify,
            ProvFlags = NativeMethods.WtdDisableMd2Md4 | (checkRevocation ? NativeMethods.WtdRevocationCheckChainExcludeRoot : 0),
        };

        try
        {
            var result = NativeMethods.WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            if (result != 0)
            {
                return SignatureCheck.Refused(Describe(path, result));
            }

            var signer = SignerName(data.StateData);
            if (signer is null)
            {
                return SignatureCheck.Refused($"The signer of {path} could not be read.");
            }

            return string.Equals(signer, expectedSigner, StringComparison.Ordinal)
                ? SignatureCheck.Trusted(signer)
                : SignatureCheck.Refused($"{path} is signed by \"{signer}\", not by \"{expectedSigner}\". It was not started.", signer);
        }
        finally
        {
            data.StateAction = NativeMethods.WtdStateActionClose;
            _ = NativeMethods.WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            Marshal.FreeHGlobal(filePointer);
            Marshal.FreeHGlobal(pathPointer);
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? SignerName(IntPtr stateData)
    {
        var provider = NativeMethods.WTHelperProvDataFromStateData(stateData);
        if (provider == IntPtr.Zero)
        {
            return null;
        }

        var signer = NativeMethods.WTHelperGetProvSignerFromChain(provider, 0, false, 0);
        if (signer == IntPtr.Zero)
        {
            return null;
        }

        var providerCert = NativeMethods.WTHelperGetProvCertFromChain(signer, 0);
        if (providerCert == IntPtr.Zero)
        {
            return null;
        }

        // CRYPT_PROVIDER_CERT { DWORD cbStruct; PCCERT_CONTEXT pCert; ... }: pCert is pointer-aligned.
        var context = Marshal.ReadIntPtr(providerCert, IntPtr.Size);
        if (context == IntPtr.Zero)
        {
            return null;
        }

        using var certificate = new X509Certificate2(context);
        var name = certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
        return string.IsNullOrEmpty(name) ? null : name;
    }

    [SupportedOSPlatform("windows")]
    private static string Describe(string path, int result) => result switch
    {
        NativeMethods.TrustENoSignature => $"{path} has no Authenticode signature. It was not started.",
        NativeMethods.TrustEBadDigest => $"{path} was changed after it was signed. It was not started.",
        NativeMethods.CertERevoked => $"The certificate that signed {path} was revoked. It was not started.",
        NativeMethods.CertEExpired => $"The signature of {path} is not valid (expired certificate). It was not started.",
        NativeMethods.CertEUntrustedRoot => $"The signature of {path} does not chain to a trusted root. It was not started.",
        NativeMethods.CertERevocationFailure => $"Whether the certificate that signed {path} was revoked could not be checked (no network?). It was not started.",
        _ => string.Create(CultureInfo.InvariantCulture, $"The signature of {path} is not valid (0x{result:X8}). It was not started."),
    };
}
