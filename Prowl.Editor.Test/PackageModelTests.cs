// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Globalization;
using System.IO.Compression;

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>
/// The package manager's building blocks, without a project: reading repository addresses, comparing versions,
/// package names, package.json, content hashes and unpacking archives safely.
/// </summary>
public class PackageModelTests
{
    [Theory]
    [InlineData("https://github.com/acme/tool.git", true, "acme", "tool", null, null)]
    [InlineData("https://github.com/acme/tool", true, "acme", "tool", null, null)]
    [InlineData("github.com/acme/tool#v1.2.0", true, "acme", "tool", "v1.2.0", null)]
    [InlineData("https://github.com/acme/tool.git?path=/Packages/core#main", true, "acme", "tool", "main", "Packages/core")]
    [InlineData("https://github.com/acme/tool/tree/develop/Packages/core", true, "acme", "tool", "develop", "Packages/core")]
    [InlineData("git@github.com:acme/tool.git#v2", true, "acme", "tool", "v2", null)]
    [InlineData("acme/tool", true, "acme", "tool", null, null)]
    [InlineData("acme/tool@1.0.0", true, "acme", "tool", "1.0.0", null)]
    [InlineData("acme/tool@feature/x", true, "acme", "tool", "feature/x", null)]
    [InlineData("github:acme/tool#feature/x", true, "acme", "tool", "feature/x", null)]
    [InlineData("ssh://git@github.com/acme/tool.git#v1", true, "acme", "tool", "v1", null)]
    [InlineData("git+ssh://git@github.com/acme/tool.git", true, "acme", "tool", null, null)]
    [InlineData("https://gitlab.com/acme/tool.git", false, "acme", "tool", null, null, "https://gitlab.com/acme/tool.git", "gitlab.com/acme/tool", "https://gitlab.com/acme/tool")]
    [InlineData("https://gitlab.com/group/sub/tool.git?path=Packages/core#v1.0.0", false, "sub", "tool", "v1.0.0", "Packages/core", "https://gitlab.com/group/sub/tool.git", "gitlab.com/group/sub/tool", "https://gitlab.com/group/sub/tool")]
    [InlineData("gitlab.com/acme/tool#main", false, "acme", "tool", "main", null, "https://gitlab.com/acme/tool", "gitlab.com/acme/tool", "https://gitlab.com/acme/tool")]
    [InlineData("git+https://bitbucket.org/acme/tool.git", false, "acme", "tool", null, null, "https://bitbucket.org/acme/tool.git", "bitbucket.org/acme/tool", "https://bitbucket.org/acme/tool")]
    [InlineData("git@gitlab.com:acme/tool.git#main", false, "acme", "tool", "main", null, "git@gitlab.com:acme/tool.git", "gitlab.com/acme/tool", null)]
    [InlineData("ssh://git@git.example.com:2222/acme/tool.git", false, "acme", "tool", null, null, "ssh://git@git.example.com:2222/acme/tool.git", "git.example.com:2222/acme/tool", null)]
    public void RepositoryAddressesInEveryCommonFormParseAndRoundTrip(string text, bool gitHub, string owner, string repo, string? reference, string? subPath,
        string? url = null, string? slug = null, string? web = null)
    {
        Assert.True(RepositoryLocator.TryParse(text, out RepositoryLocator locator, out string error), error);
        Assert.Equal((gitHub, owner, repo, reference, subPath), (locator.IsGitHub, locator.Owner, locator.Repository, locator.Ref, locator.SubPath));
        if (url != null) Assert.Equal((url, slug, web), (locator.Url, locator.Slug, locator.WebUrl));

        Assert.True(RepositoryLocator.TryParse(locator.ToSpec(), out RepositoryLocator again, out _));
        Assert.Equal(locator, again);
    }

    [Fact]
    public void AFolderOnThisComputerIsAGitAddress()
    {
        string folder = Path.Combine(Path.GetTempPath(), "My Repos", "tool");
        Assert.True(RepositoryLocator.TryParse(folder + "#v1.0.0", out RepositoryLocator locator, out string error), error);
        Assert.False(locator.IsGitHub);
        Assert.StartsWith("file://", locator.Url);
        Assert.DoesNotContain(' ', locator.ToSpec());
        Assert.Equal(("tool", "v1.0.0", null), (locator.Repository, locator.Ref, locator.WebUrl));
        Assert.True(RepositoryLocator.TryParse(locator.ToSpec(), out RepositoryLocator again));
        Assert.Equal(locator, again);
    }

    [Fact]
    public void ASubfolderSpecRoundTripsWhateverItsCharacters()
    {
        var locator = new RepositoryLocator("acme", "mono", "v1.0.0", "My Packages/c#tool");

        Assert.True(RepositoryLocator.TryParse(locator.ToSpec(), out RepositoryLocator parsed, out string error), error);
        Assert.Equal(("My Packages/c#tool", "v1.0.0"), (parsed.SubPath, parsed.Ref));
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://github.com/acme")]
    [InlineData("acme/tool#bad..ref")]
    [InlineData("https://github.com/acme/tool.git?path=../escape")]
    // Only plain transports: no ext:: or other helper that runs a command.
    [InlineData("ftp://example.com/acme/tool.git")]
    [InlineData("ext::sh")]
    // A password would be committed with the manifest.
    [InlineData("https://me:secret@gitlab.com/acme/tool.git")]
    [InlineData("https://ghp_token123@gitlab.com/acme/tool.git")]
    [InlineData("git://token@example.com/acme/tool.git")]
    [InlineData("https://gitlab.com/")]
    public void BadRepositoryAddressesAreRejectedWithAReason(string text)
    {
        Assert.False(RepositoryLocator.TryParse(text, out _, out string error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("https://gitlab.com/acme/tool", "https://GitLab.com/acme/tool.git#v2", true)]
    [InlineData("https://gitlab.com/acme/tool", "acme/tool", false)]
    [InlineData("https://gitlab.com/acme/tool", "https://gitlab.com/acme/tool?path=sub", false)]
    [InlineData("acme/tool?path=a", "acme/tool?path=b#v1", false)]
    [InlineData("acme/tool?path=a", "https://github.com/ACME/Tool.git?path=a#main", true)]
    public void APackageIsTheSameRepositoryAndSubfolderHoweverItIsWritten(string a, string b, bool same)
    {
        Assert.True(RepositoryLocator.TryParse(a, out RepositoryLocator x));
        Assert.True(RepositoryLocator.TryParse(b, out RepositoryLocator y));
        Assert.Equal(same, x.Identity == y.Identity);
    }

    [Theory]
    [InlineData("1.0.0", "1.0.1")]
    [InlineData("1.9.0", "1.10.0")]
    [InlineData("1.0.0-alpha", "1.0.0")]
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1")]
    [InlineData("1.0.0-alpha.2", "1.0.0-alpha.10")]
    [InlineData("1.0.0-beta", "1.0.0-rc.1")]
    [InlineData("v1.2", "1.2.1")]
    [InlineData("1.2.3", "1.2.3.1")]
    [InlineData("1.0.0-alpha", "1.0.0-Beta")]
    [InlineData("1.0.0-Alpha", "1.0.0-beta")]
    [InlineData("1.0.0-alpha.99999999999", "1.0.0-alpha.100000000000")]
    public void VersionsOrderAsSemVerSays(string older, string newer)
    {
        Assert.True(PackageVersion.TryParse(older, out PackageVersion a));
        Assert.True(PackageVersion.TryParse(newer, out PackageVersion b));
        Assert.True(a < b);
        Assert.True(b > a);
    }

    [Fact]
    public void LatestSkipsPreReleasesUnlessAskedAndIgnoresNonVersions()
    {
        string[] tags = ["v1.0.0", "v1.2.0", "v2.0.0-beta", "nightly", "v1.10.0"];

        Assert.Equal("v1.10.0", PackageVersion.Latest(tags));
        Assert.Equal("v2.0.0-beta", PackageVersion.Latest(tags, includePreRelease: true));
        Assert.Null(PackageVersion.Latest(["nightly", "latest", "2024-01-15"], includePreRelease: true));
        Assert.Equal(["v2.0.0", "v1.10.0", "v1.2.0", "latest", "nightly"], PackageVersion.NewestFirst(["nightly", "v1.2.0", "latest", "v2.0.0", "v1.10.0"]));
    }

    [Theory]
    [InlineData("13.0", "13.0.0")]
    [InlineData("1.0.0.0", "1.0.0")]
    [InlineData("2.1.0-Beta.1", "2.1.0-beta.1")]
    [InlineData("1.2.3.4", "1.2.3.4")]
    [InlineData("1.2.3+build", "1.2.3")]
    public void NuGetVersionsAreNormalisedForDownloads(string version, string expected)
        => Assert.Equal(expected, NuGetClient.NormalizeVersion(version));

    [Theory]
    [InlineData("com.acme.tool", true)]
    [InlineData("tool", true)]
    [InlineData("my_tool-2", true)]
    [InlineData("com.editor", true)]
    [InlineData("Com.Acme.Tool", false)]
    [InlineData("com..acme", false)]
    [InlineData(".tool", false)]
    [InlineData("con.tool", false)]
    [InlineData("editor", false)]
    [InlineData("plugins", false)]
    [InlineData("com.acme.tool\n", false)]
    public void PackageNamesFollowTheRules(string name, bool valid)
        => Assert.Equal(valid, PackageDescriptor.IsValidName(name));

    [Fact]
    public void PackageJsonReadsUnityStyleFieldsAndRoundTrips()
    {
        PackageDescriptor d = PackageDescriptor.Parse("""
            {
              // comments are allowed
              "name": "com.acme.tool",
              "displayName": "Acme Tool",
              "version": "1.2.0",
              "author": { "name": "Acme", "email": "hi@example.com" },
              "dependencies": {
                "com.acme.core": { "source": "git:https://github.com/acme/core.git", "version": "v1" },
                "acme.json": { "source": "nuget:Acme.Json", "version": "13.0.3" },
              },
            }
            """);

        Assert.Equal("Acme Tool", d.Title);
        Assert.Equal("Acme", d.Author);
        Assert.Equal(new PackageDependency("git:https://github.com/acme/core.git", "v1"), d.Dependencies["com.acme.core"]);
        Assert.Equal(new PackageDependency("nuget:Acme.Json", "13.0.3"), d.Dependencies["acme.json"]);

        PackageDescriptor again = PackageDescriptor.Parse(d.ToJson());
        Assert.Equal(d.Name, again.Name);
        Assert.Equal(d.Version, again.Version);
        Assert.Equal(d.Dependencies, again.Dependencies);
    }

    [Fact]
    public void TheClosestFrameworkWins()
    {
        Assert.Equal("net8.0", NuGetFrameworks.BestMatch(["net6.0", "net8.0", "netstandard2.0", "net12.0"], "net11.0"));
        Assert.Equal("netstandard2.1", NuGetFrameworks.BestMatch(["netstandard2.0", "netstandard2.1", "net48"], "net11.0"));
        Assert.Null(NuGetFrameworks.BestMatch(["net48", "net9.0-windows"], "net11.0"));
        Assert.Equal("netstandard2.0", NuGetFrameworks.BestMatch(["net4.5", "net4.6.1", "netstandard2.0"], "net11.0"));
    }

    [Fact]
    public void ExtractingStripsGitHubsWrapperFolderAndHiddenEntries()
    {
        using ZipArchive zip = TestZip.Read(("tool-abc123/package.json", "{}"), ("tool-abc123/Runtime/A.cs", "class A {}"),
            ("tool-abc123/.github/workflow.yml", "x"), ("tool-abc123/.gitignore", "x"));
        using var dir = new TempFolder();

        int count = PackageFiles.ExtractMapped(zip, dir, p => p[(p.IndexOf('/') + 1)..], cancel: TestContext.Current.CancellationToken);

        Assert.Equal(2, count);
        Assert.True(File.Exists(dir["package.json"]));
        Assert.True(File.Exists(Path.Combine(dir, "Runtime", "A.cs")));
        Assert.False(Directory.Exists(dir[".github"]));
    }

    [Fact]
    public void ExtractingRefusesToWriteOutsideTheDestination()
    {
        using var parent = new TempFolder();
        string dir = parent["package"];

        // A ".." segment is never followed.
        using (ZipArchive zip = TestZip.Read(("repo/ok.txt", "x"), ("repo/../../evil.txt", "x"), ("repo/sub/../../../evil2.txt", "x")))
            Assert.Equal(1, PackageFiles.ExtractMapped(zip, dir, p => p[(p.IndexOf('/') + 1)..], cancel: TestContext.Current.CancellationToken));
        Assert.True(File.Exists(Path.Combine(dir, "ok.txt")));
        Assert.Empty(Directory.EnumerateFiles(parent, "evil*", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(parent.Path)!, "evil*"));

        // A rooted entry is refused outright.
        if (OperatingSystem.IsWindows())
        {
            using ZipArchive rooted = TestZip.Read(("repo/ok.txt", "x"), ("repo/C:/evil.txt", "x"));
            Assert.Throws<InvalidDataException>(() => PackageFiles.ExtractMapped(rooted, parent["rooted"], p => p, cancel: TestContext.Current.CancellationToken));
        }
    }

    // Names some systems cannot store, and names that would land on one file on a case or Unicode-form folding system.
    [Theory]
    [InlineData("repo/ok.txt", "repo/CON.txt")]
    [InlineData("repo/ok.txt", "repo/sub/aux")]
    [InlineData("repo/ok.txt", "repo/trailing./a.txt")]
    [InlineData("repo/ok.txt", "repo/a|b.txt")]
    [InlineData("lib/net8.0/ok.dll", "lib/net8.0/CON.dll")]
    [InlineData("lib/net8.0/ok.dll", "lib/net8.0/x.dll ")]
    [InlineData("repo/A.cs", "repo/a.cs")]
    [InlineData("repo/\u00e9.txt", "repo/e\u0301.txt")]
    public void ArchivesWithBadEntriesAreRefused(string first, string second)
    {
        using ZipArchive zip = TestZip.Read((first, "x"), (second, "y"));
        using var dir = new TempFolder();

        Assert.Throws<InvalidDataException>(() => PackageFiles.ExtractMapped(zip, dir["package"], p => p, cancel: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ExtractingStopsAtTheLimits()
    {
        using var dir = new TempFolder();
        ZipArchive Zip() => TestZip.Read(("repo/a.txt", new string('x', 2000)), ("repo/b.txt", "x"), ("repo/c.txt", "x"));

        Assert.Throws<InvalidDataException>(() => PackageFiles.ExtractMapped(Zip(), dir["a"], p => p, new PackageFiles.Limits(MaxFiles: 2), cancel: TestContext.Current.CancellationToken));
        Assert.Throws<InvalidDataException>(() => PackageFiles.ExtractMapped(Zip(), dir["b"], p => p, new PackageFiles.Limits(MaxFileBytes: 1000), cancel: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void PackageGuidsAreTheSameOnEveryMachine()
    {
        Guid a = PackageFiles.StableGuid("com.acme.tool", "Runtime/A.cs");
        Assert.Equal(a, PackageFiles.StableGuid("com.acme.tool", "Runtime/A.cs"));
        Assert.Equal(a, PackageFiles.StableGuid("com.acme.tool", "Runtime\\A.cs"));
        Assert.NotEqual(a, PackageFiles.StableGuid("com.acme.other", "Runtime/A.cs"));
        Assert.NotEqual(a, PackageFiles.StableGuid("com.acme.tool", "Runtime/B.cs"));
    }

    // The hash reads 80 KB at a time, so <80k> puts the CR of a CRLF as the last byte of the first read. A NUL marks a binary.
    [Theory]
    [InlineData("a.txt", "one", "two", false)]
    [InlineData("a.txt.meta", null, "importer settings", true)]
    [InlineData("a.cs", "line one\nline two\n", "line one\r\nline two\r\n", true)]
    [InlineData("b.bin", "\0\u0001\n", "\0\u0001\r\n", false)]
    [InlineData("big.txt", "<80k>\r\nend", "<80k>\nend", true)]
    [InlineData("big.txt", "<80k>\rend", "<80k>\nend", false)]
    public void ContentHashSeesEveryChangeButMetaFilesAndLineEndingsOfText(string name, string? a, string? b, bool same)
    {
        using var left = new TempFolder();
        using var right = new TempFolder();
        foreach ((string folder, string? text) in new[] { (left.Path, a), (right.Path, b) })
        {
            File.WriteAllText(Path.Combine(folder, "base.txt"), "base");
            if (text != null) File.WriteAllText(Path.Combine(folder, name), text.Replace("<80k>", new string('x', 81920 - 1)));
        }

        string Hash(string folder) => PackageFiles.ContentHash(folder, TestContext.Current.CancellationToken);
        Assert.Equal(same, Hash(left) == Hash(right));
    }

    [Fact]
    public void SystemAndSaveInProgressFilesAreNotAPackagesOwn()
    {
        using var dir = new TempFolder();
        foreach (string name in new[] { "a.prefab", "a.prefab.tmp", "._a.prefab", "notes.tmp" }) File.WriteAllText(dir[name], "x");

        Assert.Equal(["a.prefab", "notes.tmp"], PackageFiles.ContentFiles(dir).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ZippingACheckoutDoesNotFollowFolderLinks()
    {
        using var root = new TempFolder();
        string repo = Directory.CreateDirectory(root["repo"]).FullName;
        File.WriteAllText(Path.Combine(repo, "ok.txt"), "x");
        string outside = Directory.CreateDirectory(root["outside"]).FullName;
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret");
        PackageGuardTests.Link(Path.Combine(repo, "link"), outside);

        AssertZipHasOnlyOk(repo);
    }

    // A junction can't point at a file, so on Windows this needs the right to make symbolic links.
    [Fact]
    public void ZippingACheckoutDoesNotFollowFileLinks()
    {
        using var root = new TempFolder();
        string repo = Directory.CreateDirectory(root["repo"]).FullName;
        File.WriteAllText(Path.Combine(repo, "ok.txt"), "x");
        File.WriteAllText(root["secret.txt"], "secret");
        try { File.CreateSymbolicLink(Path.Combine(repo, "link.txt"), root["secret.txt"]); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Assert.Skip("Symbolic links need more rights here."); }

        AssertZipHasOnlyOk(repo);
    }

    private static void AssertZipHasOnlyOk(string repo)
    {
        using var output = new MemoryStream();
        GitClient.WriteZip(repo, "abc", output, "repo", null, CancellationToken.None);

        output.Position = 0;
        using var zip = new ZipArchive(output);
        Assert.Equal(["package/ok.txt"], zip.Entries.Select(e => e.FullName));
    }

    [Fact]
    public async Task TagListingReadsPastThreeHundredTags()
    {
        var pages = new HttpStub(request =>
        {
            int page = int.Parse(System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["page"] ?? "1", CultureInfo.InvariantCulture);
            var items = Enumerable.Range((page - 1) * 100, 100).Where(n => n < 350).Select(n => $"{{\"name\":\"v0.0.{n}\",\"commit\":{{\"sha\":\"{n:x40}\"}}}}");
            HttpResponseMessage response = HttpStub.Json("[" + string.Join(",", items) + "]");
            if (page * 100 < 350) response.Headers.Add("Link", $"<https://api.test/repos/acme/tool/tags?per_page=100&page={page + 1}>; rel=\"next\"");
            return response;
        });

        IReadOnlyList<string> tags = await new GitHubClient(pages, apiBase: "https://api.test").ListTagsAsync("acme", "tool", CancellationToken.None);

        Assert.Equal(350, tags.Count);
        Assert.Equal("v0.0.349", PackageVersion.Latest(tags));
    }
}
