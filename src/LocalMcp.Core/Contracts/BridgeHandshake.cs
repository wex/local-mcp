// This file is also compiled into LocalMcp.Bridge (linked, as an internal type there), so it must stay free of
// dependencies beyond the base class library, and must stay trimming/AOT safe
// (no reflection-based JSON serialisation).

using System.Text;

namespace LocalMcp.Core.Contracts;

/// <summary>
/// The first line the bridge writes on a new pipe connection, before any MCP traffic:
/// <c>LOCALMCP/1 client=&lt;label&gt;\n</c>. The app answers <c>OK\n</c> or
/// <c>ERR &lt;CODE&gt; &lt;message&gt;\n</c> and, after <c>OK</c>, the connection carries
/// newline-delimited MCP JSON-RPC in both directions.
/// </summary>
/// <remarks>
/// The label is for display only (SPEC 4.1); it is not authentication.
/// The label is restricted to [A-Za-z0-9._-], at most 64 characters; anything else is
/// replaced with '_' by <see cref="SanitizeLabel"/>.
/// </remarks>
#if LOCALMCP_BRIDGE
internal static class BridgeHandshake
#else
public static class BridgeHandshake
#endif
{
    public const string Magic = "LOCALMCP/1";
    public const string Ok = "OK";
    public const string ErrorPrefix = "ERR";
    public const int MaxLineBytes = 512;
    public const int MaxLabelLength = 64;
    public const string UnknownClient = "unknown";

    public static string FormatHello(string? clientLabel) =>
        $"{Magic} client={SanitizeLabel(clientLabel)}\n";

    /// <summary>Parses a hello line (without the trailing newline). Returns false if it is not one.</summary>
    public static bool TryParseHello(string line, out string clientLabel)
    {
        clientLabel = UnknownClient;
        if (!line.StartsWith(Magic + " ", StringComparison.Ordinal) && line != Magic)
        {
            return false;
        }

        const string key = "client=";
        var rest = line.Length > Magic.Length ? line[(Magic.Length + 1)..] : string.Empty;
        foreach (var part in rest.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.StartsWith(key, StringComparison.Ordinal))
            {
                clientLabel = SanitizeLabel(part[key.Length..]);
            }
        }

        return true;
    }

    public static string SanitizeLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return UnknownClient;
        }

        var sb = new StringBuilder(Math.Min(label.Length, MaxLabelLength));
        foreach (var c in label.AsSpan(0, Math.Min(label.Length, MaxLabelLength)))
        {
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_');
        }

        return sb.ToString();
    }

    public static string FormatError(string code, string message) =>
        $"{ErrorPrefix} {code} {message.ReplaceLineEndings(" ")}\n";
}
