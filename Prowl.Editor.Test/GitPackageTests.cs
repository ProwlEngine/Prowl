// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>
/// Packages fetched with the git command line: real repositories on disk, reached by file:// as any server is reached
/// by https:// or ssh://, github.com's included once git is installed. Skipped where git isn't installed.
/// </summary>
public sealed class GitPackageTests : EditorTestHarness
{
    private readonly FakePackageServer _server = new();
    private readonly TestPackageHost _host = new();
    private readonly PackageManager _manager;
    private readonly List<LocalGitRepository> _repositories = [];
    private readonly List<string> _folders = [];
    private static readonly bool s_hasGit = LocalGitRepository.GitIsInstalled();

    public GitPackageTests()
    {
        var http = new HttpClient(_server);
        _manager = PackageManager.Attach(Project, _host,
            new GitHubClient(http, token: null, FakePackageServer.ApiBase, FakePackageServer.CodeloadBase),
            new NuGetClient(http, FakePackageServer.NuGetIndex), restoreMissing: false);
    }

    public override void Dispose()
    {
        PackageManager.Detach();
        if (Directory.Exists(_manager.InstallRoot)) PackageFiles.SetReadOnly(_manager.InstallRoot, false);
        foreach (LocalGitRepository repository in _repositories) repository.Dispose();
        foreach (string folder in _folders)
        {
            try { PackageFiles.DeleteDirectory(folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        base.Dispose();
    }

    private LocalGitRepository NewRepository(string? folder = null)
    {
        var repository = new LocalGitRepository(folder);
        _repositories.Add(repository);
        return repository;
    }

    // A folder standing in for github.com: owner/repo.git inside it is what git fetches for github.com/owner/repo.
    private string NewGitHub()
    {
        string folder = Path.Combine(Path.GetTempPath(), "prowl-github-test-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(folder);
        _folders.Add(folder);
        return folder;
    }

    private PackageManager AttachWith(GitClient git, HttpMessageHandler? github = null)
    {
        var http = new HttpClient(_server);
        return PackageManager.Attach(Project, _host,
            new GitHubClient(github != null ? new HttpClient(github) : http, token: null, FakePackageServer.ApiBase, FakePackageServer.CodeloadBase),
            new NuGetClient(http, FakePackageServer.NuGetIndex), restoreMissing: false, git: git);
    }

    private static PackageOperation Run(PackageOperation operation)
    {
        Assert.True(operation.Completion.Wait(TimeSpan.FromSeconds(120)), $"'{operation.Title}' did not finish.");
        Assert.True(operation.State == PackageOperationState.Succeeded, $"'{operation.Title}' {operation.State}: {operation.Error}");
        return operation;
    }

    private string PackageFile(string name, string relative) => Path.Combine(_manager.InstallRoot, name, relative);

    private static string PackageJson(string version)
        => $$"""{ "name": "com.acme.gittool", "displayName": "Git Tool", "version": "{{version}}" }""";

    [Fact]
    public void APackageFromAnyGitRepositoryInstallsPinnedToACommit()
    {
        if (!s_hasGit) return;
        LocalGitRepository repo = NewRepository();
        string commit = repo.Commit(new()
        {
            ["package.json"] = PackageJson("1.0.0"),
            ["Runtime/Tool.cs"] = "public class Tool {}",
            [".github/ci.yml"] = "ignored",
        });

        PackageOperation op = Run(_manager.AddFromGitHub(repo.Url));

        Assert.Equal("com.acme.gittool", op.InstalledName);
        Assert.Equal("public class Tool {}", File.ReadAllText(PackageFile("com.acme.gittool", "Runtime/Tool.cs")));
        Assert.False(Directory.Exists(PackageFile("com.acme.gittool", ".github")));
        Assert.False(Directory.Exists(PackageFile("com.acme.gittool", ".git")));

        // The manifest keeps the address as git reads it, and the lock file the commit installed.
        Assert.Equal(repo.Url, ProjectManifest.Load(_manager.ManifestPath).Dependencies["com.acme.gittool"]);
        Assert.Equal(commit, PackageLock.Load(_manager.LockPath).Packages["com.acme.gittool"].Commit);

        InstalledPackage package = _manager.Find("com.acme.gittool")!;
        Assert.Equal(PackageSource.GitHub, package.Source);
        Assert.False(package.GitHub!.Value.IsGitHub);
        Assert.True(package.IsLocked);
        Assert.Equal("1.0.0", package.Version);
    }

    [Fact]
    public async Task AGitPackagePinnedToATagIsOfferedTheNewerTag()
    {
        if (!s_hasGit) return;
        LocalGitRepository repo = NewRepository();
        string first = repo.Commit(new() { ["package.json"] = PackageJson("1.0.0"), ["Runtime/Tool.cs"] = "// one" });
        repo.Tag("v1.0.0", annotated: true);
        string second = repo.Commit(new() { ["package.json"] = PackageJson("1.1.0"), ["Runtime/Tool.cs"] = "// two" });
        repo.Tag("v1.1.0", annotated: false);

        // An annotated tag is followed to its commit.
        Run(_manager.AddFromGitHub(repo.Url + "#v1.0.0"));
        Assert.Equal(first, PackageLock.Load(_manager.LockPath).Packages["com.acme.gittool"].Commit);
        Assert.Equal("// one", File.ReadAllText(PackageFile("com.acme.gittool", "Runtime/Tool.cs")));

        await _manager.CheckForUpdatesAsync();
        PackageStatus status = _manager.StatusOf("com.acme.gittool");
        Assert.Null(status.UpdateCheckError);
        Assert.True(status.UpdateAvailable);
        Assert.Equal("v1.1.0", status.LatestVersion);
        Assert.Contains("v1.0.0", status.AvailableVersions);

        Run(_manager.ChangeVersion("com.acme.gittool", "v1.1.0"));
        Assert.Equal(second, PackageLock.Load(_manager.LockPath).Packages["com.acme.gittool"].Commit);
        Assert.Equal("// two", File.ReadAllText(PackageFile("com.acme.gittool", "Runtime/Tool.cs")));
    }

    [Fact]
    public async Task AGitPackageFollowingABranchUpdatesToItsNewestCommit_AndRestoresThePinnedOne()
    {
        if (!s_hasGit) return;
        LocalGitRepository repo = NewRepository();
        string first = repo.Commit(new() { ["package.json"] = PackageJson("1.0.0"), ["Runtime/Tool.cs"] = "// one" });
        Run(_manager.AddFromGitHub(repo.Url));

        string second = repo.Commit(new() { ["Runtime/Tool.cs"] = "// two" });
        await _manager.CheckForUpdatesAsync();
        Assert.True(_manager.StatusOf("com.acme.gittool").UpdateAvailable);

        Run(_manager.ChangeVersion("com.acme.gittool", null));
        Assert.Equal(second, PackageLock.Load(_manager.LockPath).Packages["com.acme.gittool"].Commit);
        Assert.Equal("// two", File.ReadAllText(PackageFile("com.acme.gittool", "Runtime/Tool.cs")));

        // A fresh clone of the project restores the commit the lock file pins, though the branch has moved on since.
        repo.Commit(new() { ["Runtime/Tool.cs"] = "// three" });
        PackageManagerTests.DeletePackageFolders(_manager);
        _manager.Reload();
        Run(_manager.RestoreMissing());
        Assert.Equal("// two", File.ReadAllText(PackageFile("com.acme.gittool", "Runtime/Tool.cs")));
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void AServerThatWontHandOutOneCommitHasItsBranchesFetched_AndACommitGoneFromThemSaysSo()
    {
        if (!s_hasGit) return;
        var http = new HttpClient(_server);
        PackageManager manager = PackageManager.Attach(Project, _host,
            new GitHubClient(http, token: null, FakePackageServer.ApiBase, FakePackageServer.CodeloadBase),
            new NuGetClient(http, FakePackageServer.NuGetIndex), restoreMissing: false,
            git: new GitClient { FetchSingleCommits = false });

        LocalGitRepository repo = NewRepository();
        string first = repo.Commit(new() { ["package.json"] = PackageJson("1.0.0"), ["Runtime/Tool.cs"] = "// one" });
        string second = repo.Commit(new() { ["Runtime/Tool.cs"] = "// two" });

        // A commit some branch has comes down with the branches.
        Run(manager.AddFromGitHub($"{repo.Url}#{first}"));
        Assert.Equal("// one", File.ReadAllText(PackageFile("com.acme.gittool", "Runtime/Tool.cs")));

        // One rewritten out of every branch can't be found that way, and the failure says why.
        Run(manager.ChangeVersion("com.acme.gittool", second));
        repo.ResetTo(first);
        PackageManagerTests.DeletePackageFolders(manager);
        manager.Reload();
        PackageOperation restore = manager.RestoreMissing();
        Assert.True(restore.Completion.Wait(TimeSpan.FromSeconds(120)));
        Assert.Equal(PackageOperationState.Failed, restore.State);
        Assert.Contains("rewritten or removed", restore.Error);
    }

    [Fact]
    public void AGitPackageInASubfolderIsInstalledFromThatFolder()
    {
        if (!s_hasGit) return;
        LocalGitRepository repo = NewRepository();
        repo.Commit(new()
        {
            ["README.md"] = "the repository's own",
            ["Packages/tool/package.json"] = PackageJson("2.0.0"),
            ["Packages/tool/Runtime/Tool.cs"] = "// in the folder",
        });

        Run(_manager.AddFromGitHub(repo.Url + "?path=Packages/tool"));

        Assert.Equal("// in the folder", File.ReadAllText(PackageFile("com.acme.gittool", "Runtime/Tool.cs")));
        Assert.False(File.Exists(PackageFile("com.acme.gittool", "README.md")));
    }

    [Fact]
    public void ARepositoryGitCantReadFailsWithGitsReason()
    {
        if (!s_hasGit) return;
        string missing = new Uri(Path.Combine(Path.GetTempPath(), "prowl-no-such-repo-" + Guid.NewGuid().ToString("N"))).AbsoluteUri;

        PackageOperation op = _manager.AddFromGitHub(missing);
        Assert.True(op.Completion.Wait(TimeSpan.FromSeconds(60)));
        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Contains("git couldn't read", op.Error);
        Assert.False(Directory.Exists(_manager.InstallRoot) && Directory.EnumerateFileSystemEntries(_manager.InstallRoot).Any());
    }

    [Fact]
    public async Task APackageFromGitHubIsFetchedWithGit_SoGitHubsApiAndItsLimitArentUsed()
    {
        if (!s_hasGit) return;
        string github = NewGitHub();
        LocalGitRepository repo = NewRepository(Path.Combine(github, "acme", "tool.git"));
        string first = repo.Commit(new() { ["package.json"] = PackageJson("1.0.0"), ["Runtime/Tool.cs"] = "// one" });
        var asked = new List<string>();
        _server.OnRequest = url => { lock (asked) asked.Add(url); };
        PackageManager manager = AttachWith(new GitClient { GitHubBase = new Uri(github).AbsoluteUri.TrimEnd('/') + "/" });

        Run(manager.AddFromGitHub("acme/tool"));

        Assert.True(manager.GitHubThroughGit);
        Assert.Equal("// one", File.ReadAllText(PackageFile("com.acme.gittool", "Runtime/Tool.cs")));
        Assert.Equal(first, PackageLock.Load(manager.LockPath).Packages["com.acme.gittool"].Commit);
        Assert.True(manager.Find("com.acme.gittool")!.GitHub!.Value.IsGitHub); // still a GitHub package, whatever fetched it

        // Updates are looked for with git too.
        repo.Commit(new() { ["Runtime/Tool.cs"] = "// two" });
        await manager.CheckForUpdatesAsync();
        PackageStatus status = manager.StatusOf("com.acme.gittool");
        Assert.Null(status.UpdateCheckError);
        Assert.True(status.UpdateAvailable);
        Assert.Empty(asked);
    }

    [Fact]
    public void WhenGitCantReachGitHubItsApiIsUsedInstead_AndFromThenOn()
    {
        if (!s_hasGit) return;
        string commit = _server.Commit("acme/tool", "main", new() { ["package.json"] = PackageJson("1.0.0"), ["Runtime/Tool.cs"] = "// from the API" });
        // Nothing listens there, as when a proxy or firewall stands between git and github.com.
        PackageManager manager = AttachWith(new GitClient { GitHubBase = $"http://127.0.0.1:{UnusedPort()}/" });

        Run(manager.AddFromGitHub("acme/tool"));

        Assert.Equal("// from the API", File.ReadAllText(PackageFile("com.acme.gittool", "Runtime/Tool.cs")));
        Assert.Equal(commit, PackageLock.Load(manager.LockPath).Packages["com.acme.gittool"].Commit);
        Assert.False(manager.GitHubThroughGit);
    }

    [Fact]
    public void WithoutGitGitHubsApiIsUsed_AndItsRateLimitSaysInstallingGitGetsPastIt()
    {
        PackageManager manager = AttachWith(new GitClient("prowl-no-such-git-program"), new RateLimitedGitHub());

        PackageOperation op = manager.AddFromGitHub("acme/tool");
        Assert.True(op.Completion.Wait(TimeSpan.FromSeconds(60)));

        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Contains("rate limit", op.Error);
        Assert.Contains("install git", op.Error);
        Assert.False(manager.GitHubThroughGit);
    }

    [Fact]
    public async Task AGitHubTokenIsSentByGitToGitHubsAddress()
    {
        if (!s_hasGit) return;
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

        string sent = await request.WaitAsync(TimeSpan.FromSeconds(30));
        string expected = Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:secret-token"));
        Assert.Contains($"authorization: basic {expected}", sent, StringComparison.OrdinalIgnoreCase);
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

    private static int UnusedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    // GitHub's API with its rate limit used up, as it answers then.
    private sealed class RateLimitedGitHub : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"message\":\"API rate limit exceeded\"}") };
            response.Headers.Add("x-ratelimit-remaining", "0");
            response.Headers.Add("x-ratelimit-reset", DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds().ToString());
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task WithoutGitInstalledTheMessageSaysToInstallIt()
    {
        var client = new GitClient("prowl-no-such-git-program");
        PackageException ex = await Assert.ThrowsAsync<PackageException>(() => client.ResolveCommitAsync("https://gitlab.com/acme/tool.git", null, CancellationToken.None));
        Assert.Contains("git-scm.com", ex.Message);
        Assert.False(await client.IsAvailableAsync());
    }
}

/// <summary>A git repository in a temporary folder, committed to with the git command line.</summary>
internal sealed class LocalGitRepository : IDisposable
{
    public string Folder { get; }

    /// <summary>Its address, as a package spec names it.</summary>
    public string Url => new Uri(Folder).AbsoluteUri;

    /// <param name="folder">Where to make it; a new temporary folder by default.</param>
    public LocalGitRepository(string? folder = null)
    {
        Folder = folder ?? Path.Combine(Path.GetTempPath(), "prowl-git-test-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(Folder);
        Git("init", "--quiet", "--initial-branch=main");
    }

    /// <summary>Writes <paramref name="files"/> (relative path to content) and commits them. Returns the commit.</summary>
    public string Commit(Dictionary<string, string> files)
    {
        foreach ((string relative, string content) in files)
        {
            string path = Path.Combine(Folder, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
        Git("add", "--all");
        Git("commit", "--quiet", "--message", "change");
        return Git("rev-parse", "HEAD").Trim();
    }

    /// <summary>Moves the branch back to <paramref name="commit"/>, leaving the commits after it on no branch.</summary>
    public void ResetTo(string commit) => Git("reset", "--quiet", "--hard", commit);

    public void Tag(string name, bool annotated)
    {
        if (annotated) Git("tag", "--annotate", name, "--message", name);
        else Git("tag", name);
    }

    public static bool GitIsInstalled()
    {
        try { return RunGit(Path.GetTempPath(), "--version").Exit == 0; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private string Git(params string[] args)
    {
        (int exit, string output, string error) = RunGit(Folder, args);
        if (exit != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {error}");
        return output;
    }

    // An identity and settings of its own, so the user's git config (signing, hooks, a default branch) plays no part.
    private static (int Exit, string Output, string Error) RunGit(string folder, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string setting in new[] { "user.name=Prowl Tests", "user.email=tests@prowl.invalid", "commit.gpgsign=false", "tag.gpgsign=false", "core.autocrlf=false" })
        {
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(setting);
        }
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using Process process = Process.Start(start)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output, error.Result);
    }

    public void Dispose()
    {
        try { PackageFiles.DeleteDirectory(Folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
