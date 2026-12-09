using LocalMcp.Core.Contracts;
using LocalMcp.Core.Files;

namespace LocalMcp.Core.Tests.Files;

/// <summary>The textual rules: everything here is refused before the file system is touched.</summary>
public sealed class AgentPathParserTests
{
    public static TheoryData<string, string> Refused => new()
    {
        // Shape
        { string.Empty, "empty" },
        { "   ", "empty" },
        { "data", "not the folder itself" },
        { "data/", "ends with a slash" },
        { "data/.", "not the folder itself" },
        { "data//x.csv", "empty segment" },
        { "data/sub/", "ends with a slash" },
        { "./data/x.csv", "must start with the name of a shared folder" },
        { "../data/x.csv", "must start with the name of a shared folder" },
        { "da ta/x.csv", "must start with the name of a shared folder" },
        { "../x.csv", "must start with the name of a shared folder" },

        // Traversal, either slash
        { "data/../x.csv", "leaves the shared folder" },
        { "data/../other/x.csv", "leaves the shared folder" },
        { "data/a/../../x.csv", "leaves the shared folder" },
        { "data\\..\\x.csv", "leaves the shared folder" },
        { "data/a\\..\\..\\x.csv", "leaves the shared folder" },
        { "data/./../x.csv", "leaves the shared folder" },

        // Absolute, drive-relative, UNC and device paths
        { "/etc/passwd", "Absolute, UNC and device paths" },
        { "\\Windows\\win.ini", "Absolute, UNC and device paths" },
        { "C:\\Windows\\win.ini", "drive letters" },
        { "C:/Windows/win.ini", "drive letters" },
        { "C:win.ini", "drive letters" },
        { "data/C:x.csv", "drive letters" },
        { "\\\\server\\share\\x.csv", "Absolute, UNC and device paths" },
        { "//server/share/x.csv", "Absolute, UNC and device paths" },
        { "\\\\?\\C:\\x.csv", "Absolute, UNC and device paths" },
        { "\\\\.\\COM1", "Absolute, UNC and device paths" },
        { "//?/C:/x.csv", "Absolute, UNC and device paths" },
        { "//./pipe/x", "Absolute, UNC and device paths" },
        { "\\??\\C:\\x.csv", "Absolute, UNC and device paths" },
        { "\\\\?\\UNC\\server\\share\\x", "Absolute, UNC and device paths" },
        { "\\\\?\\GLOBALROOT\\Device\\HarddiskVolume1\\x", "Absolute, UNC and device paths" },

        // Alternate data streams
        { "data/x.csv:secret", "alternate data streams" },
        { "data/x.csv::$DATA", "alternate data streams" },
        { "data/sub:stream/x.csv", "alternate data streams" },
        { "data/x.csv:$I30:$INDEX_ALLOCATION", "alternate data streams" },

        // Reserved device names, with and without extensions
        { "data/CON", "reserved device name" },
        { "data/con", "reserved device name" },
        { "data/NUL.txt", "reserved device name" },
        { "data/nul.tar.gz", "reserved device name" },
        { "data/sub/AUX", "reserved device name" },
        { "data/PRN.csv", "reserved device name" },
        { "data/COM1", "reserved device name" },
        { "data/com9.csv", "reserved device name" },
        { "data/LPT1.txt", "reserved device name" },
        { "data/LPT0", "reserved device name" },
        { "data/CONIN$", "reserved device name" },
        { "data/conout$.txt", "reserved device name" },
        { "data/CON .txt", "reserved device name" },
        { "data/CON/x.csv", "reserved device name" },
        { "data/COM" + (char)0xB9, "reserved device name" },
        { "data/lpt" + (char)0xB3 + ".txt", "reserved device name" },

        // Trailing dots and spaces (Windows strips them)
        { "data/x.csv.", "ends with a dot or a space" },
        { "data/x.csv ", "ends with a dot or a space" },
        { "data/x.csv. . .", "ends with a dot or a space" },
        { "data/...", "ends with a dot or a space" },
        { "data/sub./x.csv", "ends with a dot or a space" },
        { "data/sub /x.csv", "ends with a dot or a space" },

        // Wildcards and other characters Windows refuses
        { "data/*.csv", "not allowed" },
        { "data/x?.csv", "not allowed" },
        { "data/a<b", "not allowed" },
        { "data/a>b", "not allowed" },
        { "data/a|b", "not allowed" },
        { "data/a\"b", "not allowed" },

        // Control characters
        { "data/a\0b", "control character" },
        { "data/a\tb", "control character" },
        { "data/a\nb", "control character" },
        { "data/a" + (char)0x7F, "control character" },
        { "data/a" + (char)0x85 + "b", "control character" },

        // Look-alikes and best-fit conversions of separators, dots and colons
        { "data/.." + (char)0xFF0F + "x.csv", "looks like" },        // FULLWIDTH SOLIDUS
        { "data/.." + (char)0xFF3C + "x.csv", "looks like" },        // FULLWIDTH REVERSE SOLIDUS
        { "data/" + (char)0xFF0E + (char)0xFF0E + "/x.csv", "looks like" }, // FULLWIDTH FULL STOP x2
        { "data/x" + (char)0xFF1A + "stream", "looks like" },        // FULLWIDTH COLON
        { "data/a" + (char)0x2215 + "b", "looks like" },             // DIVISION SLASH
        { "data/a" + (char)0x2044 + "b", "looks like" },             // FRACTION SLASH
        { "data/a" + (char)0x29F5 + "b", "looks like" },             // REVERSE SOLIDUS OPERATOR
        { "data/a" + (char)0xFE68 + "b", "looks like" },             // SMALL REVERSE SOLIDUS
        { "data/a" + (char)0x00A5 + "b", "looks like" },             // YEN SIGN (backslash in cp932)
        { "data/a" + (char)0x20A9 + "b", "looks like" },             // WON SIGN (backslash in cp949)
        { "data/a" + (char)0x2236 + "b", "looks like" },             // RATIO
        { "data/a" + (char)0xA789 + "b", "looks like" },             // MODIFIER LETTER COLON
        { "data/" + (char)0x2025 + "/x.csv", "looks like" },         // TWO DOT LEADER
        { "data/x" + (char)0x2024, "looks like" },                   // ONE DOT LEADER
        { "data/" + (char)0x2026 + "/x.csv", "looks like" },         // HORIZONTAL ELLIPSIS
        { "data/x" + (char)0xFE55 + "y", "looks like" },             // SMALL COLON

        // Invisible and bidirectional formatting characters
        { "data/a" + (char)0x202E + "vsc.exe", "invisible" },        // RIGHT-TO-LEFT OVERRIDE
        { "data/a" + (char)0x200B + "b", "invisible" },              // ZERO WIDTH SPACE
        { "data/a" + (char)0x200D + "b", "invisible" },              // ZERO WIDTH JOINER
        { "data/" + (char)0xFEFF + "x.csv", "invisible" },           // BOM
        { "data/a" + (char)0x2066 + "b", "invisible" },              // LEFT-TO-RIGHT ISOLATE
        { "data/a" + (char)0x2028 + "b", "invisible" },              // LINE SEPARATOR

        // Unpaired surrogates (would be mangled by any UTF-8 conversion)
        { "data/a" + (char)0xD800 + "b", "unpaired surrogate" },
        { "data/a" + (char)0xDC00, "unpaired surrogate" },

        // Compatibility forms that fold (NFKC) to a device name
        { "data/" + (char)0xFF23 + "ON", "looks like" },             // FULLWIDTH C + ON
        { "data/CO" + (char)0x2115, "fold to" },                     // DOUBLE-STRUCK N: CON after NFKC
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public void Refuses_unsafe_paths(string path, string expected)
    {
        var ex = Assert.Throws<LocalMcpException>(() => AgentPathParser.Parse(path));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains(expected, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Refuses_null_and_overlong_paths()
    {
        Assert.Equal(ErrorCode.Usage, Assert.Throws<LocalMcpException>(() => AgentPathParser.Parse(null)).Code);
        var longPath = "data/" + new string('a', AgentPathParser.MaxLength);
        Assert.Contains("longer than", Assert.Throws<LocalMcpException>(() => AgentPathParser.Parse(longPath)).Message, StringComparison.Ordinal);
        var longSegment = "data/" + new string('a', AgentPathParser.MaxSegmentLength + 1);
        Assert.Contains("longer than", Assert.Throws<LocalMcpException>(() => AgentPathParser.Parse(longSegment)).Message, StringComparison.Ordinal);
    }

    public static TheoryData<string, string, string[]> Accepted => new()
    {
        { "data/x.csv", "data", ["x.csv"] },
        { "data\\x.csv", "data", ["x.csv"] },
        { "data/sub/x.csv", "data", ["sub", "x.csv"] },
        { "data\\sub/deeper\\x.csv", "data", ["sub", "deeper", "x.csv"] },
        { "data/./x.csv", "data", ["x.csv"] },
        { "data/sub/../x.csv", "data", ["x.csv"] },
        { "data/sub/./deeper/../x.csv", "data", ["sub", "x.csv"] },
        { "Data.Exports_2-b/x.csv", "Data.Exports_2-b", ["x.csv"] },
        { "data/.hidden", "data", [".hidden"] },
        { "data/ leading space.csv", "data", [" leading space.csv"] },
        { "data/report~1.csv", "data", ["report~1.csv"] },
        { "data/CONSOLE.csv", "data", ["CONSOLE.csv"] },
        { "data/COM10.csv", "data", ["COM10.csv"] },
        { "data/nulls.csv", "data", ["nulls.csv"] },
        { "data/a.b.c", "data", ["a.b.c"] },
        { "data/" + "na" + (char)0xEF + "ve.csv", "data", ["na" + (char)0xEF + "ve.csv"] },
        { "data/" + (char)0x00E4 + (char)0x00E4 + "kk" + (char)0x00F6 + "set.csv", "data", [(char)0x00E4 + string.Empty + (char)0x00E4 + "kk" + (char)0x00F6 + "set.csv"] },
        { "data/" + char.ConvertFromUtf32(0x1F4C8) + ".csv", "data", [char.ConvertFromUtf32(0x1F4C8) + ".csv"] },
    };

    [Theory]
    [MemberData(nameof(Accepted))]
    public void Accepts_paths_inside_a_folder(string path, string folder, string[] segments)
    {
        var parsed = AgentPathParser.Parse(path);
        Assert.Equal(folder, parsed.FolderName);
        Assert.Equal(segments, parsed.Segments);
    }

    [Theory]
    [InlineData("data", true)]
    [InlineData("Data.Exports_2-b", true)]
    [InlineData("a", true)]
    [InlineData("7", true)]
    [InlineData("", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("...", false)]
    [InlineData("-_.", false)]
    [InlineData("a b", false)]
    [InlineData("a/b", false)]
    [InlineData("a\\b", false)]
    [InlineData("a:b", false)]
    public void Name_rule(string name, bool valid) => Assert.Equal(valid, SharedFolderRules.IsValidName(name));

    [Fact]
    public void Name_rule_limits_length_and_alphabet()
    {
        Assert.True(SharedFolderRules.IsValidName(new string('a', 64)));
        Assert.False(SharedFolderRules.IsValidName(new string('a', 65)));
        Assert.False(SharedFolderRules.IsValidName(null));
        Assert.False(SharedFolderRules.IsValidName("caf" + (char)0xE9));
        Assert.False(SharedFolderRules.IsValidName((char)0xFF41 + "b")); // fullwidth a
    }
}
