using System.Text;
using LocalMcp.Core.Clients;
using LocalMcp.Core.Clients.OAuth;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Policy;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Tests.Files;
using LocalMcp.Core.Tunnels;
using LocalMcp.Testing;

namespace LocalMcp.Core.Tests.Portable.Export;

/// <summary>WP 12E: what never goes into a portable copy: secrets, machine-bound settings, links.</summary>
public sealed class PortableCopySecurityTests
{
    private const string Password = "S3cret-Passw0rd-12E!";
    private const string ApiKey = "sk-live-12e-api-key-0001";
    private const string NgrokToken = "ngrok-authtoken-12e-0002";

    private static CancellationToken Ct => PortableCopyFixture.Ct;

    /// <summary>File and folder names of what is bound to one account on one computer, and of what is only this copy's.</summary>
    private static readonly string[] NeverInACopy =
    [
        "secrets",
        "tunnel-secrets",
        "client-tokens.dat",
        "oauth-grants.dat",
        "client-policies.json",
        "remote-access.json",
        "http-transport.json",
        "tunnel.json",
        "first-use.json",
        "activity.db",
        "project.lock",
        "logs",
        "workspaces",
        "machine",
        "portable-export",
        "package-import",
    ];

    [Theory]
    [InlineData(false, PortableStartState.ReadyToUse)]
    [InlineData(false, PortableStartState.NeedsReview)]
    [InlineData(true, PortableStartState.ReadyToUse)]
    public async Task A_copy_holds_no_secret_token_grant_policy_or_remote_setting(bool portable, PortableStartState state)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI exists only on Windows.");
        await using var source = new PortableCopyFixture(portable);
        var paths = source.Paths;

        var crm = new Profile { Name = "crm", Kind = DatabaseKind.PostgreSql, ConnectionString = "Host=db.example.test;Database=crm;Username=niko_user", WriteMode = WriteMode.Allow };
        await source.Profiles.SaveAsync(crm, Ct);
        var api = new ApiSource { Name = "crm-api", Kind = ApiKind.Rest, BaseUrl = "https://api.example.test/v1", Auth = new ApiAuth { Kind = ApiAuthKind.Bearer } };
        await source.Apis.SaveAsync(api, Ct);
        await source.Scripts.SaveAsync(new SavedScript { Name = "report", Source = "output(1)" }, Ct);
        await source.SaveWorkspaceAsync("sales", new SourceProfile(crm.Id, crm.Name));
        await source.ShareAsync("docs", FolderAccess.ReadOnly, ("readme.txt", "hello"));

        // Everything that belongs to this account on this computer, through the real stores.
        string token;
        string accessToken;
        string refreshToken;
        using (var secrets = new DpapiSecretStore(paths))
        {
            await secrets.SetAsync(crm.Id, SecretKind.Password, Password, Ct);
            await secrets.SetAsync(api.Id, SecretKind.Password, ApiKey, Ct);
        }

        using (var tokens = new DpapiClientTokenStore(paths, TimeProvider.System))
        {
            token = (await tokens.CreateAsync("claude-code", Ct)).Value;
        }

        using (var policies = new JsonClientPolicyStore(paths))
        {
            using var grants = new OAuthGrantStore(paths, TimeProvider.System, [policies]);
            var client = await grants.ApproveAsync(
                "https://chatgpt.com/oauth/client.json",
                "ChatGPT",
                "https://chatgpt.com/connector_platform_oauth_redirect",
                "chatgpt-remote",
                new ClientPolicy { AllowedProfiles = ["crm"], ReadSharedFolders = true },
                Ct);
            var issued = (await grants.IssueAsync(client.Id, "https://chatgpt.com/oauth/client.json", "https://mcp.example.test/mcp", Ct))!;
            accessToken = issued.AccessToken;
            refreshToken = issued.RefreshToken;
        }

        using (var remote = new JsonRemoteAccessSettings(paths))
        {
            await remote.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = "https://tunnel-12e.example.test" }, Ct);
        }

        using (var http = new JsonHttpTransportSettings(paths))
        {
            await http.SaveAsync(http.Current with { Enabled = true }, Ct);
        }

        using (var tunnel = new JsonTunnelSettings(paths))
        {
            await tunnel.SaveAsync(new TunnelOptions { Provider = TunnelProvider.Ngrok, NgrokDomain = "local-mcp-12e.ngrok-free.app" }, Ct);
        }

        using (var tunnelSecrets = new DpapiTunnelSecrets(paths))
        {
            await tunnelSecrets.SetAsync(TunnelSecretKind.NgrokAuthtoken, NgrokToken, Ct);
        }

        // And what is only this copy's own: its log, its lock, a session's workspace.
        PortableCopyFixture.WriteText(Path.Combine(paths.DataDirectory, "activity.db"), "activity " + Password);
        PortableCopyFixture.WriteText(Path.Combine(paths.LogsDirectory, "app.log"), "log " + token);
        PortableCopyFixture.WriteText(Path.Combine(paths.DataDirectory, PortableLayout.LockFile), "this-computer");
        PortableCopyFixture.WriteText(Path.Combine(paths.WorkspacesDirectory, "abc", "workspace.duckdb"), "session rows");
        PortableCopyFixture.WriteText(Path.Combine(paths.DataDirectory, "tunnel", "cloudflared.exe"), "agent");
        PortableCopyFixture.WriteText(Path.Combine(paths.MachineDirectory, PortableLayout.FirstUseFile), "{}");
        Assert.True(Directory.EnumerateFiles(Path.GetDirectoryName(paths.SettingsDirectory)!, "client-tokens.dat", SearchOption.AllDirectories).Any(), "The source has a token file.");

        await source.ExportAsync(new PortableCopyRequest
        {
            ProjectName = "Shared",
            StartState = state,
            Profiles = ["crm"],
            IncludeUsernames = true,
            Apis = ["crm-api"],
            Scripts = ["report"],
            SavedWorkspaces = ["sales"],
            SharedFolders = ["docs"],
        });

        var contents = PortableCopyFixture.Contents(source.Zip());
        Assert.Contains("project/settings/profiles.json", contents.Keys);
        Assert.DoesNotContain(contents.Keys, e => e.StartsWith("project/machine/", StringComparison.OrdinalIgnoreCase));
        foreach (var entry in contents.Keys)
        {
            var segments = entry.Split('/', StringSplitOptions.RemoveEmptyEntries);
            Assert.DoesNotContain(segments, s => NeverInACopy.Contains(s, StringComparer.OrdinalIgnoreCase));
            Assert.DoesNotContain(segments, s => s.EndsWith(".dat", StringComparison.OrdinalIgnoreCase) || s.EndsWith(".log", StringComparison.OrdinalIgnoreCase));
        }

        string[] texts = [Password, ApiKey, NgrokToken, token, accessToken, refreshToken, "tunnel-12e.example.test", "local-mcp-12e.ngrok-free.app", "chatgpt-remote", "claude-code"];
        foreach (var (entry, bytes) in contents)
        {
            foreach (var text in texts)
            {
                Assert.False(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0, $"{entry} holds '{text}'.");
                Assert.False(bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(text)) >= 0, $"{entry} holds '{text}' (UTF-16).");
            }
        }

        // In the unpacked copy this account has no machine folder at all.
        var copy = source.Unpack(source.Zip());
        Assert.False(Directory.Exists(copy.File("project", PortableLayout.MachineFolder)));
        Assert.False(File.Exists(copy.File("project", PortableLayout.LockFile)));
    }

    [Fact]
    public async Task Links_in_a_copied_folder_are_not_followed_and_not_written()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Junctions and hard links are made with mklink.");
        await using var source = new PortableCopyFixture();
        var docs = await source.ShareAsync("docs", FolderAccess.ReadOnly, ("readme.txt", "hello"), (@"sub\data.csv", "a,b\n"));
        var outside = Directory.CreateDirectory(Path.Combine(source.Root, "outside")).FullName;
        PortableCopyFixture.WriteText(Path.Combine(outside, "secret.txt"), "outside secret");

        // A junction out of the folder, one back into it, a hidden file, a system file and a
        // file that is also a file outside the folder.
        FilesSandbox.CreateJunction(Path.Combine(docs, "way-out"), outside);
        FilesSandbox.CreateJunction(Path.Combine(docs, "sub", "loop"), docs);
        File.SetAttributes(PortableCopyFixture.WriteText(Path.Combine(docs, "hidden.txt"), "hidden"), FileAttributes.Hidden);
        File.SetAttributes(PortableCopyFixture.WriteText(Path.Combine(docs, "system.txt"), "system"), FileAttributes.System);
        Directory.CreateDirectory(Path.Combine(docs, "hidden-folder"));
        PortableCopyFixture.WriteText(Path.Combine(docs, "hidden-folder", "inside.txt"), "inside");
        File.SetAttributes(Path.Combine(docs, "hidden-folder"), FileAttributes.Hidden | FileAttributes.Directory);
        FilesSandbox.CreateHardLink(Path.Combine(docs, "linked.txt"), Path.Combine(outside, "secret.txt"));

        var estimate = await source.Exporter.EstimateAsync(new PortableCopyRequest { ProjectName = "p", SharedFolders = ["docs"] }, Ct);
        await source.ExportAsync(new PortableCopyRequest { ProjectName = "p", SharedFolders = ["docs"] });

        var contents = PortableCopyFixture.Contents(source.Zip());
        Assert.Equal(
            ["project/files/docs/", "project/files/docs/readme.txt", "project/files/docs/sub/data.csv"],
            contents.Keys.Where(e => e.StartsWith("project/files/", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.Equal("hello".Length + "a,b\n".Length, estimate.FilesBytes);
        Assert.DoesNotContain(contents.Values, bytes => bytes.AsSpan().IndexOf("outside secret"u8) >= 0);
    }

    [Fact]
    public async Task A_symbolic_link_in_a_copied_folder_is_left_out()
    {
        await using var source = new PortableCopyFixture();
        var docs = await source.ShareAsync("docs", FolderAccess.ReadOnly, ("readme.txt", "hello"));
        var outside = Directory.CreateDirectory(Path.Combine(source.Root, "outside")).FullName;
        PortableCopyFixture.WriteText(Path.Combine(outside, "secret.txt"), "outside secret");
        FilesSandbox.CreateSymlink(Path.Combine(docs, "link.txt"), Path.Combine(outside, "secret.txt"), directory: false);
        FilesSandbox.CreateSymlink(Path.Combine(docs, "link-folder"), outside, directory: true);
        FilesSandbox.CreateSymlink(Path.Combine(docs, "inner.txt"), Path.Combine(docs, "readme.txt"), directory: false);

        await source.ExportAsync(new PortableCopyRequest { ProjectName = "p", SharedFolders = ["docs"] });

        Assert.Equal(
            ["project/files/docs/", "project/files/docs/readme.txt"],
            PortableCopyFixture.Entries(source.Zip()).Where(e => e.StartsWith("project/files/", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_junction_uv_leaves_under_cpython_is_not_followed_and_not_written()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Junctions exist only on Windows.");
        await using var source = new PortableCopyFixture();
        source.InstallPython();
        var cpython = Path.Combine(source.PythonRoot, "cpython");
        FilesSandbox.CreateJunction(Path.Combine(cpython, "cpython-3.14-windows-x86_64-none"), Path.Combine(cpython, "cpython-3.14.10-windows-x86_64-none"));
        var elsewhere = Directory.CreateDirectory(Path.Combine(source.Root, "elsewhere")).FullName;
        PortableCopyFixture.WriteText(Path.Combine(elsewhere, "big.bin"), "not python");
        FilesSandbox.CreateJunction(Path.Combine(source.PythonRoot, "cache", "archive-v0", "linked"), elsewhere);

        var request = new PortableCopyRequest { ProjectName = "p", IncludePythonRuntime = true, IncludePythonPackages = true };
        var estimate = await source.Exporter.EstimateAsync(request, Ct);
        await source.ExportAsync(request);

        var python = PortableCopyFixture.Contents(source.Zip()).Where(e => e.Key.StartsWith("project/python/", StringComparison.Ordinal)).ToList();
        Assert.DoesNotContain(python, e => e.Key.Contains("cpython-3.14-windows", StringComparison.Ordinal));
        Assert.DoesNotContain(python, e => e.Key.Contains("linked", StringComparison.Ordinal));
        Assert.DoesNotContain(python, e => e.Key.Contains("environments-v2", StringComparison.Ordinal));
        Assert.Equal(2, python.Count(e => e.Key.Contains("cpython-3.14.10-windows-x86_64-none/", StringComparison.Ordinal)));
        Assert.Equal(python.Sum(e => (long)e.Value.Length), estimate.PythonBytes);

        // The unpacked copy has plain folders only.
        var copy = source.Unpack(source.Zip());
        Assert.DoesNotContain(
            new DirectoryInfo(copy.Folder).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.None }),
            e => e.Attributes.HasFlag(FileAttributes.ReparsePoint));
    }

    [Fact]
    public async Task A_link_inside_the_program_folder_is_not_followed()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Junctions exist only on Windows.");
        await using var source = new PortableCopyFixture();
        var elsewhere = Directory.CreateDirectory(Path.Combine(source.Root, "elsewhere")).FullName;
        PortableCopyFixture.WriteText(Path.Combine(elsewhere, "other.txt"), "elsewhere");
        FilesSandbox.CreateJunction(Path.Combine(source.ProgramDirectory, "plugins"), elsewhere);

        await source.ExportAsync(new PortableCopyRequest { ProjectName = "p" });

        Assert.DoesNotContain(PortableCopyFixture.Entries(source.Zip()), e => e.Contains("plugins", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_shared_folder_that_now_leads_into_the_apps_own_folders_is_refused()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Junctions exist only on Windows.");
        await using var source = new PortableCopyFixture();
        var target = Directory.CreateDirectory(Path.Combine(source.Root, "shares", "real")).FullName;
        var link = Path.Combine(source.Root, "shares", "docs-link");
        FilesSandbox.CreateJunction(link, target);
        await source.SharedFolders.SaveAsync(new SharedFolder { Name = "docs", Path = link }, Ct);

        // Retargeted after it was shared, at the folder that holds the secrets.
        Directory.Delete(link);
        PortableCopyFixture.WriteText(Path.Combine(source.Paths.SettingsDirectory, "secrets", "a.dat"), "secret");
        FilesSandbox.CreateJunction(link, source.Paths.SettingsDirectory);

        var error = await Assert.ThrowsAsync<LocalMcpException>(() => source.ExportAsync(new PortableCopyRequest { ProjectName = "p", SharedFolders = ["docs"] }));

        Assert.Equal(ErrorCode.Usage, error.Code);
        Assert.Contains("'docs'", error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(source.Out));
    }

    [Fact]
    public async Task In_a_portable_copy_the_project_files_folder_goes_and_the_rest_of_the_project_stays()
    {
        // The shared folder store of this branch cannot hold a project-relative folder yet (WP 12C),
        // so the folders come from a list: one stored relative, one by its full path.
        var folders = new InMemorySharedFolders();
        await using var source = new PortableCopyFixture(portable: true, folders: folders);
        var files = source.Paths.ProjectFilesDirectory!;
        PortableCopyFixture.WriteText(Path.Combine(files, "papers", "a.txt"), "paper");
        PortableCopyFixture.WriteText(Path.Combine(files, "papers", "db", "shop.db"), "sqlite");
        PortableCopyFixture.WriteText(Path.Combine(files, "notes", "n.txt"), "note");
        await folders.SaveAsync(new SharedFolder { Name = "library", Path = @"files\papers", Access = FolderAccess.ReadWrite }, Ct);
        await folders.SaveAsync(new SharedFolder { Name = "notes", Path = Path.Combine(files, "notes") }, Ct);
        await source.Profiles.SaveAsync(new Profile { Name = "shop", Kind = DatabaseKind.Sqlite, ConnectionString = @"Data Source=files\papers\db\shop.db" }, Ct);
        PortableCopyFixture.WriteText(Path.Combine(source.Paths.MachineDirectory, "secrets", "x.dat"), "machine secret");
        PortableCopyFixture.WriteText(Path.Combine(source.Paths.DataDirectory, PortableLayout.LockFile), "lock");

        Assert.Null(source.Exporter.UnavailableReason);
        await source.ExportAsync(new PortableCopyRequest { ProjectName = "Second", Profiles = ["shop"], SharedFolders = ["library", "notes"] });

        var entries = PortableCopyFixture.Entries(source.Zip());
        Assert.Equal(
            ["project/files/library/", "project/files/library/a.txt", "project/files/library/db/shop.db", "project/files/notes/", "project/files/notes/n.txt"],
            entries.Where(e => e.StartsWith("project/files/", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(entries, e => e.StartsWith("project/machine/", StringComparison.Ordinal) || e.EndsWith(PortableLayout.LockFile, StringComparison.Ordinal));
        Assert.All(source.ProgramFiles, file => Assert.Contains(file.Key, entries));

        // The database moved with its folder, under the folder's name in the copy.
        var copy = source.Unpack(source.Zip());
        var profile = Assert.Single(await copy.Profiles.ListAsync(Ct));
        Assert.Contains(@"files\library\db\shop.db", profile.ConnectionString, StringComparison.Ordinal);
        Assert.Equal([@"files\library", @"files\notes"], copy.SharedFolders().Select(f => f.Path));
        Assert.NotEqual(source.Paths.ProjectDirectory is null ? Guid.Empty : new ProjectStore(source.Paths).Current!.Id, copy.Project.Current!.Id);
    }
}
