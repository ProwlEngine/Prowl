// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.IO.Compression;
using System.Net;
using System.Text;

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>Git and GitHub sources against real repositories on disk, reached by file:// as any server is by https://. Skipped where git is missing.</summary>
[Collection("Packages")]
public sealed class GitSourceTests : IDisposable
{
    private static readonly bool s_hasGit = LocalGitRepository.GitIsInstalled();
    private readonly PackageTestBed _bed = new();
    private readonly List<LocalGitRepository> _repos = [];
    private readonly List<string> _folders = [];

    public GitSourceTests() => UseGit(new GitClient());

    public void Dispose()
    {
        _bed.Dispose();
        foreach (LocalGitRepository r in _repos) r.Dispose();
        foreach (string f in _folders)
        {
            try { PackageFiles.DeleteDirectory(f); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void UseGit(GitClient git) => PackageSources.Register(new GitSource(git));

    private LocalGitRepository NewRepo(string? folder = null)
    {
        var repo = new LocalGitRepository(folder);
        _repos.Add(repo);
        return repo;
    }

    private static string Json(string version) => $$"""{ "name": "com.acme.gittool", "version": "{{version}}" }""";
    private PackageOperation Run(PackageOperation op) => PackageTestBed.Run(op);
    private string Lock(string field = "Resolved") => PackageLock.Load(_bed.Layout.LockPath).Packages["com.acme.gittool"].Resolved;

    [Fact]
    public void InstallPinsTheCommitAndLeavesHiddenFilesOut()
    {
        if (!s_hasGit) return;
        LocalGitRepository repo = NewRepo();
        string commit = repo.Commit(new() { ["package.json"] = Json("1.0.0"), ["Runtime/Tool.cs"] = "// one", [".github/ci.yml"] = "x" });

        Run(_bed.Manager.Add("git:" + repo.Url));

        Assert.Equal(commit, Lock());
        Assert.Equal("// one", File.ReadAllText(_bed.FileOf("com.acme.gittool", "Runtime/Tool.cs")));
        Assert.False(Directory.Exists(_bed.FileOf("com.acme.gittool", ".github")));
        Assert.Equal(FolderState.Ok, _bed.Manager.Find("com.acme.gittool")!.State);
    }

    [Fact]
    public async Task TagPinnedPackageIsOfferedTheNewerTagAndMovesToIt()
    {
        if (!s_hasGit) return;
        LocalGitRepository repo = NewRepo();
        string first = repo.Commit(new() { ["package.json"] = Json("1.0.0"), ["Runtime/Tool.cs"] = "// one" });
        repo.Tag("v1.0.0", annotated: true);
        string second = repo.Commit(new() { ["package.json"] = Json("1.1.0"), ["Runtime/Tool.cs"] = "// two" });
        repo.Tag("v1.1.0", annotated: false);

        Run(_bed.Manager.Add("git:" + repo.Url, "v1.0.0"));
        Assert.Equal(first, Lock());

        await _bed.Manager.CheckForUpdatesAsync(cancel: TestContext.Current.CancellationToken);
        PackageStatus status = _bed.Manager.StatusOf("com.acme.gittool");
        Assert.True(status.UpdateAvailable);
        Assert.Equal("v1.1.0", status.LatestVersion);

        Run(_bed.Manager.ChangeVersion("com.acme.gittool", "v1.1.0"));
        Assert.Equal(second, Lock());
    }

    [Fact]
    public void RestoreUsesThePinnedCommitAfterTheBranchMovesOn()
    {
        if (!s_hasGit) return;
        LocalGitRepository repo = NewRepo();
        string first = repo.Commit(new() { ["package.json"] = Json("1.0.0"), ["Runtime/Tool.cs"] = "// one" });
        Run(_bed.Manager.Add("git:" + repo.Url));
        repo.Commit(new() { ["Runtime/Tool.cs"] = "// two" });

        PackageFiles.DeleteDirectory(_bed.Layout.FolderOf("com.acme.gittool"));
        Directory.Delete(Path.Combine(_bed.Root, "cache"), true);
        _bed.Manager.Reload();
        Run(_bed.Manager.RestoreMissing());

        Assert.Equal("// one", File.ReadAllText(_bed.FileOf("com.acme.gittool", "Runtime/Tool.cs")));
        Assert.Equal(first, Lock());
    }

    [Fact]
    public void LfsFileInstallsWithItsContentNotItsPointer()
    {
        if (!LocalGitRepository.GitLfsIsInstalled()) return;
        LocalGitRepository repo = NewRepo();
        repo.Commit(new() { [".gitattributes"] = "*.bin filter=lfs diff=lfs merge=lfs -text\n", ["package.json"] = Json("1.0.0"), ["Data/blob.bin"] = "real content" });

        Run(_bed.Manager.Add("git:" + repo.Url));

        Assert.Equal("real content", File.ReadAllText(_bed.FileOf("com.acme.gittool", "Data/blob.bin")));
    }

    [Fact]
    public void FilesMarkedExportIgnoreAreLeftOutAsInAGitHubDownload()
    {
        if (!s_hasGit) return;
        LocalGitRepository repo = NewRepo();
        repo.Commit(new() { [".gitattributes"] = "secret.txt export-ignore\n", ["package.json"] = Json("1.0.0"), ["secret.txt"] = "x" });

        Run(_bed.Manager.Add("git:" + repo.Url));

        Assert.False(File.Exists(_bed.FileOf("com.acme.gittool", "secret.txt")));
    }

    [Fact]
    public void PullRequestRefInstallsFromAServerThatWontServeOneCommit()
    {
        if (!s_hasGit) return;
        UseGit(new GitClient { FetchSingleCommits = false });
        LocalGitRepository repo = NewRepo();
        string main = repo.Commit(new() { ["package.json"] = Json("1.0.0") });
        string pull = repo.Commit(new() { ["Runtime/Tool.cs"] = "// pull" });
        repo.SetRef("refs/pull/1/head", pull);
        repo.ResetTo(main);

        Run(_bed.Manager.Add("git:" + repo.Url + "#refs/pull/1/head"));

        Assert.Equal(pull, Lock());
    }

    [Fact]
    public void LocalPathWithAHashInItInstalls()
    {
        if (!s_hasGit) return;
        string parent = Path.Combine(Path.GetTempPath(), "prowl-git-test-" + Guid.NewGuid().ToString("N")[..12]);
        _folders.Add(parent);
        LocalGitRepository repo = NewRepo(Path.Combine(parent, "C#tool"));
        repo.Commit(new() { ["package.json"] = Json("1.0.0") });

        Run(_bed.Manager.Add("git:" + repo.Folder));

        Assert.True(File.Exists(_bed.FileOf("com.acme.gittool", "package.json")));
    }

    [Theory]
    [InlineData("git:git@github.com:me/r.git", "git:git@github.com:me/r.git", null)]
    [InlineData("git:ssh://git@github.com/me/r.git", "git:git@github.com:me/r.git", null)]
    [InlineData("git:https://github.com/o/r/tree/main/My%20Tool", "git:https://github.com/o/r.git?path=My%20Tool", "main")]
    [InlineData("git:https://gitlab.com/g/r/-/tree/main/Pkg", "git:https://gitlab.com/g/r?path=Pkg", "main")]
    [InlineData("git:https://user@bitbucket.org/team/repo.git", "git:https://user@bitbucket.org/team/repo.git", null)]
    [InlineData("git:https://user:pw@bitbucket.org/team/repo.git", null, null)]
    [InlineData("git:https://gitlab.com/G/r?path=Packages/Tool", "git:https://gitlab.com/G/r?path=Packages/Tool", null, "gitlab.com/g/r?path=Packages/Tool")]
    [InlineData("git:https://gitlab.com/g/r#HEAD", "git:https://gitlab.com/g/r", null)]
    [InlineData("git:https://gitlab.com/g/r#@", null, null)]
    [InlineData("git:https://gitlab.com/g/r#.hidden", null, null)]
    [InlineData("git:https://gitlab.com/g/r?path=.tools/pkg", null, null)]
    public void AddressesAreReadAsWritten(string spec, string? normalized, string? reference, string? identity = null)
    {
        var source = new GitSource();
        if (normalized == null)
        {
            Assert.Throws<PackageException>(() => source.Normalize(spec));
            return;
        }
        Assert.Equal(normalized, source.Normalize(spec));
        Assert.Equal(reference, source.VersionIn(spec));
        if (identity != null) Assert.Equal(identity, source.Identity(spec));
    }

    [Fact]
    public async Task ServerThatWontServeOneCommitHasBranchesFetchedAndAGoneCommitSaysSo()
    {
        if (!s_hasGit) return;
        UseGit(new GitClient { FetchSingleCommits = false });
        LocalGitRepository repo = NewRepo();
        string first = repo.Commit(new() { ["package.json"] = Json("1.0.0"), ["Runtime/Tool.cs"] = "// one" });
        string second = repo.Commit(new() { ["Runtime/Tool.cs"] = "// two" });

        Run(_bed.Manager.Add("git:" + repo.Url, first));
        Run(_bed.Manager.ChangeVersion("com.acme.gittool", second));
        repo.ResetTo(first);
        PackageFiles.DeleteDirectory(_bed.Layout.FolderOf("com.acme.gittool"));
        Directory.Delete(Path.Combine(_bed.Root, "cache"), true);
        _bed.Manager.Reload();

        PackageOperation restore = _bed.Manager.RestoreMissing();
        await restore.Completion.WaitAsync(TimeSpan.FromSeconds(120), TestContext.Current.CancellationToken);
        Assert.Equal(PackageOperationState.Failed, restore.State);
        Assert.Contains("rewritten or removed", restore.Error);
    }

    [Fact]
    public async Task RepositoryWithoutAPackageFileFailsWithAClearMessage()
    {
        if (!s_hasGit) return;
        LocalGitRepository repo = NewRepo();
        repo.Commit(new() { ["Assets/Scripts/Thing.cs"] = "// not a package", ["Assets/Deep/A/B/c.txt"] = "x" });

        PackageOperation op = _bed.Manager.Add("git:" + repo.Url);
        await op.Completion.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Contains("not a Prowl package", op.Error);
        Assert.DoesNotContain("PackageStaging", op.Error);
    }

    [Fact]
    public async Task UnityStylePackageFileIsRefusedAsNotAProwlPackage()
    {
        if (!s_hasGit) return;
        LocalGitRepository repo = NewRepo();
        repo.Commit(new() { ["package.json"] = """{ "name": "com.acme.unitytool", "version": "1.0.0", "unity": "2021.3", "dependencies": { "com.unity.textmeshpro": "3.0.6" } }""", ["Runtime/A.cs"] = "// a" });

        PackageOperation op = _bed.Manager.Add("git:" + repo.Url);
        await op.Completion.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Contains("not a Prowl package", op.Error);
    }

    [Fact]
    public async Task EditOutsideTheEditorIsFoundDiscardedAndRestoredOffline()
    {
        if (!s_hasGit) return;
        LocalGitRepository repo = NewRepo();
        repo.Commit(new() { ["package.json"] = Json("1.0.0"), ["Runtime/Tool.cs"] = "// one" });
        Run(_bed.Manager.Add("git:" + repo.Url));

        string file = _bed.FileOf("com.acme.gittool", "Runtime/Tool.cs");
        File.WriteAllText(file, "// edited");
        await _bed.Manager.CheckAsync(TestContext.Current.CancellationToken);
        Assert.Equal(FolderState.Modified, _bed.Manager.Find("com.acme.gittool")!.State);

        Run(_bed.Manager.DiscardChanges("com.acme.gittool"));
        Assert.Equal("// one", File.ReadAllText(file));

        // The repository is gone, so only the cache can restore it.
        PackageFiles.DeleteDirectory(repo.Folder);
        PackageFiles.DeleteDirectory(_bed.Layout.FolderOf("com.acme.gittool"));
        _bed.Manager.Reload();
        Run(_bed.Manager.RestoreMissing());
        Assert.Equal("// one", File.ReadAllText(file));
    }

    [Fact]
    public async Task UncachedPackageStaysMissingWhileOthersRestoreFromTheCache()
    {
        PackageSources.Providers.Set([.. PackageSources.Providers.Enabled, "fake"]);
        var fake = new FakePackageSource();
        PackageSources.Register(fake);
        foreach (string n in new[] { "com.a.one", "com.a.two" })
            fake.Publish(n, "1.0.0", new() { ["package.json"] = $"{{\"name\":\"{n}\",\"version\":\"1.0.0\"}}" });
        Run(_bed.Manager.Add("fake:com.a.one", "1.0.0"));
        Run(_bed.Manager.Add("fake:com.a.two", "1.0.0"));
        Directory.Delete(_bed.Layout.FolderOf("com.a.one"), true);
        Directory.Delete(_bed.Layout.FolderOf("com.a.two"), true);
        // Only the first is evicted from the cache; the network is off.
        PackageLockEntry two = PackageLock.Load(_bed.Layout.LockPath).Packages["com.a.two"];
        foreach (string f in Directory.GetFiles(Path.Combine(_bed.Root, "cache", "archives")))
            if (Path.GetFileNameWithoutExtension(f) == two.ArchiveHash!.Replace("sha256:", "")) File.Delete(f);
        fake.Offline = true;
        _bed.Manager.Reload();

        PackageOperation op = _bed.Manager.RestoreMissing();
        await op.Completion.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);

        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Equal(FolderState.Ok, _bed.Manager.Find("com.a.one")!.State);
        Assert.Equal(FolderState.Missing, _bed.Manager.Find("com.a.two")!.State);
    }

    [Fact]
    public void SubfolderIsInstalledFromThatFolderOnly()
    {
        if (!s_hasGit) return;
        LocalGitRepository repo = NewRepo();
        repo.Commit(new()
        {
            ["README.md"] = "repository",
            ["Packages/tool/package.json"] = Json("2.0.0"),
            ["Packages/tool/Runtime/Tool.cs"] = "// in the folder",
        });

        Run(_bed.Manager.Add("git:" + repo.Url + "?path=Packages/tool"));

        Assert.Equal("// in the folder", File.ReadAllText(_bed.FileOf("com.acme.gittool", "Runtime/Tool.cs")));
        Assert.False(File.Exists(_bed.FileOf("com.acme.gittool", "README.md")));
    }

    [Fact]
    public async Task UnreadableRepositoryFailsWithGitsReasonAndInstallsNothing()
    {
        if (!s_hasGit) return;
        string missing = new Uri(Path.Combine(Path.GetTempPath(), "prowl-no-such-repo-" + Guid.NewGuid().ToString("N"))).AbsoluteUri;
        PackageOperation op = _bed.Manager.Add("git:" + missing);
        await op.Completion.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Contains("git couldn't read", op.Error);
        Assert.Empty(_bed.Manager.Packages);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public void GitHubFallsBackToGitWhenTheApiDeniesAccess(HttpStatusCode status)
    {
        if (!s_hasGit) return;
        string github = Path.Combine(Path.GetTempPath(), "prowl-github-test-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(github);
        _folders.Add(github);
        LocalGitRepository repo = NewRepo(Path.Combine(github, "acme", "tool.git"));
        string commit = repo.Commit(new() { ["package.json"] = Json("1.0.0"), ["Runtime/Tool.cs"] = "// private" });

        var api = new GitHubClient(new FakeGitHub(status), null, "http://api.test", "http://codeload.test");
        PackageSources.Register(new GitHubSource(api, new GitClient { GitHubBase = new Uri(github).AbsoluteUri.TrimEnd('/') + "/" }));

        Run(_bed.Manager.Add("github:acme/tool"));

        Assert.Equal(commit, Lock());
        Assert.Equal("github:acme/tool", PackageLock.Load(_bed.Layout.LockPath).Packages["com.acme.gittool"].Spec);
        Assert.Equal("// private", File.ReadAllText(_bed.FileOf("com.acme.gittool", "Runtime/Tool.cs")));
    }

    [Fact]
    public async Task AMistypedGitHubRepositoryKeepsGitHubsHint()
    {
        if (!s_hasGit) return;
        string github = Path.Combine(Path.GetTempPath(), "prowl-github-test-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(github);
        _folders.Add(github);
        var api = new GitHubClient(new FakeGitHub(HttpStatusCode.NotFound), null, "http://api.test", "http://codeload.test");
        PackageSources.Register(new GitHubSource(api, new GitClient { GitHubBase = new Uri(github).AbsoluteUri.TrimEnd('/') + "/" }));

        PackageOperation op = _bed.Manager.Add("github:acme/tpyo");
        await op.Completion.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);

        Assert.Contains("Check the spelling", op.Error);
    }

    [Fact]
    public void GitHubDownloadsThroughTheApiWhenItAnswers()
    {
        var api = new GitHubClient(new FakeGitHub(HttpStatusCode.OK), null, "http://api.test", "http://codeload.test");
        PackageSources.Register(new GitHubSource(api, new GitClient("prowl-no-such-git-program")));

        Run(_bed.Manager.Add("github:acme/tool@v1"));

        Assert.Equal(new string('a', 40), Lock());
        Assert.Equal("// from the api", File.ReadAllText(_bed.FileOf("com.acme.gittool", "Runtime/Tool.cs")));
    }

    [Fact]
    public void SameRepositoryThroughGitAndGitHubHasOneIdentity()
    {
        Assert.Equal(new GitHubSource().Identity("github:a/b"), new GitSource().Identity("git:https://github.com/a/b.git"));
        Assert.Equal(new GitHubSource().Identity("github:a/b"), new GitHubSource().Identity("github:A/B"));
    }

    [Fact]
    public async Task AddingTheSameRepositoryUnderAnotherSourceIsRefused()
    {
        var api = new GitHubClient(new FakeGitHub(HttpStatusCode.OK), null, "http://api.test", "http://codeload.test");
        PackageSources.Register(new GitHubSource(api, new GitClient("prowl-no-such-git-program")));
        Run(_bed.Manager.Add("github:acme/tool", "v1"));

        // The same package reached by a git: address would be refused before anything is fetched through git.
        PackageOperation op = _bed.Manager.Add("git:https://github.com/acme/tool.git", "v1");
        await op.Completion.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Contains("same repository", op.Error);
    }

    [Fact]
    public async Task SearchRateLimitLeavesOtherApiCallsAlone()
    {
        var api = new GitHubClient(new SearchLimited(), null, "http://api.test", "http://codeload.test");

        await Assert.ThrowsAsync<PackageRateLimitException>(() => api.SearchRepositoriesAsync("tool", 0, 10, CancellationToken.None));

        Assert.Equal(new string('a', 40), await api.ResolveCommitAsync("acme", "tool", "v1", CancellationToken.None));
    }

    private sealed class SearchLimited : HttpMessageHandler
    {
        private readonly FakeGitHub _rest = new(HttpStatusCode.OK);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!request.RequestUri!.AbsolutePath.Contains("/search/"))
                return new HttpMessageInvoker(_rest).SendAsync(request, cancellationToken);
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"message\":\"API rate limit exceeded\"}", null, "application/json") };
            response.Headers.Add("X-RateLimit-Remaining", "0");
            response.Headers.Add("X-RateLimit-Resource", "search");
            response.Headers.Add("X-RateLimit-Reset", DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds().ToString());
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task ReleasesStillListTagsThroughGitWhenTheApiIsRateLimited()
    {
        if (!s_hasGit) return;
        string github = Path.Combine(Path.GetTempPath(), "prowl-github-test-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(github);
        _folders.Add(github);
        LocalGitRepository repo = NewRepo(Path.Combine(github, "acme", "tool.git"));
        repo.Commit(new() { ["package.json"] = Json("1.0.0") });
        repo.Tag("v1.0.0", annotated: false);

        var api = new GitHubClient(new FakeGitHub(HttpStatusCode.TooManyRequests), null, "http://api.test", "http://codeload.test");
        var source = new GitHubSource(api, new GitClient { GitHubBase = new Uri(github).AbsoluteUri.TrimEnd('/') + "/" });

        IReadOnlyList<ReleaseInfo> releases = await source.ListReleasesAsync("github:acme/tool", CancellationToken.None);

        Assert.Contains(releases, r => r.Version == "v1.0.0");
    }

    [Fact]
    public async Task PackageFoldersAreListedThroughGitWhenTheApiDeniesAccess()
    {
        if (!s_hasGit) return;
        string github = Path.Combine(Path.GetTempPath(), "prowl-github-test-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(github);
        _folders.Add(github);
        LocalGitRepository repo = NewRepo(Path.Combine(github, "acme", "tool.git"));
        repo.Commit(new() { ["Packages/One/package.json"] = Json("1.0.0"), ["Packages/Two/package.json"] = Json("1.0.0"), ["README.md"] = "x" });

        var api = new GitHubClient(new FakeGitHub(HttpStatusCode.NotFound), null, "http://api.test", "http://codeload.test");
        var source = new GitHubSource(api, new GitClient { GitHubBase = new Uri(github).AbsoluteUri.TrimEnd('/') + "/" });

        Assert.Equal(["Packages/One", "Packages/Two"], await source.FindPackageFoldersAsync("github:acme/tool", null, CancellationToken.None));
    }

    [Fact]
    public async Task GitFallbackLeavesOutATokenTheApiSaidCannotReadTheRepository()
    {
        if (!OperatingSystem.IsWindows()) return;
        string script = Path.Combine(Path.GetTempPath(), "prowl-fakegit-" + Guid.NewGuid().ToString("N") + ".cmd");
        string seen = script + ".txt";
        File.WriteAllText(script, $"@echo off\r\necho [%GIT_CONFIG_KEY_0%]>>\"{seen}\"\r\nexit /b 0\r\n");
        try
        {
            var api = new GitHubClient(new FakeGitHub(HttpStatusCode.NotFound), "tok", "http://api.test", "http://codeload.test");
            var source = new GitHubSource(api, new GitClient(script) { GitHubBase = "https://github.test/", GitHubToken = "tok" });

            await source.ListVersionsAsync("github:acme/tool", CancellationToken.None);

            Assert.True(File.Exists(seen));
            Assert.DoesNotContain(File.ReadAllLines(seen), line => line.Contains("extraheader", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            File.Delete(script);
            if (File.Exists(seen)) File.Delete(seen);
        }
    }

    // Answers every request with one status and body.
    private sealed class Answer(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    [Fact]
    public async Task ATreeTooLargeToListFallsBackToGitWithTheToken()
    {
        string tree = $$"""{"sha":"{{new string('a', 40)}}","url":"http://api.test/t","tree":[{"path":"package.json","mode":"100644","type":"blob","sha":"{{new string('b', 40)}}","size":1,"url":"http://api.test/b"}],"truncated":true}""";
        var api = new GitHubClient(new Answer(HttpStatusCode.OK, tree), "token", "http://api.test", "http://codeload.test");
        var git = new GitClient { GitHubToken = "token" };
        var source = new GitHubSource(api, git);

        PackageException error = await Assert.ThrowsAnyAsync<PackageException>(() => api.ListPackageFoldersAsync("acme", "tool", null, CancellationToken.None));

        Assert.True(source.ShouldFallBack(error));
        Assert.Same(git, source.GitAfter(error));
    }

    [Fact]
    public async Task AMissingRefKeepsTheTokenButADeniedRepositoryDropsIt()
    {
        var git = new GitClient { GitHubToken = "token" };
        var missingRef = new GitHubClient(new Answer(HttpStatusCode.UnprocessableEntity, """{"message":"No commit found for SHA: v9"}"""), "token", "http://api.test", "http://codeload.test");
        PackageException noRef = await Assert.ThrowsAnyAsync<PackageException>(() => missingRef.ResolveCommitAsync("acme", "tool", "v9", CancellationToken.None));
        Assert.Same(git, new GitHubSource(missingRef, git).GitAfter(noRef));

        var denied = new GitHubClient(new Answer(HttpStatusCode.NotFound, """{"message":"Not Found"}"""), "token", "http://api.test", "http://codeload.test");
        PackageException noRepo = await Assert.ThrowsAnyAsync<PackageException>(() => denied.ResolveCommitAsync("acme", "tool", null, CancellationToken.None));
        Assert.NotSame(git, new GitHubSource(denied, git).GitAfter(noRepo));
    }

    // The API's limit used up, and codeload not knowing the repository.
    private sealed class LimitedApiPrivateRepository : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "codeload.test") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var limited = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"message":"Forbidden"}""", Encoding.UTF8, "application/json") };
            limited.Headers.Add("X-RateLimit-Remaining", "0");
            limited.Headers.Add("X-RateLimit-Reset", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
            return Task.FromResult(limited);
        }
    }

    [Fact]
    public async Task ACodeloadMissDuringTheRateLimitKeepsTheToken()
    {
        var git = new GitClient { GitHubToken = "token" };
        var api = new GitHubClient(new LimitedApiPrivateRepository(), "token", "http://api.test", "http://codeload.test");
        var source = new GitHubSource(api, git);
        await Assert.ThrowsAsync<PackageRateLimitException>(() => api.ResolveCommitAsync("acme", "tool", null, TestContext.Current.CancellationToken));

        using var archive = new MemoryStream();
        PackageException error = await Assert.ThrowsAnyAsync<PackageException>(
            () => api.DownloadArchiveAsync("acme", "tool", new string('a', 40), archive, null, TestContext.Current.CancellationToken));

        Assert.True(source.ShouldFallBack(error));
        Assert.Same(git, source.GitAfter(error));
    }

    // The API's limit used up, and codeload refusing the download.
    private sealed class LimitedApiForbiddenCodeload : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "codeload.test") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            var limited = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"message":"Forbidden"}""", Encoding.UTF8, "application/json") };
            limited.Headers.Add("X-RateLimit-Remaining", "0");
            limited.Headers.Add("X-RateLimit-Reset", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
            return Task.FromResult(limited);
        }
    }

    [Fact]
    public async Task ACodeloadDenialDuringTheRateLimitKeepsTheToken()
    {
        var git = new GitClient { GitHubToken = "token" };
        var api = new GitHubClient(new LimitedApiForbiddenCodeload(), "token", "http://api.test", "http://codeload.test");
        var source = new GitHubSource(api, git);
        await Assert.ThrowsAsync<PackageRateLimitException>(() => api.ResolveCommitAsync("acme", "tool", null, TestContext.Current.CancellationToken));

        using var archive = new MemoryStream();
        PackageException error = await Assert.ThrowsAnyAsync<PackageException>(
            () => api.DownloadArchiveAsync("acme", "tool", new string('a', 40), archive, null, TestContext.Current.CancellationToken));

        Assert.IsType<GitHubAccessException>(error);
        Assert.Same(git, source.GitAfter(error));
    }

    // GitHub as far as one repository goes: a commit id, and a zip with a wrapper folder.
    private sealed class FakeGitHub(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (status != HttpStatusCode.OK) return Task.FromResult(new HttpResponseMessage(status));
            string url = request.RequestUri!.ToString();
            if (url.Contains("/commits/"))
            {
                // As GitHub does: the bare id only for the sha media type, else the whole commit as JSON.
                bool sha = request.Headers.Accept.Any(a => a.MediaType == "application/vnd.github.sha");
                var body = sha ? new StringContent(new string('a', 40), null, "application/vnd.github.sha") : new StringContent("{\"sha\":\"" + new string('a', 40) + "\"}", null, "application/json");
                return Task.FromResult(new HttpResponseMessage { Content = body });
            }

            var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                Write(zip, "tool-aaaa/package.json", Json("1.0.0"));
                Write(zip, "tool-aaaa/Runtime/Tool.cs", "// from the api");
            }
            stream.Position = 0;
            return Task.FromResult(new HttpResponseMessage { Content = new StreamContent(stream) });
        }

        private static void Write(ZipArchive zip, string path, string text)
        {
            using Stream entry = zip.CreateEntry(path).Open();
            entry.Write(Encoding.UTF8.GetBytes(text));
        }
    }
}
