// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Net;
using System.Net.Sockets;
using System.Text;

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

[Collection("Packages")]
public sealed class GitClientTests
{
    [Fact]
    public void TheGitHubTokenComesFromTheEnvironmentByDefault()
    {
        string? before = Environment.GetEnvironmentVariable("PROWL_GITHUB_TOKEN");
        Environment.SetEnvironmentVariable("PROWL_GITHUB_TOKEN", "secret");
        try { Assert.Equal("secret", new GitClient().GitHubToken); }
        finally { Environment.SetEnvironmentVariable("PROWL_GITHUB_TOKEN", before); }
    }

    [Fact]
    public async Task AGitHubTokenIsSentByGitToGitHubsAddress()
    {
        if (!LocalGitRepository.GitIsInstalled()) return;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task<string> request = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            NetworkStream stream = client.GetStream();
            var head = new StringBuilder();
            byte[] buffer = new byte[4096];
            while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                int read = await stream.ReadAsync(buffer);
                if (read == 0) break;
                head.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
            return head.ToString();
        });

        var git = new GitClient { GitHubBase = $"http://127.0.0.1:{port}/", GitHubToken = "secret-token" };
        await Assert.ThrowsAnyAsync<PackageException>(() => git.ResolveCommitAsync(git.GitHubUrl("acme", "tool"), null, CancellationToken.None, interactive: false));

        string sent = await request.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        string expected = Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:secret-token"));
        Assert.Contains($"authorization: basic {expected}", sent, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AUsersSshCommandIsKept()
    {
        if (OperatingSystem.IsWindows() || !LocalGitRepository.GitIsInstalled()) return;
        string folder = Path.Combine(Path.GetTempPath(), "prowl-ssh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string marker = Path.Combine(folder, "used");
        string script = Path.Combine(folder, "fake-ssh");
        File.WriteAllText(script, $"#!/bin/sh\ntouch '{marker}'\nexit 1\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string config = Path.Combine(folder, "gitconfig");
        File.WriteAllText(config, $"[core]\n\tsshCommand = {script}\n");

        string? before = Environment.GetEnvironmentVariable("GIT_CONFIG_GLOBAL");
        string? beforeSsh = Environment.GetEnvironmentVariable("GIT_SSH_COMMAND");
        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", config);
        Environment.SetEnvironmentVariable("GIT_SSH_COMMAND", null);
        try
        {
            await Assert.ThrowsAnyAsync<PackageException>(() => new GitClient().ResolveCommitAsync("ssh://git@example.invalid/acme/tool.git", null, CancellationToken.None, interactive: false));
            Assert.True(File.Exists(marker), "git ran another ssh than the one the user set up.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", before);
            Environment.SetEnvironmentVariable("GIT_SSH_COMMAND", beforeSsh);
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void SettingsForGitGoAfterAnyTheEnvironmentHas()
    {
        var environment = new Dictionary<string, string?> { ["GIT_CONFIG_COUNT"] = "1", ["GIT_CONFIG_KEY_0"] = "core.longpaths", ["GIT_CONFIG_VALUE_0"] = "true" };
        GitClient.AddConfig(environment, "http.https://github.com/.extraheader", "AUTHORIZATION: basic abc");

        Assert.Equal("2", environment["GIT_CONFIG_COUNT"]);
        Assert.Equal("core.longpaths", environment["GIT_CONFIG_KEY_0"]);
        Assert.Equal("http.https://github.com/.extraheader", environment["GIT_CONFIG_KEY_1"]);
        Assert.Equal("AUTHORIZATION: basic abc", environment["GIT_CONFIG_VALUE_1"]);
    }

    [Fact]
    public void ArchivesOfOneCheckoutAreTheSameBytesWhateverTheFileTimes()
    {
        string repo = Path.Combine(Path.GetTempPath(), "prowl-zip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(repo, "b"));
        try
        {
            File.WriteAllText(Path.Combine(repo, "package.json"), "{}");
            File.WriteAllText(Path.Combine(repo, "b", "a.cs"), "class A {}");

            byte[] Zip()
            {
                using var stream = new MemoryStream();
                GitClient.WriteZip(repo, "abc", stream, "test", null, CancellationToken.None);
                return stream.ToArray();
            }

            byte[] first = Zip();
            foreach (string file in Directory.EnumerateFiles(repo, "*", SearchOption.AllDirectories))
                File.SetLastWriteTime(file, DateTime.Now.AddDays(-3));
            Assert.Equal(first, Zip());
        }
        finally { Directory.Delete(repo, true); }
    }

    [Fact]
    public async Task ArchivesAreTheSameBytesWhateverTheUsersLineEndingSettings()
    {
        if (!LocalGitRepository.GitIsInstalled()) return;
        using var repo = new LocalGitRepository();
        string commit = repo.Commit(new() { ["package.json"] = "{}\n", ["a.cs"] = "class A {}\nclass B {}\n" });

        async Task<byte[]> Archive(string autocrlf)
        {
            string work = Path.Combine(Path.GetTempPath(), "prowl-eol-" + Guid.NewGuid().ToString("N"));
            Environment.SetEnvironmentVariable("GIT_CONFIG_COUNT", "1");
            Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_0", "core.autocrlf");
            Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_0", autocrlf);
            try
            {
                using var stream = new MemoryStream();
                await new GitClient { FetchSingleCommits = false }.DownloadArchiveAsync(repo.Url, commit, work, stream, null, null, CancellationToken.None);
                return stream.ToArray();
            }
            finally
            {
                Environment.SetEnvironmentVariable("GIT_CONFIG_COUNT", null);
                Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_0", null);
                Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_0", null);
                PackageFiles.DeleteDirectory(work);
            }
        }

        Assert.Equal(await Archive("false"), await Archive("true"));
    }

    [Fact]
    public async Task AnInheritedGitDirIsIgnored()
    {
        if (!LocalGitRepository.GitIsInstalled()) return;
        using var bystander = new LocalGitRepository();
        string head = bystander.Commit(new() { ["keep.txt"] = "mine" });
        using var repo = new LocalGitRepository();
        string commit = repo.Commit(new() { ["package.json"] = "{}" });
        string work = Path.Combine(Path.GetTempPath(), "prowl-gitdir-" + Guid.NewGuid().ToString("N"));

        Environment.SetEnvironmentVariable("GIT_DIR", Path.Combine(bystander.Folder, ".git"));
        try
        {
            using var stream = new MemoryStream();
            await new GitClient { GitHubToken = null }.DownloadArchiveAsync(repo.Url, commit, work, stream, null, null, CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable("GIT_DIR", null);
            PackageFiles.DeleteDirectory(work);
        }

        Assert.Equal(head, bystander.Head);
    }

    [Fact]
    public async Task GitRunForAnUnattendedCheckNeverAsksToSignIn()
    {
        if (!OperatingSystem.IsWindows()) return;
        string script = Path.Combine(Path.GetTempPath(), "prowl-fakegit-" + Guid.NewGuid().ToString("N") + ".cmd");
        string seen = script + ".txt";
        File.WriteAllText(script, $"@echo off\r\necho %GCM_INTERACTIVE%>\"{seen}\"\r\nexit /b 0\r\n");
        try
        {
            using (PackageSources.Unattended())
                await new GitClient(script).ListTagsAsync("https://example.test/acme/tool.git", CancellationToken.None);

            Assert.Equal("never", File.ReadAllText(seen).Trim());
        }
        finally
        {
            File.Delete(script);
            if (File.Exists(seen)) File.Delete(seen);
        }
    }

    [Fact]
    public async Task AnUppercaseCommitPinIsACommit()
    {
        string upper = new string('A', 40);
        Assert.Equal(new string('a', 40), await new GitClient("prowl-no-such-git-program").ResolveCommitAsync("https://example.test/acme/tool.git", upper, CancellationToken.None));
    }

    [Fact]
    public async Task ARepositoryNamedBySha256CanBeDownloaded()
    {
        if (!LocalGitRepository.GitSupportsSha256()) return;
        using var repo = new LocalGitRepository(objectFormat: "sha256");
        string commit = repo.Commit(new() { ["Tools/package.json"] = "{}", ["Tools/a.cs"] = "class A {}" });
        Assert.Equal(64, commit.Length);
        var git = new GitClient { FetchSingleCommits = false, GitHubToken = null };

        Assert.Equal(["Tools"], await git.ListPackageFoldersAsync(repo.Url, commit, TestContext.Current.CancellationToken));

        string work = Path.Combine(Path.GetTempPath(), "prowl-sha256-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var stream = new MemoryStream();
            await git.DownloadArchiveAsync(repo.Url, commit, work, stream, null, null, TestContext.Current.CancellationToken);
            stream.Position = 0;
            using var zip = new System.IO.Compression.ZipArchive(stream);
            Assert.Equal(commit, zip.Comment);
            Assert.Contains(zip.Entries, e => e.FullName == "package/Tools/a.cs");
        }
        finally { PackageFiles.DeleteDirectory(work); }
    }

    [Fact]
    public async Task ArchivesLeaveOutExportIgnoredFilesAsGitHubDoes()
    {
        if (!LocalGitRepository.GitIsInstalled()) return;
        using var repo = new LocalGitRepository();
        string commit = repo.Commit(new() { ["package.json"] = "{}", [".gitattributes"] = "Tests/** export-ignore\n", ["Tests/T.cs"] = "class T {}", ["Runtime/R.cs"] = "class R {}" });
        string work = Path.Combine(Path.GetTempPath(), "prowl-ignore-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var stream = new MemoryStream();
            await new GitClient { FetchSingleCommits = false }.DownloadArchiveAsync(repo.Url, commit, work, stream, null, null, CancellationToken.None);
            stream.Position = 0;
            using var zip = new System.IO.Compression.ZipArchive(stream);

            Assert.Contains(zip.Entries, e => e.FullName == "package/Runtime/R.cs");
            Assert.DoesNotContain(zip.Entries, e => e.FullName == "package/Tests/T.cs");
        }
        finally { PackageFiles.DeleteDirectory(work); }
    }

    [Fact]
    public async Task SshIsToldNeverToPrompt()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GIT_SSH_COMMAND") != null) return;
        string script = Path.Combine(Path.GetTempPath(), "prowl-fakegit-" + Guid.NewGuid().ToString("N") + ".cmd");
        string seen = script + ".txt";
        File.WriteAllText(script, $"@echo off\r\nif \"%1\"==\"config\" exit /b 1\r\necho %GIT_SSH_COMMAND%>\"{seen}\"\r\nexit /b 0\r\n");
        try
        {
            await new GitClient(script).ListTagsAsync("ssh://git@example.test/acme/tool.git", CancellationToken.None);

            Assert.Equal("ssh -o BatchMode=yes", File.ReadAllText(seen).Trim());
        }
        finally
        {
            File.Delete(script);
            if (File.Exists(seen)) File.Delete(seen);
        }
    }

    [Fact]
    public async Task AHelperHoldingThePipesDoesNotHoldUpGit()
    {
        if (!OperatingSystem.IsWindows()) return;
        string script = Path.Combine(Path.GetTempPath(), "prowl-fakegit-" + Guid.NewGuid().ToString("N") + ".cmd");
        File.WriteAllText(script, "@echo off\r\nstart /b ping -n 40 127.0.0.1 >nul\r\necho abc\r\nexit /b 0\r\n");
        try
        {
            var client = new GitClient(script);
            Task run = client.ResolveCommitAsync("https://gitlab.com/acme/tool.git", null, CancellationToken.None, interactive: false);
            try { await run.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken); }
            catch (PackageException) { }
        }
        finally { File.Delete(script); }
    }

    [Fact]
    public async Task WithoutGitInstalledTheMessageSaysToInstallIt()
    {
        var client = new GitClient("prowl-no-such-git-program");
        PackageException ex = await Assert.ThrowsAsync<PackageException>(() => client.ResolveCommitAsync("https://gitlab.com/acme/tool.git", null, CancellationToken.None));
        Assert.Contains("git-scm.com", ex.Message);
        Assert.False(await client.IsAvailableAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AnInheritedLfsSkipIsCleared()
    {
        if (!OperatingSystem.IsWindows()) return;
        string script = Path.Combine(Path.GetTempPath(), "prowl-fakegit-" + Guid.NewGuid().ToString("N") + ".cmd");
        string seen = script + ".txt";
        File.WriteAllText(script, $"@echo off\r\necho [%GIT_LFS_SKIP_SMUDGE%]>\"{seen}\"\r\nexit /b 0\r\n");
        Environment.SetEnvironmentVariable("GIT_LFS_SKIP_SMUDGE", "1");
        try
        {
            await new GitClient(script).ListTagsAsync("https://example.test/acme/tool.git", CancellationToken.None);

            Assert.Equal("[]", File.ReadAllText(seen).Trim());
        }
        finally
        {
            Environment.SetEnvironmentVariable("GIT_LFS_SKIP_SMUDGE", null);
            File.Delete(script);
            if (File.Exists(seen)) File.Delete(seen);
        }
    }

    [Fact]
    public async Task TheSshCheckAndGitRunInTheSameFolder()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GIT_SSH_COMMAND") != null || Environment.GetEnvironmentVariable("GIT_SSH") != null) return;
        string script = Path.Combine(Path.GetTempPath(), "prowl-fakegit-" + Guid.NewGuid().ToString("N") + ".cmd");
        string seen = script + ".txt";
        File.WriteAllText(script, $"@echo off\r\necho %CD%>>\"{seen}\"\r\nexit /b 0\r\n");
        try
        {
            await new GitClient(script).ListTagsAsync("https://example.test/acme/tool.git", CancellationToken.None);

            string[] folders = File.ReadAllLines(seen);
            Assert.Equal(2, folders.Length);
            Assert.Equal(folders[0], folders[1]);
        }
        finally
        {
            File.Delete(script);
            if (File.Exists(seen)) File.Delete(seen);
        }
    }

    private static async Task WithCacheRootAsync(string root, Func<Task> body)
    {
        string? before = Environment.GetEnvironmentVariable(PackageCache.EnvironmentVariable);
        Environment.SetEnvironmentVariable(PackageCache.EnvironmentVariable, root);
        try { await body(); }
        finally { Environment.SetEnvironmentVariable(PackageCache.EnvironmentVariable, before); }
    }

    [Fact]
    public async Task AnUnusableCacheFolderFallsBackToOneOfItsOwn()
    {
        string file = Path.Combine(Path.GetTempPath(), "prowl-cache-file-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(file, "");
        try
        {
            await WithCacheRootAsync(file, async () =>
            {
                string folder = PackageCache.PrivateFolder("git", "outside");
                Assert.True(Directory.Exists(folder));
                Assert.False(folder.StartsWith(file, StringComparison.OrdinalIgnoreCase));
                if (LocalGitRepository.GitIsInstalled()) Assert.True(await new GitClient().IsAvailableAsync(TestContext.Current.CancellationToken));
            });
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task ARelativeCacheSettingIsMadeFull()
    {
        await WithCacheRootAsync("relative-cache", () =>
        {
            Assert.Equal(Path.GetFullPath("relative-cache"), PackageCache.DefaultRoot());
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task LeftoverCheckoutsAreSweptButNotTheSharedFolder()
    {
        string root = Path.Combine(Path.GetTempPath(), "prowl-sweep-" + Guid.NewGuid().ToString("N"));
        try
        {
            await WithCacheRootAsync(root, () =>
            {
                string old = PackageCache.PrivateFolder("git", Guid.NewGuid().ToString("N"));
                File.WriteAllText(Path.Combine(old, "left.txt"), "");
                string outside = PackageCache.PrivateFolder("git", "outside");
                foreach (string folder in new[] { old, outside }) Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddDays(-2));
                string fresh = GitClient.NewWorkFolder();

                GitClient.DeleteOldWorkFolders();

                Assert.False(Directory.Exists(old));
                Assert.True(Directory.Exists(outside));
                Assert.True(Directory.Exists(fresh));
                return Task.CompletedTask;
            });
        }
        finally { if (Directory.Exists(root)) PackageFiles.DeleteDirectory(root); }
    }

    [Fact]
    public void PrivateFoldersAreOpenOnlyToTheUserOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        string root = Path.Combine(Path.GetTempPath(), "prowl-acl-" + Guid.NewGuid().ToString("N"));
        string? before = Environment.GetEnvironmentVariable(PackageCache.EnvironmentVariable);
        Environment.SetEnvironmentVariable(PackageCache.EnvironmentVariable, root);
        try
        {
            string folder = PackageCache.PrivateFolder("git", "outside");
            System.Security.AccessControl.DirectorySecurity security = new DirectoryInfo(folder).GetAccessControl();
            Assert.True(security.AreAccessRulesProtected);
            System.Security.Principal.SecurityIdentifier? user = System.Security.Principal.WindowsIdentity.GetCurrent().User;
            List<System.Security.AccessControl.FileSystemAccessRule> rules = [.. security
                .GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier))
                .Cast<System.Security.AccessControl.FileSystemAccessRule>()];
            Assert.NotEmpty(rules);
            foreach (System.Security.AccessControl.FileSystemAccessRule rule in rules) Assert.Equal(user, rule.IdentityReference);
            Assert.StartsWith(root, folder, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(user, security.GetOwner(typeof(System.Security.Principal.SecurityIdentifier)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(PackageCache.EnvironmentVariable, before);
            if (Directory.Exists(root)) PackageFiles.DeleteDirectory(root);
        }
    }

    [Fact]
    public void TheTokenlessClientIsMadeOnce()
    {
        var git = new GitClient { GitHubToken = "secret" };
        GitClient tokenless = git.WithoutGitHubToken();
        Assert.Null(tokenless.GitHubToken);
        Assert.Same(tokenless, git.WithoutGitHubToken());
    }
}
