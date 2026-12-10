using System.Buffers;
using System.Globalization;
using System.Text;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Files;

/// <summary>
/// An agent-supplied path after the purely textual checks: the shared folder name and the
/// segments inside it, with <c>.</c> and <c>..</c> already applied.
/// </summary>
internal sealed record AgentPath(string FolderName, IReadOnlyList<string> Segments)
{
    /// <summary>The path as shown in messages: the agent's own text, normalised to forward slashes.</summary>
    public string Display => FolderName + "/" + string.Join('/', Segments);
}

/// <summary>
/// Textual checks of agent paths (<c>&lt;folder name&gt;/&lt;relative path&gt;</c>). Nothing here
/// touches the file system, so a rejected path never reveals anything about the disk.
/// </summary>
/// <remarks>
/// The rules are deliberately stricter than Windows: anything Windows would silently rewrite
/// (trailing dots and spaces, device names) and anything that looks like or can be converted
/// to path punctuation is refused instead of normalised, so the name that is checked is the
/// name that is opened, whichever API the caller later opens it with.
/// </remarks>
internal static class AgentPathParser
{
    public const int MaxLength = 1024;

    public const int MaxSegmentLength = 255;

    private const string Shape = "Give a path as '<shared folder name>/<path inside the folder>', for example 'exports/orders.csv'.";

    private static readonly SearchValues<char> Forbidden = SearchValues.Create("/\\:*?\"<>|");

    private static readonly string[] ReservedDeviceNames =
    [
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "CLOCK$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",

        // COM and LPT with superscript one, two and three, which Windows also treats as devices.
        "COM" + (char)0xB9, "COM" + (char)0xB2, "COM" + (char)0xB3,
        "LPT" + (char)0xB9, "LPT" + (char)0xB2, "LPT" + (char)0xB3,
    ];

    /// <summary>
    /// Characters that look like, or are converted by "best fit" code page mappings to, a
    /// separator, colon or dot. .NET uses the wide Windows APIs, but a path may be handed to
    /// other code that does not. The fullwidth forms FF01-FF5E are refused as a range.
    /// </summary>
    private static readonly HashSet<int> LookAlikes =
    [
        0x00A5, // YEN SIGN: backslash in code page 932
        0x20A9, // WON SIGN: backslash in code page 949
        0x2215, // DIVISION SLASH
        0x2044, // FRACTION SLASH
        0x29F5, // REVERSE SOLIDUS OPERATOR
        0x29F8, // BIG SOLIDUS
        0x29F9, // BIG REVERSE SOLIDUS
        0xFE68, // SMALL REVERSE SOLIDUS
        0x2236, // RATIO
        0xA789, // MODIFIER LETTER COLON
        0x02D0, // MODIFIER LETTER TRIANGULAR COLON
        0x0589, // ARMENIAN FULL STOP (looks like a colon)
        0x05C3, // HEBREW PUNCTUATION SOF PASUQ
        0x2024, // ONE DOT LEADER
        0x2025, // TWO DOT LEADER
        0x2026, // HORIZONTAL ELLIPSIS
        0xFE52, // SMALL FULL STOP
        0xFE55, // SMALL COLON
    ];

    public static AgentPath Parse(string? path) => Parse(path, directory: false);

    /// <summary>
    /// Parses a file path, or with <paramref name="directory"/> a folder path: then the folder
    /// name alone is allowed and a trailing slash is ignored.
    /// </summary>
    public static AgentPath Parse(string? path, bool directory)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw Usage("The path is empty. " + Shape);
        }

        if (path.Length > MaxLength)
        {
            throw Usage($"The path is longer than {MaxLength} characters.");
        }

        if (path[0] is '/' or '\\')
        {
            throw Usage("Absolute, UNC and device paths are not allowed. " + Shape);
        }

        CheckCharacters(path);

        var parts = path.Split('/', '\\');
        var folderName = parts[0];
        if (!SharedFolderRules.IsValidName(folderName))
        {
            throw Usage("The path must start with the name of a shared folder (call list_shared_folders to see them). " + Shape);
        }

        var segments = new List<string>();
        for (var i = 1; i < parts.Length; i++)
        {
            var part = parts[i];
            switch (part)
            {
                case "" when directory && i == parts.Length - 1:
                    continue;
                case "":
                    throw Usage(i == parts.Length - 1
                        ? "The path ends with a slash. Name a file, not a folder."
                        : "The path contains an empty segment ('//').");
                case ".":
                    continue;
                case "..":
                    if (segments.Count == 0)
                    {
                        throw Usage("The path leaves the shared folder ('..' goes above it).");
                    }

                    segments.RemoveAt(segments.Count - 1);
                    continue;
                default:
                    CheckSegment(part);
                    segments.Add(part);
                    break;
            }
        }

        if (segments.Count == 0 && !directory)
        {
            throw Usage("Name a file inside the shared folder, not the folder itself. " + Shape);
        }

        return new AgentPath(folderName, segments);
    }

    /// <summary>CON, NUL, COM1 ... with or without an extension, and with spaces before the extension.</summary>
    internal static bool IsReservedDeviceName(string segment)
    {
        var dot = segment.IndexOf('.', StringComparison.Ordinal);
        var stem = (dot < 0 ? segment : segment[..dot]).TrimEnd(' ');
        foreach (var reserved in ReservedDeviceNames)
        {
            if (string.Equals(stem, reserved, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void CheckCharacters(string path)
    {
        var rest = path.AsSpan();
        while (!rest.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(rest, out var rune, out var consumed) != OperationStatus.Done)
            {
                throw Usage("The path contains an invalid Unicode character (an unpaired surrogate).");
            }

            rest = rest[consumed..];
            var value = rune.Value;
            if (value < 0x20 || (value >= 0x7F && value < 0xA0))
            {
                throw Usage("The path contains a control character.");
            }

            if (value == ':')
            {
                throw Usage("':' is not allowed in paths: drive letters (C:) and alternate data streams (file:stream) cannot be used. " + Shape);
            }

            if (value is '*' or '?' or '"' or '<' or '>' or '|')
            {
                throw Usage("The characters * ? \" < > | are not allowed in paths.");
            }

            if (LookAlikes.Contains(value) || (value >= 0xFF01 && value <= 0xFF5E))
            {
                throw Usage($"The path contains the character U+{value:X4}, which looks like or can be converted to a separator, colon or dot. Use plain ASCII punctuation.");
            }

            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                or UnicodeCategory.Control or UnicodeCategory.OtherNotAssigned)
            {
                throw Usage($"The path contains the invisible or unassigned character U+{value:X4}, which is not allowed.");
            }
        }
    }

    internal static void CheckSegment(string segment)
    {
        if (segment.Length > MaxSegmentLength)
        {
            throw Usage($"A name in the path is longer than {MaxSegmentLength} characters.");
        }

        if (segment[^1] is '.' or ' ')
        {
            throw Usage($"'{segment}' ends with a dot or a space. Windows removes those, so the name could mean a different file.");
        }

        if (IsReservedDeviceName(segment))
        {
            throw Usage($"'{segment}' is a reserved device name on Windows and cannot be used as a file or folder name.");
        }

        // Compatibility forms (ligatures, circled or superscript characters, ...) that fold to
        // something the checks above would refuse are refused too.
        var folded = segment.Normalize(NormalizationForm.FormKC);
        if (!string.Equals(folded, segment, StringComparison.Ordinal)
            && (folded.AsSpan().IndexOfAny(Forbidden) >= 0 || folded is "." or ".." || folded[^1] is '.' or ' ' || IsReservedDeviceName(folded)))
        {
            throw Usage($"'{segment}' contains characters that fold to a separator, dot or device name. Use plain characters.");
        }
    }

    private static LocalMcpException Usage(string message) => new(ErrorCode.Usage, message);
}
