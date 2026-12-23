// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

[Collection("Packages")]
public sealed class GitClientTests
{
    private static void SkipWithoutGit() => Assert.SkipUnless(LocalGitRepository.GitIsInstalled(), "git is not installed.");

    private static async Task<ZipArchive> DownloadAsync(GitClient git, LocalGitRepository repo, string commit)
    {
        var stream = new MemoryStream();
        await git.DownloadArchiveAsync(repo.Url, commit, stream, null, null, TestContext.Current.CancellationToken);
        stream.Position = 0;
        return new ZipArchive(stream);
    }

    [Fact]
    public async Task AnUppercaseCommitPinIsACommit()
        => Assert.Equal(new string('a', 40), await new GitClient("prowl-no-such-git-program").ResolveCommitAsync("https://example.test/acme/tool.git", new string('A', 40), CancellationToken.None));

    [Fact]
    public async Task AGitHubTokenIsSentByGitToGitHubsAddress()
    {
        SkipWithoutGit();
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
        await Assert.ThrowsAnyAsync<PackageException>(() => git.ResolveCommitAsync(git.GitHubUrl("acme", "tool"), null, CancellationToken.None));

        string sent = await request.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        string expected = Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:secret-token"));
        Assert.Contains($"authorization: basic {expected}", sent, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task AUsersSshCommandIsKept()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Fakes ssh with a shell script.");
        SkipWithoutGit();
        using var folder = new TempFolder();
        string script = folder["fake-ssh"];
        File.WriteAllText(script, $"#!/bin/sh\ntouch '{folder["used"]}'\nexit 1\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(folder["gitconfig"], $"[core]\n\tsshCommand = {script}\n");
        using var env = new EnvScope(("GIT_CONFIG_GLOBAL", folder["gitconfig"]), ("GIT_SSH_COMMAND", null));

        await Assert.ThrowsAnyAsync<PackageException>(() => new GitClient().ResolveCommitAsync("ssh://git@example.invalid/acme/tool.git", null, CancellationToken.None));

        Assert.True(File.Exists(folder["used"]), "git ran another ssh than the one the user set up.");
    }

    [Theory]
    [InlineData("GCM_INTERACTIVE", "https://example.test/acme/tool.git", "never")]
    [InlineData("GIT_SSH_COMMAND", "ssh://git@example.test/acme/tool.git", "ssh -o BatchMode=yes")]
    [InlineData("GIT_LFS_SKIP_SMUDGE", "https://example.test/acme/tool.git", "")]
    public async Task AnUnattendedGitNeverPromptsAndFetchesLfsFiles(string variable, string url, string expected)
    {
        using var folder = new TempFolder();
        using var env = new EnvScope(("GIT_SSH_COMMAND", null), ("GIT_SSH", null), ("GIT_LFS_SKIP_SMUDGE", "1"));
        string git = LocalGitRepository.EchoingGit(folder, variable, folder["seen"]);

        using (PackageSources.Unattended())
            await new GitClient(git).ListTagsAsync(url, CancellationToken.None);

        Assert.Equal($"[{expected}]", File.ReadLines(folder["seen"]).Last().Trim());
    }

    [Fact]
    public async Task TheSshCheckAndGitRunInTheSameFolder()
    {
        using var folder = new TempFolder();
        using var env = new EnvScope(("GIT_SSH_COMMAND", null), ("GIT_SSH", null));
        string git = LocalGitRepository.FakeGit(folder, $"echo %CD%>>\"{folder["seen"]}\"", $"pwd >> '{folder["seen"]}'");

        await new GitClient(git).ListTagsAsync("https://example.test/acme/tool.git", CancellationToken.None);

        string[] folders = File.ReadAllLines(folder["seen"]);
        Assert.Equal(2, folders.Length);
        Assert.Equal(folders[0], folders[1]);
    }

    [Fact]
    public async Task AHelperHoldingThePipesDoesNotHoldUpGit()
    {
        using var folder = new TempFolder();
        string git = LocalGitRepository.FakeGit(folder, "start /b ping -n 40 127.0.0.1 >nul\r\necho abc", "sleep 40 &\necho abc");

        TimeSpan grace = GitClient.s_pipeGrace;
        GitClient.s_pipeGrace = TimeSpan.FromMilliseconds(200);
        try
        {
            Task run = new GitClient(git).ResolveCommitAsync("https://gitlab.com/acme/tool.git", null, CancellationToken.None);
            await run.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        }
        catch (PackageException) { }
        finally { GitClient.s_pipeGrace = grace; }
    }

    [Fact]
    public void ArchivesOfOneCheckoutAreTheSameBytesWhateverTheFileTimes()
    {
        using var repo = new TempFolder();
        Directory.CreateDirectory(repo["b"]);
        File.WriteAllText(repo["package.json"], "{}");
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

    [Fact]
    public async Task ArchivesAreTheSameBytesWhateverTheUsersLineEndingSettings()
    {
        SkipWithoutGit();
        using var repo = new LocalGitRepository();
        string commit = repo.Commit(new() { ["package.json"] = "{}\n", ["a.cs"] = "class A {}\nclass B {}\n" });

        async Task<byte[]> Archive(string autocrlf)
        {
            using var env = new EnvScope(("GIT_CONFIG_COUNT", "1"), ("GIT_CONFIG_KEY_0", "core.autocrlf"), ("GIT_CONFIG_VALUE_0", autocrlf));
            using var stream = new MemoryStream();
            await new GitClient { FetchSingleCommits = false }.DownloadArchiveAsync(repo.Url, commit, stream, null, null, CancellationToken.None);
            return stream.ToArray();
        }

        Assert.Equal(await Archive("false"), await Archive("true"));
    }

    [Fact]
    public async Task AnInheritedGitDirIsIgnored()
    {
        SkipWithoutGit();
        using var bystander = new LocalGitRepository();
        string head = bystander.Commit(new() { ["keep.txt"] = "mine" });
        using var repo = new LocalGitRepository();
        string commit = repo.Commit(new() { ["package.json"] = "{}" });

        using (new EnvScope(("GIT_DIR", Path.Combine(bystander.Folder, ".git"))))
            (await DownloadAsync(new GitClient { GitHubToken = null }, repo, commit)).Dispose();

        Assert.Equal(head, bystander.Head);
    }

    [Fact]
    public async Task ARepositoryNamedBySha256CanBeDownloaded()
    {
        Assert.SkipUnless(LocalGitRepository.GitSupportsSha256(), "git cannot make SHA-256 repositories.");
        using var repo = new LocalGitRepository(objectFormat: "sha256");
        string commit = repo.Commit(new() { ["Tools/package.json"] = "{}", ["Tools/a.cs"] = "class A {}" });
        Assert.Equal(64, commit.Length);
        var git = new GitClient { FetchSingleCommits = false, GitHubToken = null };

        Assert.Equal(["Tools"], await git.ListPackageFoldersAsync(repo.Url, commit, TestContext.Current.CancellationToken));

        using ZipArchive zip = await DownloadAsync(git, repo, commit);
        Assert.Equal(commit, zip.Comment);
        Assert.Contains(zip.Entries, e => e.FullName == "package/Tools/a.cs");
    }

    [Fact]
    public async Task ArchivesLeaveOutExportIgnoredFilesAsGitHubDoes()
    {
        SkipWithoutGit();
        using var repo = new LocalGitRepository();
        string commit = repo.Commit(new() { ["package.json"] = "{}", [".gitattributes"] = "Tests/** export-ignore\n", ["Tests/T.cs"] = "class T {}", ["Runtime/R.cs"] = "class R {}" });

        using ZipArchive zip = await DownloadAsync(new GitClient { FetchSingleCommits = false }, repo, commit);

        Assert.Contains(zip.Entries, e => e.FullName == "package/Runtime/R.cs");
        Assert.DoesNotContain(zip.Entries, e => e.FullName == "package/Tests/T.cs");
    }

    [Fact]
    public async Task AnUnusableCacheFolderFallsBackToOneOfItsOwn()
    {
        using var root = new TempFolder();
        string file = root["file"];
        File.WriteAllText(file, "");
        using var env = new EnvScope((PackageCache.EnvironmentVariable, file));

        string folder = PackageCache.PrivateFolder("git", "outside");

        Assert.True(Directory.Exists(folder));
        Assert.False(folder.StartsWith(file, StringComparison.OrdinalIgnoreCase));
        if (LocalGitRepository.GitIsInstalled()) Assert.True(await new GitClient().IsAvailableAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void LeftoverCheckoutsAreSweptButNotTheSharedFolder()
    {
        using var root = new TempFolder();
        using var env = new EnvScope((PackageCache.EnvironmentVariable, root));
        string old = PackageCache.PrivateFolder("git", Guid.NewGuid().ToString("N"));
        File.WriteAllText(Path.Combine(old, "left.txt"), "");
        string outside = PackageCache.PrivateFolder("git", "outside");
        foreach (string folder in new[] { old, outside }) Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddDays(-2));
        string fresh = GitClient.NewWorkFolder();

        GitClient.DeleteOldWorkFolders();

        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(outside));
        Assert.True(Directory.Exists(fresh));
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void PrivateFoldersAreOpenOnlyToTheUserOnWindows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Access rules are Windows only.");
        using var root = new TempFolder();
        using var env = new EnvScope((PackageCache.EnvironmentVariable, root));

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
}
