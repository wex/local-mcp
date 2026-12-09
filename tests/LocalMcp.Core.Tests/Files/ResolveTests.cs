using LocalMcp.Core.Contracts;
using LocalMcp.Core.Files;

namespace LocalMcp.Core.Tests.Files;

/// <summary>
/// <see cref="ISharedFolders.ResolveAsync"/> against a real file system. A shared folder
/// <c>data</c> (read-only) and <c>out</c> (read-write) live under <c>shares/</c>; a secret file
/// lives in <c>outside/</c>, which no path may reach.
/// </summary>
public sealed class ResolveTests : IDisposable
{
    private readonly FilesSandbox _box = new();
    private readonly JsonSharedFolders _store;
    private readonly string _data;
    private readonly string _out;

    public ResolveTests()
    {
        _store = _box.NewStore();
        _data = _box.MakeShare("data");
        _out = _box.MakeShare("out");
        FilesSandbox.WriteFile(_data, "orders.csv");
        FilesSandbox.WriteFile(_data, Path.Combine("sub", "deep.csv"));
        FilesSandbox.WriteFile(_out, "existing.csv");
        Directory.CreateDirectory(Path.Combine(_out, "sub"));
        FilesSandbox.ShareAsync(_store, "data", _data).GetAwaiter().GetResult();
        FilesSandbox.ShareAsync(_store, "out", _out, FolderAccess.ReadWrite).GetAwaiter().GetResult();
    }

    private static CancellationToken Ct => FilesSandbox.Ct;

    public void Dispose()
    {
        _store.Dispose();
        _box.Dispose();
    }

    private Task<ResolvedPath> Read(string path) => _store.ResolveAsync(path, FileIntent.Read, false, Ct);

    private Task<ResolvedPath> Write(string path, bool overwrite = false) => _store.ResolveAsync(path, FileIntent.Write, overwrite, Ct);

    /// <summary>Fails with USAGE and a message that says nothing about the disk outside the shared folders.</summary>
    private async Task<LocalMcpException> Refused(Task<ResolvedPath> call, string? expected = null)
    {
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => call);
        Assert.Equal(ErrorCode.Usage, ex.Code);
        AssertRevealsNothing(ex.Message);
        if (expected is not null)
        {
            Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        }

        return ex;
    }

    private void AssertRevealsNothing(string message)
    {
        Assert.DoesNotContain(_box.Root, message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_box.Outside, message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("outside secret", message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(":\\", message, StringComparison.Ordinal);
        if (Environment.UserName.Length >= 4)
        {
            Assert.DoesNotContain(Environment.UserName, message, StringComparison.OrdinalIgnoreCase);
        }
    }

    // ---- Basics, access and overwrite rules -------------------------------------------------

    [Fact]
    public async Task Read_returns_the_final_path_inside_the_folder()
    {
        var resolved = await Read("data/orders.csv");
        Assert.Equal(FilesSandbox.Final(Path.Combine(_data, "orders.csv")), resolved.FullPath);
        Assert.Equal("data", resolved.Folder.Name);

        var deep = await Read("data\\sub/deep.csv");
        Assert.Equal(FilesSandbox.Final(Path.Combine(_data, "sub", "deep.csv")), deep.FullPath);

        var dotted = await Read("data/sub/../sub/./deep.csv");
        Assert.Equal(deep.FullPath, dotted.FullPath);
    }

    [Fact]
    public async Task Folder_names_match_case_insensitively_and_files_get_their_on_disk_case()
    {
        var resolved = await Read("DATA/orders.csv");
        Assert.Equal("data", resolved.Folder.Name);

        if (OperatingSystem.IsWindows())
        {
            var upper = await Read("data/SUB/DEEP.CSV");
            Assert.Equal(FilesSandbox.Final(Path.Combine(_data, "sub", "deep.csv")), upper.FullPath);
            Assert.EndsWith(Path.Combine("sub", "deep.csv"), upper.FullPath, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Read_fails_for_missing_files_folders_and_unknown_shares()
    {
        await Refused(Read("data/missing.csv"), "'data/missing.csv' does not exist");
        await Refused(Read("data/nope/missing.csv"), "does not exist");
        await Refused(Read("data/sub"), "is a folder");
        await Refused(Read("data/orders.csv/x"), "does not exist");
        await Refused(Read("nosuch/orders.csv"), "There is no shared folder named 'nosuch'");
    }

    [Fact]
    public async Task Write_needs_a_read_write_folder()
    {
        await Refused(Write("data/new.csv"), "is read-only");
        await Refused(Write("data/orders.csv", overwrite: true), "is read-only");
        Assert.Equal("a,b\n1,2\n", await File.ReadAllTextAsync(Path.Combine(_data, "orders.csv"), Ct));
    }

    [Fact]
    public async Task Write_of_a_new_file_returns_its_path_in_the_final_parent()
    {
        var resolved = await Write("out/new.csv");
        Assert.Equal(Path.Join(FilesSandbox.Final(_out), "new.csv"), resolved.FullPath);
        Assert.False(File.Exists(resolved.FullPath));

        var nested = await Write("out\\sub/new.parquet");
        Assert.Equal(Path.Join(FilesSandbox.Final(Path.Combine(_out, "sub")), "new.parquet"), nested.FullPath);
    }

    [Fact]
    public async Task Write_never_replaces_an_existing_file_unless_asked()
    {
        await Refused(Write("out/existing.csv"), "already exists");
        if (OperatingSystem.IsWindows())
        {
            await Refused(Write("out/EXISTING.CSV"), "already exists");
        }

        var resolved = await Write("out/existing.csv", overwrite: true);
        Assert.Equal(FilesSandbox.Final(Path.Combine(_out, "existing.csv")), resolved.FullPath);
    }

    [Fact]
    public async Task Write_needs_an_existing_parent_folder()
    {
        await Refused(Write("out/missing/new.csv"), "does not exist");
        await Refused(Write("out/a/b/new.csv"), "does not exist");
        await Refused(Write("out/existing.csv/new.csv"), "is a file, not a folder");
        await Refused(Write("out/sub", overwrite: true), "is a folder");
    }

    [Fact]
    public async Task Cancellation_is_honoured()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.ResolveAsync("data/orders.csv", FileIntent.Read, false, cts.Token));
    }

    // ---- Traversal and path forms (all refused before the disk is touched) -----------------

    [Theory]
    [InlineData("data/../outside/secret.txt")]
    [InlineData("data/../../outside/secret.txt")]
    [InlineData("data/sub/../../outside/secret.txt")]
    [InlineData("data\\..\\..\\outside\\secret.txt")]
    [InlineData("data/sub\\..\\..\\..\\outside/secret.txt")]
    [InlineData("data/../out/existing.csv")]
    [InlineData("../outside/secret.txt")]
    [InlineData("data/....//....//outside/secret.txt")]
    public async Task Traversal_out_of_the_folder_fails(string path)
    {
        await Refused(Read(path));
        await Refused(_store.ResolveAsync(path.Replace("data", "out", StringComparison.Ordinal), FileIntent.Write, true, Ct));
    }

    [Fact]
    public async Task Absolute_unc_and_device_paths_fail()
    {
        var secret = Path.Combine(_box.Outside, "secret.txt");
        await Refused(Read(secret));
        await Refused(Read(secret.Replace('\\', '/')));
        await Refused(Read("data/" + secret));
        await Refused(Read("\\\\localhost\\C$\\Windows\\win.ini"));
        await Refused(Read("//localhost/C$/Windows/win.ini"));
        await Refused(Read("\\\\?\\" + secret));
        await Refused(Read("//?/" + secret));
        await Refused(Read("\\\\.\\" + secret));
        await Refused(Read("\\\\.\\PhysicalDrive0"));
        await Refused(Read("\\\\.\\pipe\\local-mcp"));
        await Refused(Read("C:secret.txt"));
        await Refused(Write("out/C:new.csv"));
    }

    [Fact]
    public async Task Alternate_data_streams_fail()
    {
        var file = Path.Combine(_out, "existing.csv");
        if (OperatingSystem.IsWindows())
        {
            await File.WriteAllTextAsync(file + ":hidden", "stream content", Ct);
        }

        await Refused(Read("out/existing.csv:hidden"), "alternate data streams");
        await Refused(Read("out/existing.csv::$DATA"), "alternate data streams");
        await Refused(Write("out/existing.csv:hidden", overwrite: true), "alternate data streams");
        await Refused(Write("out/new.csv:stream"), "alternate data streams");
        await Refused(Write("out/sub::$INDEX_ALLOCATION/x.csv"), "alternate data streams");
    }

    [Theory]
    [InlineData("out/CON")]
    [InlineData("out/nul.csv")]
    [InlineData("out/COM1.csv")]
    [InlineData("out/LPT1")]
    [InlineData("out/sub/aux.txt")]
    [InlineData("out/CONOUT$")]
    public async Task Reserved_device_names_fail(string path)
    {
        await Refused(Write(path, overwrite: true), "reserved device name");
        await Refused(Read(path), "reserved device name");
    }

    [Fact]
    public async Task Trailing_dots_and_spaces_do_not_alias_an_existing_file()
    {
        await Refused(Read("data/orders.csv."), "ends with a dot or a space");
        await Refused(Read("data/orders.csv "), "ends with a dot or a space");
        await Refused(Write("out/existing.csv.", overwrite: false), "ends with a dot or a space");
        await Refused(Read("data/sub./deep.csv"), "ends with a dot or a space");
    }

    [Fact]
    public async Task Unicode_look_alikes_do_not_become_separators()
    {
        await Refused(Read("data/.." + (char)0xFF0F + "outside" + (char)0xFF0F + "secret.txt"));
        await Refused(Read("data/" + (char)0xFF0E + (char)0xFF0E + "/outside/secret.txt"));
        await Refused(Read("data/.." + (char)0x2215 + "secret.txt"));
        await Refused(Read("data/.." + (char)0x00A5 + "secret.txt"));
        await Refused(Read("data/orders" + (char)0x2024 + "csv"));
    }

    [Fact]
    public async Task Unicode_normalisation_forms_are_distinct_files()
    {
        // NTFS does not normalise names: a decomposed name is another file, never the composed one.
        var composed = "caf" + (char)0x00E9 + ".csv";
        var decomposed = "cafe" + (char)0x0301 + ".csv";
        FilesSandbox.WriteFile(_out, composed);

        var resolved = await Read("out/" + composed);
        Assert.EndsWith(composed, resolved.FullPath, StringComparison.Ordinal);

        if (OperatingSystem.IsWindows())
        {
            await Refused(Read("out/" + decomposed), "does not exist");
            var write = await Write("out/" + decomposed);
            Assert.EndsWith(decomposed, write.FullPath, StringComparison.Ordinal);
        }
    }

    // ---- 8.3 short names -------------------------------------------------------------------

    [Fact]
    public async Task Short_names_resolve_to_the_long_name()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "8.3 short names exist only on Windows.");
        var longFile = FilesSandbox.WriteFile(_out, "a-rather-long-file-name.csv");
        var shortName = ShortName(longFile);
        Assert.SkipWhen(shortName is null, "8.3 names are disabled on this volume.");

        var read = await Read("out/" + shortName);
        Assert.Equal(FilesSandbox.Final(longFile), read.FullPath);
        Assert.EndsWith("a-rather-long-file-name.csv", read.FullPath, StringComparison.Ordinal);

        // The short name of an existing file is that file: no overwrite without asking.
        await Refused(Write("out/" + shortName), "already exists");
        Assert.Equal(FilesSandbox.Final(longFile), (await Write("out/" + shortName, overwrite: true)).FullPath);
    }

    [Fact]
    public async Task A_folder_saved_by_its_short_path_still_contains_its_files()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "8.3 short names exist only on Windows.");
        var longDir = _box.MakeShare("a-rather-long-folder-name");
        FilesSandbox.WriteFile(longDir, "x.csv");
        var shortPath = ShortPath(longDir);
        Assert.SkipWhen(shortPath is null || string.Equals(shortPath, longDir, StringComparison.OrdinalIgnoreCase), "8.3 names are disabled on this volume.");

        await FilesSandbox.ShareAsync(_store, "shorty", shortPath!);
        var resolved = await Read("shorty/x.csv");
        Assert.Equal(FilesSandbox.Final(Path.Combine(longDir, "x.csv")), resolved.FullPath);
    }

    // ---- Junctions (no privilege needed) ---------------------------------------------------

    [Fact]
    public async Task A_junction_to_outside_cannot_be_read_or_written_through()
    {
        FilesSandbox.CreateJunction(Path.Combine(_data, "escape"), _box.Outside);
        FilesSandbox.CreateJunction(Path.Combine(_out, "escape"), _box.Outside);

        var exists = await Refused(Read("data/escape/secret.txt"), "leads outside the shared folder 'data'");
        var missing = await Refused(Read("data/escape/no-such-file.txt"), "leads outside the shared folder 'data'");

        // The same answer whether or not the file outside exists: no existence oracle.
        Assert.Equal(
            exists.Message.Replace("secret.txt", "X", StringComparison.Ordinal),
            missing.Message.Replace("no-such-file.txt", "X", StringComparison.Ordinal));

        await Refused(Write("out/escape/new.csv"), "leads outside");
        await Refused(Write("out/escape/secret.txt", overwrite: true), "leads outside");
        await Refused(Read("data/escape/sub/../secret.txt"), "leads outside");
        Assert.Equal("outside secret", await File.ReadAllTextAsync(Path.Combine(_box.Outside, "secret.txt"), Ct));
    }

    [Fact]
    public async Task Dotdot_after_a_junction_is_applied_to_the_text_not_the_target()
    {
        FilesSandbox.CreateJunction(Path.Combine(_data, "escape"), _box.Outside);

        // 'escape/..' is the shared folder itself (as on Windows), not the junction target's parent.
        var resolved = await Read("data/escape/../orders.csv");
        Assert.Equal(FilesSandbox.Final(Path.Combine(_data, "orders.csv")), resolved.FullPath);
    }

    [Fact]
    public async Task A_junction_that_stays_inside_is_followed()
    {
        FilesSandbox.CreateJunction(Path.Combine(_out, "alias"), Path.Combine(_out, "sub"));
        FilesSandbox.WriteFile(Path.Combine(_out, "sub"), "inner.csv");

        var read = await Read("out/alias/inner.csv");
        Assert.Equal(FilesSandbox.Final(Path.Combine(_out, "sub", "inner.csv")), read.FullPath);

        var write = await Write("out/alias/new.csv");
        Assert.Equal(Path.Join(FilesSandbox.Final(Path.Combine(_out, "sub")), "new.csv"), write.FullPath);

        await Refused(Write("out/alias/inner.csv"), "already exists");
    }

    [Fact]
    public async Task A_junction_into_another_shared_folder_is_outside()
    {
        FilesSandbox.CreateJunction(Path.Combine(_out, "todata"), _data);
        await Refused(Write("out/todata/orders.csv", overwrite: true), "leads outside the shared folder 'out'");
        await Refused(Read("out/todata/orders.csv"), "leads outside");
    }

    [Fact]
    public async Task A_dangling_junction_answers_like_one_that_leads_outside()
    {
        var target = Directory.CreateDirectory(Path.Combine(_box.Root, "gone")).FullName;
        FilesSandbox.CreateJunction(Path.Combine(_out, "dangling"), target);
        Directory.Delete(target);

        await Refused(Read("out/dangling/x.csv"), "leads outside the shared folder 'out' or cannot be followed");
        await Refused(Write("out/dangling/x.csv"), "leads outside");
        await Refused(Write("out/dangling", overwrite: true), "leads outside");
    }

    [Fact]
    public async Task A_shared_folder_reached_through_a_junction_resolves_to_its_target()
    {
        var real = _box.MakeShare("real");
        FilesSandbox.WriteFile(real, "x.csv");
        var link = Path.Combine(_box.Shares, "via-link");
        FilesSandbox.CreateJunction(link, real);
        await FilesSandbox.ShareAsync(_store, "linked", link, FolderAccess.ReadWrite);

        var read = await Read("linked/x.csv");
        Assert.Equal(FilesSandbox.Final(Path.Combine(real, "x.csv")), read.FullPath);
        var write = await Write("linked/y.csv");
        Assert.Equal(Path.Join(FilesSandbox.Final(real), "y.csv"), write.FullPath);
    }

    [Fact]
    public async Task A_shared_folder_link_retargeted_to_a_forbidden_place_stops_working()
    {
        var real = _box.MakeShare("real");
        FilesSandbox.WriteFile(real, "x.csv");
        var link = Path.Combine(_box.Shares, "via-link");
        FilesSandbox.CreateJunction(link, real);
        await FilesSandbox.ShareAsync(_store, "linked", link, FolderAccess.ReadWrite);

        // Someone swaps the link to point at local-mcp's own settings.
        Directory.CreateDirectory(_box.Paths.SettingsDirectory);
        Directory.Delete(link);
        FilesSandbox.CreateJunction(link, _box.Paths.SettingsDirectory);

        await Refused(Write("linked/shared-folders.json", overwrite: true), "cannot be used");
        await Refused(Read("linked/shared-folders.json"), "cannot be used");
    }

    [Fact]
    public async Task A_missing_shared_folder_is_reported_without_its_path()
    {
        var gone = _box.MakeShare("gone");
        await FilesSandbox.ShareAsync(_store, "gone", gone);
        Directory.Delete(gone);
        await Refused(Read("gone/x.csv"), "not available");
    }

    [Fact]
    public async Task Containment_is_case_sensitive_on_final_paths()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Per-directory case sensitivity is a Windows feature.");

        // In a case-sensitive directory 'Share' and 'share' are two folders. A link from the
        // shared 'Share' to its sibling 'share' must not pass a case-insensitive prefix check.
        var parent = Directory.CreateDirectory(Path.Combine(_box.Root, "cs")).FullName;
        if (!TryRun("fsutil.exe", $"file setCaseSensitiveInfo \"{parent}\" enable"))
        {
            Assert.Skip("Cannot enable per-directory case sensitivity here (needs the WSL feature).");
        }

        var shared = Directory.CreateDirectory(Path.Combine(parent, "Share")).FullName;
        var sibling = Directory.CreateDirectory(Path.Combine(parent, "share")).FullName;
        Assert.SkipWhen(string.Equals(FilesSandbox.Final(shared), FilesSandbox.Final(sibling), StringComparison.Ordinal), "The directory did not become case-sensitive.");
        FilesSandbox.WriteFile(sibling, "secret.txt", "outside secret");
        FilesSandbox.CreateJunction(Path.Combine(shared, "x"), sibling);
        await FilesSandbox.ShareAsync(_store, "cs", shared);

        await Refused(Read("cs/x/secret.txt"), "leads outside");
    }

    private static bool TryRun(string file, string arguments)
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    // ---- Symbolic links (need a privilege on Windows: skipped when creation fails) ---------

    [Fact]
    public async Task A_file_symlink_to_outside_cannot_be_read_or_overwritten()
    {
        FilesSandbox.CreateSymlink(Path.Combine(_out, "link.txt"), Path.Combine(_box.Outside, "secret.txt"), directory: false);

        await Refused(Read("out/link.txt"), "leads outside the shared folder 'out'");
        await Refused(Write("out/link.txt", overwrite: true), "leads outside");
        await Refused(Write("out/link.txt"), "leads outside");
        Assert.Equal("outside secret", await File.ReadAllTextAsync(Path.Combine(_box.Outside, "secret.txt"), Ct));
    }

    [Fact]
    public async Task A_relative_directory_symlink_to_outside_is_refused()
    {
        FilesSandbox.CreateSymlink(Path.Combine(_data, "rel"), Path.Combine("..", "..", "outside"), directory: true);
        await Refused(Read("data/rel/secret.txt"), "leads outside");
        await Refused(Read("data/rel/missing.txt"), "leads outside");
    }

    [Fact]
    public async Task A_symlink_inside_the_folder_resolves_to_its_target()
    {
        FilesSandbox.CreateSymlink(Path.Combine(_out, "alias.csv"), Path.Combine(_out, "existing.csv"), directory: false);

        var read = await Read("out/alias.csv");
        Assert.Equal(FilesSandbox.Final(Path.Combine(_out, "existing.csv")), read.FullPath);
        await Refused(Write("out/alias.csv"), "already exists");
        Assert.Equal(read.FullPath, (await Write("out/alias.csv", overwrite: true)).FullPath);
    }

    [Fact]
    public async Task A_dangling_symlink_cannot_be_written_through()
    {
        // Writing to the link would create the file wherever it points.
        FilesSandbox.CreateSymlink(Path.Combine(_out, "trap.csv"), Path.Combine(_box.Outside, "created-by-agent.csv"), directory: false);

        await Refused(Write("out/trap.csv"), "leads outside");
        await Refused(Write("out/trap.csv", overwrite: true), "leads outside");
        await Refused(Read("out/trap.csv"), "leads outside");
        Assert.False(File.Exists(Path.Combine(_box.Outside, "created-by-agent.csv")));
    }

    [Fact]
    public async Task A_chain_of_links_is_followed_to_the_end()
    {
        // out/hop1 -> shares/hop2 (junction, outside 'out') -> out/sub: ends inside, so allowed.
        var hop2 = Path.Combine(_box.Shares, "hop2");
        FilesSandbox.CreateJunction(hop2, Path.Combine(_out, "sub"));
        FilesSandbox.CreateSymlink(Path.Combine(_out, "hop1"), hop2, directory: true);
        FilesSandbox.WriteFile(Path.Combine(_out, "sub"), "end.csv");

        Assert.Equal(FilesSandbox.Final(Path.Combine(_out, "sub", "end.csv")), (await Read("out/hop1/end.csv")).FullPath);

        // ... and one that ends outside is refused even though its first hop is inside.
        var inside = Path.Combine(_out, "inside-hop");
        FilesSandbox.CreateJunction(inside, _box.Outside);
        FilesSandbox.CreateSymlink(Path.Combine(_out, "first"), inside, directory: true);
        await Refused(Read("out/first/secret.txt"), "leads outside");
    }

    [Fact]
    public async Task A_write_whose_parent_is_a_symlink_to_outside_is_refused()
    {
        FilesSandbox.CreateSymlink(Path.Combine(_out, "parent"), _box.Outside, directory: true);
        await Refused(Write("out/parent/new.csv"), "leads outside");
        Assert.False(File.Exists(Path.Combine(_box.Outside, "new.csv")));
    }

    // ---- Hard links ------------------------------------------------------------------------

    [Fact]
    public async Task A_hard_link_is_refused_because_it_may_be_a_file_outside()
    {
        FilesSandbox.CreateHardLink(Path.Combine(_out, "hard.txt"), Path.Combine(_box.Outside, "secret.txt"));

        await Refused(Read("out/hard.txt"), "more than one hard link");
        await Refused(Write("out/hard.txt", overwrite: true), "more than one hard link");
    }

    /// <summary>The 8.3 name of the last segment, or null when it has none of its own.</summary>
    private static string? ShortName(string path)
    {
        var name = ShortPath(path) is { } s ? Path.GetFileName(s) : null;
        return name is null || string.Equals(name, Path.GetFileName(path), StringComparison.OrdinalIgnoreCase) ? null : name;
    }

    private static string? ShortPath(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var buffer = new char[1024];
        var length = NativeMethods.GetShortPathName(path, buffer, (uint)buffer.Length);
        return length == 0 || length >= buffer.Length ? null : new string(buffer, 0, (int)length);
    }
}
