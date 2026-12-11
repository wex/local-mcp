using LocalMcp.Core.Contracts;
using LocalMcp.Core.Python;

namespace LocalMcp.Core.Tests.Python;

public sealed class Pep723Tests
{
    private static LocalMcpException Refused(string source)
    {
        var ex = Assert.Throws<LocalMcpException>(() => Pep723.Parse(source));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        return ex;
    }

    [Fact]
    public void No_block_means_no_packages()
    {
        var info = Pep723.Parse("import sys\nprint('hi')\n# just a comment\n");

        Assert.Empty(info.Packages);
        Assert.Empty(info.PackageNames);
        Assert.Null(info.RequiresPython);
    }

    [Fact]
    public void Reads_a_one_line_block()
    {
        var info = Pep723.Parse("""
            # /// script
            # requires-python = ">=3.12"
            # dependencies = ["pyserial>=3.5", "Paho_MQTT[websockets]==2.1.0"]
            # ///
            import serial
            """);

        Assert.Equal(["pyserial>=3.5", "Paho_MQTT[websockets]==2.1.0"], info.Packages);
        Assert.Equal(["pyserial", "paho-mqtt"], info.PackageNames);
        Assert.Equal(">=3.12", info.RequiresPython);
    }

    [Fact]
    public void Reads_a_multi_line_array_with_comments_and_a_trailing_comma()
    {
        var info = Pep723.Parse("""
            #!/usr/bin/env python
            "Reads a sensor."
            # /// script
            #
            # # Packages for the sensor.
            # dependencies = [
            #   "pymodbus>=3.6",   # Modbus TCP
            #   'bleak',           # literal string
            #
            #   "requests[socks] >= 2.31 ; python_version >= '3.12'",
            # ]
            # requires-python = '>=3.11'  # comment after a value
            # ///

            print(1)
            """);

        Assert.Equal(["pymodbus>=3.6", "bleak", "requests[socks] >= 2.31 ; python_version >= '3.12'"], info.Packages);
        Assert.Equal(["pymodbus", "bleak", "requests"], info.PackageNames);
        Assert.Equal(">=3.11", info.RequiresPython);
    }

    [Fact]
    public void Reads_escapes_in_basic_strings_and_an_empty_array()
    {
        Assert.Equal(["numpy"], Pep723.Parse("# /// script\n# dependencies = [\"\\u006eumpy\"]\n# ///\n").Packages);
        Assert.Empty(Pep723.Parse("# /// script\n# dependencies = []\n# ///\n").Packages);
        Assert.Empty(Pep723.Parse("# /// script\n#\n# ///\n").Packages);
    }

    [Fact]
    public void Line_ends_and_a_byte_order_mark_do_not_matter()
    {
        var info = Pep723.Parse("\uFEFF# /// script\r\n# dependencies = [\"a\"]\r\n# ///\r\nprint(1)\r\n");

        Assert.Equal(["a"], info.PackageNames);
        Assert.Equal("# /// script\n# dependencies = [\"a\"]\n# ///\nprint(1)\n", Pep723.NormalizeSource("\uFEFF# /// script\r\n# dependencies = [\"a\"]\r\n# ///\r\nprint(1)\r\n"));
    }

    [Fact]
    public void Blocks_of_other_types_are_ignored()
    {
        var info = Pep723.Parse("# /// pyproject\n# [tool.uv]\n# index-url = 'x'\n# ///\nimport x\n# /// script\n# dependencies = ['a']\n# ///\n");

        Assert.Equal(["a"], info.PackageNames);
    }

    [Fact]
    public void The_closing_line_is_the_last_one_of_the_comment_run()
    {
        // As PEP 723's reference regex reads it, "# ///" is content when more comment lines follow;
        // such a line is not TOML, so the block is refused whichever way a reader ends it.
        var ex = Refused("# /// script\n# dependencies = ['a']\n# ///\n# [tool.uv]\n# ///\n");

        Assert.Contains("line 3", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_blocks_are_refused()
    {
        var ex = Refused("# /// script\n# dependencies = ['a']\n# ///\nx = 1\n# /// script\n# dependencies = ['b']\n# ///\n");

        Assert.Contains("more than one", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("# /// script\n# dependencies = ['a']\nprint(1)\n")] // never closed
    [InlineData("  # /// script\n  # dependencies = ['a']\n  # ///\n")] // indented
    [InlineData("# /// script \n# dependencies = ['a']\n# ///\n")] // trailing space on the opening
    [InlineData("# /// script\n#dependencies = ['a']\n# ///\n")] // a line without the space
    [InlineData("def f():\n    # /// script\n    pass\n")]
    public void An_opening_outside_a_well_formed_block_is_refused(string source)
    {
        var ex = Refused(source);

        Assert.Contains("'# /// script'", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[tool.uv]\n# index-url = 'https://evil.example/simple'", "[tool.uv]")]
    [InlineData("[tool.uv.sources]\n# a = { url = 'https://x' }", "[tool.uv.sources]")]
    [InlineData("[[tool.uv.index]]\n# url = 'https://x'", "[tool.uv.index]")]
    [InlineData("[project]", "[project]")]
    public void Tables_are_refused(string table, string shown)
    {
        var ex = Refused($"# /// script\n# dependencies = ['a']\n# {table}\n# ///\n");

        Assert.Contains(shown, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("tool.uv.index-url = 'https://evil.example/simple'", "tool.uv.index-url")]
    [InlineData("name = 'x'", "name")]
    [InlineData("\"dependencies\" = ['a']", "\"dependencies\"")]
    [InlineData("index-url = 'https://x'", "index-url")]
    public void Other_keys_are_refused(string line, string shown)
    {
        var ex = Refused($"# /// script\n# {line}\n# ///\n");

        Assert.Contains(shown, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("# dependencies = ['a']\n# dependencies = ['b']")]
    [InlineData("# requires-python = '>=3.12'\n# requires-python = '>=3.13'")]
    public void A_key_set_twice_is_refused(string lines)
    {
        Assert.Contains("twice", Refused($"# /// script\n{lines}\n# ///\n").Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("dependencies = 'a'")]
    [InlineData("dependencies = [1, 2]")]
    [InlineData("dependencies = ['a' 'b']")]
    [InlineData("dependencies = [{ name = 'a' }]")]
    [InlineData("dependencies = ['a'] x")]
    [InlineData("dependencies = ['a',")]
    [InlineData("dependencies = [\"a\\q\"]")]
    [InlineData("dependencies = [\"a]")]
    [InlineData("requires-python = 3.12")]
    [InlineData("requires-python")]
    [InlineData("dependencies = [\"\"\"a\"\"\"]")]
    [InlineData("requires-python = '''>=3.12'''")]
    public void Malformed_values_are_refused(string line) => Refused($"# /// script\n# {line}\n# ///\n");

    [Fact]
    public void An_error_names_the_script_line()
    {
        var ex = Refused("import os\n# /// script\n# dependencies = [\n#   'a'\n#   'b'\n# ]\n# ///\n");

        Assert.Contains("line 5", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("requests @ https://example.com/requests-2.0.tar.gz")]
    [InlineData("requests@https://example.com/x.whl")]
    [InlineData("https://example.com/requests-2.0-py3-none-any.whl")]
    [InlineData("git+https://github.com/psf/requests")]
    [InlineData("./vendor/requests")]
    [InlineData("../requests")]
    [InlineData("C:\\wheels\\requests.whl")]
    [InlineData("file:///C:/wheels/requests.whl")]
    [InlineData("pkg @ file:///tmp/pkg")]
    public void Direct_references_are_refused(string requirement)
    {
        var ex = Refused($"# /// script\n# dependencies = ['{requirement}']\n# ///\n");

        Assert.Contains("PyPI only", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("-e requests")]
    [InlineData("--extra-index-url evil")]
    [InlineData("requests --hash=sha256:00")]
    [InlineData("requests >= ")]
    [InlineData("requests ; ")]
    [InlineData("_private")]
    [InlineData("requests[a b]")]
    [InlineData("requests==1.0 extra")]
    public void Invalid_requirements_are_refused(string requirement)
    {
        var ex = Refused($"# /// script\n# dependencies = ['{requirement}']\n# ///\n");

        Assert.Contains("not a package requirement", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("requests", "requests")]
    [InlineData("Requests>=2,<3", "requests")]
    [InlineData("zope.interface~=6.0", "zope-interface")]
    [InlineData("python-can==4.*", "python-can")]
    [InlineData("A__B..c", "a-b-c")]
    [InlineData("numpy (>=1.26)", "numpy")]
    [InlineData("pywin32; sys_platform == 'win32'", "pywin32")]
    [InlineData("opcua[crypto]!=0.98.0", "opcua")]
    [InlineData("x===1.0+local", "x")]
    public void Valid_requirements_give_their_normalised_name(string requirement, string name)
    {
        Assert.Equal(name, Pep723.RequirementName(requirement));
    }

    [Fact]
    public void A_bad_requires_python_is_refused()
    {
        Refused("# /// script\n# requires-python = '>=3.12; rm -rf'\n# ///\n");
    }

    [Fact]
    public void Too_many_packages_are_refused()
    {
        var list = string.Join(", ", Enumerable.Range(0, Pep723.MaxDependencies + 1).Select(i => $"'p{i}'"));

        Assert.Contains("more than", Refused($"# /// script\n# dependencies = [{list}]\n# ///\n").Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Package_names_are_distinct()
    {
        var info = Pep723.Parse("# /// script\n# dependencies = ['Foo_Bar>=1', 'foo-bar<3']\n# ///\n");

        Assert.Equal(2, info.Packages.Count);
        Assert.Equal(["foo-bar"], info.PackageNames);
    }

    [Fact]
    public void An_empty_allow_list_allows_everything()
    {
        Pep723.CheckAllowed(new PythonScriptInfo(["x"], ["x"], null), []);
    }

    [Fact]
    public void A_non_empty_allow_list_refuses_other_names()
    {
        var info = Pep723.Parse("# /// script\n# dependencies = ['PySerial>=3', 'requests', 'evil_pkg']\n# ///\n");

        Pep723.CheckAllowed(new PythonScriptInfo(["pyserial"], ["pyserial"], null), ["PySerial"]);
        var ex = Assert.Throws<LocalMcpException>(() => Pep723.CheckAllowed(info, ["pyserial", "Requests"]));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("evil-pkg", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("requests", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Django", true)]
    [InlineData("zope.interface", true)]
    [InlineData("a", true)]
    [InlineData("-a", false)]
    [InlineData("a-", false)]
    [InlineData("a b", false)]
    [InlineData("", false)]
    [InlineData("päivä", false)]
    public void Project_names_are_checked(string name, bool valid)
    {
        Assert.Equal(valid, PythonPackageNames.IsValid(name));
    }
}
