// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Net;

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>Git and GitHub sources against real repositories on disk, reached by file:// as any server is by https://. Skipped where git is missing.</summary>
[Collection("Packages")]
public sealed class GitSourceTests : IDisposable
{
    private static readonly string s_commit = new('a', 40);
    private readonly PackageTestBed _bed = new();
    private readonly List<IDisposable> _cleanup = [];

    public GitSourceTests() => UseGit(new GitClient());

    public void Dispose()
    {
        _bed.Dispose();
        foreach (IDisposable d in _cleanup) d.Dispose();
    }

    private static void UseGit(GitClient git) => PackageSources.Register(new GitSource(git));

    private static void SkipWithoutGit() => Assert.SkipUnless(LocalGitRepository.GitIsInstalled(), "git is not installed.");

    private LocalGitRepository NewRepo(string? folder = null)
    {
        SkipWithoutGit();
        var repo = new LocalGitRepository(folder);
        _cleanup.Add(repo);
        return repo;
    }

    private T Keep<T>(T disposable) where T : IDisposable
    {
        _cleanup.Add(disposable);
        return disposable;
    }

    // A folder standing in for github.com, and a git client sent there; the repository is acme/tool.
    private (LocalGitRepository Repo, GitClient Git) LocalGitHub()
    {
        TempFolder github = Keep(new TempFolder());
        return (NewRepo(Path.Combine(github, "acme", "tool.git")), new GitClient { GitHubBase = new Uri(github).AbsoluteUri.TrimEnd('/') + "/" });
    }

    private static GitHubClient Api(Func<HttpRequestMessage, HttpResponseMessage?> answer, string? token = null)
        => new(new HttpStub(answer), token, "http://api.test", "http://codeload.test");

    // GitHub as far as one repository goes: a commit id, and a zip with a wrapper folder.
    private static HttpResponseMessage OneRepository(HttpRequestMessage request)
    {
        if (!request.RequestUri!.ToString().Contains("/commits/"))
            return HttpStub.Bytes(TestZip.Of(("tool-aaaa/package.json", Json("1.0.0")), ("tool-aaaa/Runtime/Tool.cs", "// from the api")));
        // As GitHub does: the bare id only for the sha media type, else the whole commit as JSON.
        bool sha = request.Headers.Accept.Any(a => a.MediaType == "application/vnd.github.sha");
        return new() { Content = sha ? new StringContent(s_commit, null, "application/vnd.github.sha") : new StringContent($"{{\"sha\":\"{s_commit}\"}}", null, "application/json") };
    }

    private static string Json(string version) => $$"""{ "name": "com.acme.gittool", "version": "{{version}}" }""";
    private static PackageOperation Run(PackageOperation op) => PackageTestBed.Run(op);
    private string Lock() => PackageLock.Load(_bed.Layout.LockPath).Packages["com.acme.gittool"].Resolved;

    [Fact]
    public void InstallPinsTheCommitAndLeavesHiddenFilesOut()
    {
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
        Assert.SkipUnless(LocalGitRepository.GitLfsIsInstalled(), "git lfs is not installed.");
        LocalGitRepository repo = NewRepo();
        repo.Commit(new() { [".gitattributes"] = "*.bin filter=lfs diff=lfs merge=lfs -text\n", ["package.json"] = Json("1.0.0"), ["Data/blob.bin"] = "real content" });

        Run(_bed.Manager.Add("git:" + repo.Url));

        Assert.Equal("real content", File.ReadAllText(_bed.FileOf("com.acme.gittool", "Data/blob.bin")));
    }

    [Fact]
    public void PullRequestRefInstallsFromAServerThatWontServeOneCommit()
    {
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
    public async Task ServerThatWontServeOneCommitHasBranchesFetchedAndAGoneCommitSaysSo()
    {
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

        PackageOperation restore = await PackageTestBed.RunFailingAsync(_bed.Manager.RestoreMissing());
        Assert.Contains("rewritten or removed", restore.Error);
    }

    [Fact]
    public void LocalPathWithAHashInItInstalls()
    {
        TempFolder parent = Keep(new TempFolder());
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

    [Theory]
    [InlineData("Assets/Scripts/Thing.cs", "// not a package")]
    [InlineData("package.json", """{ "name": "com.acme.unitytool", "version": "1.0.0", "unity": "2021.3", "dependencies": { "com.unity.textmeshpro": "3.0.6" } }""")]
    public async Task ARepositoryWithoutAProwlPackageIsRefusedClearly(string path, string text)
    {
        LocalGitRepository repo = NewRepo();
        repo.Commit(new() { [path] = text, ["Assets/Deep/A/B/c.txt"] = "x" });

        PackageOperation op = await PackageTestBed.RunFailingAsync(_bed.Manager.Add("git:" + repo.Url));

        Assert.Contains("not a Prowl package", op.Error);
        Assert.DoesNotContain("PackageStaging", op.Error);
    }

    [Fact]
    public async Task EditOutsideTheEditorIsFoundAndDiscarded()
    {
        LocalGitRepository repo = NewRepo();
        repo.Commit(new() { ["package.json"] = Json("1.0.0"), ["Runtime/Tool.cs"] = "// one" });
        Run(_bed.Manager.Add("git:" + repo.Url));

        string file = _bed.FileOf("com.acme.gittool", "Runtime/Tool.cs");
        File.WriteAllText(file, "// edited");
        await _bed.Manager.CheckAsync(TestContext.Current.CancellationToken);
        Assert.Equal(FolderState.Modified, _bed.Manager.Find("com.acme.gittool")!.State);

        Run(_bed.Manager.DiscardChanges("com.acme.gittool"));
        Assert.Equal("// one", File.ReadAllText(file));
    }

    [Fact]
    public void SubfolderIsInstalledFromThatFolderOnly()
    {
        LocalGitRepository repo = NewRepo();
        repo.Commit(new() { ["README.md"] = "repository", ["Packages/tool/package.json"] = Json("2.0.0"), ["Packages/tool/Runtime/Tool.cs"] = "// in the folder" });

        Run(_bed.Manager.Add("git:" + repo.Url + "?path=Packages/tool"));

        Assert.Equal("// in the folder", File.ReadAllText(_bed.FileOf("com.acme.gittool", "Runtime/Tool.cs")));
        Assert.False(File.Exists(_bed.FileOf("com.acme.gittool", "README.md")));
    }

    [Fact]
    public async Task UnreadableRepositoryFailsWithGitsReasonAndInstallsNothing()
    {
        SkipWithoutGit();
        string missing = new Uri(Path.Combine(Path.GetTempPath(), "prowl-no-such-repo-" + Guid.NewGuid().ToString("N"))).AbsoluteUri;

        PackageOperation op = await PackageTestBed.RunFailingAsync(_bed.Manager.Add("git:" + missing));

        Assert.Contains("git couldn't read", op.Error);
        Assert.Empty(_bed.Manager.Packages);
    }

    [Fact]
    public void GitHubFallsBackToGitWhenTheApiDeniesAccess()
    {
        (LocalGitRepository repo, GitClient git) = LocalGitHub();
        string commit = repo.Commit(new() { ["package.json"] = Json("1.0.0"), ["Runtime/Tool.cs"] = "// private" });
        PackageSources.Register(new GitHubSource(Api(_ => new HttpResponseMessage(HttpStatusCode.NotFound)), git));

        Run(_bed.Manager.Add("github:acme/tool"));

        Assert.Equal(commit, Lock());
        Assert.Equal("github:acme/tool", PackageLock.Load(_bed.Layout.LockPath).Packages["com.acme.gittool"].Spec);
        Assert.Equal("// private", File.ReadAllText(_bed.FileOf("com.acme.gittool", "Runtime/Tool.cs")));
    }

    [Fact]
    public async Task AMistypedGitHubRepositoryKeepsGitHubsHint()
    {
        (_, GitClient git) = LocalGitHub();
        PackageSources.Register(new GitHubSource(Api(_ => new HttpResponseMessage(HttpStatusCode.NotFound)), git));

        PackageOperation op = await PackageTestBed.RunFailingAsync(_bed.Manager.Add("github:acme/tpyo"));

        Assert.Contains("Check the spelling", op.Error);
    }

    [Fact]
    public async Task PackageFoldersAreListedThroughGitWhenTheApiDeniesAccess()
    {
        (LocalGitRepository repo, GitClient git) = LocalGitHub();
        repo.Commit(new() { ["Packages/One/package.json"] = Json("1.0.0"), ["Packages/Two/package.json"] = Json("1.0.0"), ["README.md"] = "x" });
        var source = new GitHubSource(Api(_ => new HttpResponseMessage(HttpStatusCode.NotFound)), git);

        Assert.Equal(["Packages/One", "Packages/Two"], await source.FindPackageFoldersAsync("github:acme/tool", null, CancellationToken.None));
    }

    [Fact]
    public void GitHubDownloadsThroughTheApiWhenItAnswers()
    {
        PackageSources.Register(new GitHubSource(Api(OneRepository), new GitClient("prowl-no-such-git-program")));

        Run(_bed.Manager.Add("github:acme/tool@v1"));

        Assert.Equal(s_commit, Lock());
        Assert.Equal("// from the api", File.ReadAllText(_bed.FileOf("com.acme.gittool", "Runtime/Tool.cs")));
    }

    [Fact]
    public async Task AddingTheSameRepositoryUnderAnotherSourceIsRefused()
    {
        PackageSources.Register(new GitHubSource(Api(OneRepository), new GitClient("prowl-no-such-git-program")));
        Run(_bed.Manager.Add("github:acme/tool", "v1"));

        // Refused before anything is fetched through git, which is missing here.
        PackageOperation op = await PackageTestBed.RunFailingAsync(_bed.Manager.Add("git:https://github.com/acme/tool.git", "v1"));
        Assert.Contains("same repository", op.Error);
    }

    [Fact]
    public async Task SearchRateLimitLeavesOtherApiCallsAlone()
    {
        GitHubClient api = Api(r => r.RequestUri!.AbsolutePath.Contains("/search/") ? HttpStub.RateLimited("search") : OneRepository(r));

        await Assert.ThrowsAsync<PackageRateLimitException>(() => api.SearchRepositoriesAsync("tool", 0, 10, CancellationToken.None));

        Assert.Equal(s_commit, await api.ResolveCommitAsync("acme", "tool", "v1", CancellationToken.None));
    }

    [Fact]
    public async Task GitFallbackLeavesOutATokenTheApiSaidCannotReadTheRepository()
    {
        using var folder = new TempFolder();
        string git = LocalGitRepository.EchoingGit(folder, "GIT_CONFIG_KEY_0", folder["seen"]);
        var source = new GitHubSource(Api(_ => new HttpResponseMessage(HttpStatusCode.NotFound), "tok"), new GitClient(git) { GitHubBase = "https://github.test/", GitHubToken = "tok" });

        await source.ListVersionsAsync("github:acme/tool", CancellationToken.None);

        Assert.DoesNotContain(File.ReadAllLines(folder["seen"]), line => line.Contains("extraheader", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ATreeTooLargeToListFallsBackToGitWithTheToken()
    {
        string tree = $$"""{"sha":"{{s_commit}}","url":"http://api.test/t","tree":[{"path":"package.json","mode":"100644","type":"blob","sha":"{{new string('b', 40)}}","size":1,"url":"http://api.test/b"}],"truncated":true}""";
        GitHubClient api = Api(_ => HttpStub.Json(tree), "token");
        var git = new GitClient { GitHubToken = "token" };
        var source = new GitHubSource(api, git);

        PackageException error = await Assert.ThrowsAnyAsync<PackageException>(() => api.ListPackageFoldersAsync("acme", "tool", null, CancellationToken.None));

        Assert.True(source.ShouldFallBack(error));
        Assert.Same(git, source.GitAfter(error));
    }

    // GitHub read the repository for a missing ref (422), so only then is the token still good for git.
    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, true)]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    public async Task ARefusingApiFallsBackToGitKeepingTheTokenOnlyForAMissingRef(HttpStatusCode status, bool keepsToken)
    {
        var git = new GitClient { GitHubToken = "token" };
        GitHubClient api = Api(_ => HttpStub.Json("""{"message":"No"}""", status), "token");
        var source = new GitHubSource(api, git);

        PackageException error = await Assert.ThrowsAnyAsync<PackageException>(() => api.ResolveCommitAsync("acme", "tool", "v9", CancellationToken.None));

        Assert.True(source.ShouldFallBack(error));
        Assert.Equal(keepsToken, ReferenceEquals(git, source.GitAfter(error)));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ACodeloadRefusalDuringTheRateLimitKeepsTheToken(HttpStatusCode codeload)
    {
        var git = new GitClient { GitHubToken = "token" };
        GitHubClient api = Api(r => r.RequestUri!.Host == "codeload.test" ? new HttpResponseMessage(codeload) : HttpStub.RateLimited(), "token");
        var source = new GitHubSource(api, git);
        await Assert.ThrowsAsync<PackageRateLimitException>(() => api.ResolveCommitAsync("acme", "tool", null, TestContext.Current.CancellationToken));

        using var archive = new MemoryStream();
        PackageException error = await Assert.ThrowsAnyAsync<PackageException>(
            () => api.DownloadArchiveAsync("acme", "tool", s_commit, archive, null, TestContext.Current.CancellationToken));

        Assert.True(source.ShouldFallBack(error));
        Assert.Same(git, source.GitAfter(error));
    }
}
