// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.IO.Compression;
using System.Text;
using System.Text.Json;

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>
/// The package manager's building blocks, without a project: reading GitHub specs, comparing versions, package
/// names, the manifest and lock files, Directory.Build.props edits and unpacking archives safely.
/// </summary>
public class PackageModelTests
{
    // ---- GitHub specs ----

    [Theory]
    [InlineData("https://github.com/acme/tool.git", "acme", "tool", null, null)]
    [InlineData("https://github.com/acme/tool", "acme", "tool", null, null)]
    [InlineData("github.com/acme/tool#v1.2.0", "acme", "tool", "v1.2.0", null)]
    [InlineData("https://github.com/acme/tool.git?path=/Packages/core#main", "acme", "tool", "main", "Packages/core")]
    [InlineData("https://github.com/acme/tool/tree/develop/Packages/core", "acme", "tool", "develop", "Packages/core")]
    [InlineData("git@github.com:acme/tool.git#v2", "acme", "tool", "v2", null)]
    [InlineData("acme/tool", "acme", "tool", null, null)]
    [InlineData("acme/tool@1.0.0", "acme", "tool", "1.0.0", null)]
    [InlineData("acme/tool@feature/x", "acme", "tool", "feature/x", null)]
    [InlineData("github:acme/tool#feature/x", "acme", "tool", "feature/x", null)]
    public void GitHubSpecsInEveryCommonFormParse(string text, string owner, string repo, string? reference, string? subPath)
    {
        Assert.True(RepositoryLocator.TryParse(text, out RepositoryLocator locator, out string error), error);
        Assert.Equal(owner, locator.Owner);
        Assert.Equal(repo, locator.Repository);
        Assert.Equal(reference, locator.Ref);
        Assert.Equal(subPath, locator.SubPath);

        // The canonical spec reads back as the same package.
        Assert.True(RepositoryLocator.TryParse(locator.ToSpec(), out RepositoryLocator again, out _));
        Assert.Equal(locator, again);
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
    public void BadGitHubSpecsAreRejectedWithAReason(string text)
    {
        Assert.False(RepositoryLocator.TryParse(text, out _, out string error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("https://gitlab.com/acme/tool.git", "https://gitlab.com/acme/tool.git", "acme", "tool", "gitlab.com/acme/tool", "https://gitlab.com/acme/tool", null, null)]
    [InlineData("https://gitlab.com/group/sub/tool.git?path=Packages/core#v1.0.0", "https://gitlab.com/group/sub/tool.git", "sub", "tool", "gitlab.com/group/sub/tool", "https://gitlab.com/group/sub/tool", "v1.0.0", "Packages/core")]
    [InlineData("gitlab.com/acme/tool#main", "https://gitlab.com/acme/tool", "acme", "tool", "gitlab.com/acme/tool", "https://gitlab.com/acme/tool", "main", null)]
    [InlineData("git+https://bitbucket.org/acme/tool.git", "https://bitbucket.org/acme/tool.git", "acme", "tool", "bitbucket.org/acme/tool", "https://bitbucket.org/acme/tool", null, null)]
    [InlineData("git@gitlab.com:acme/tool.git#main", "git@gitlab.com:acme/tool.git", "acme", "tool", "gitlab.com/acme/tool", null, "main", null)]
    [InlineData("ssh://git@git.example.com:2222/acme/tool.git", "ssh://git@git.example.com:2222/acme/tool.git", "acme", "tool", "git.example.com:2222/acme/tool", null, null, null)]
    public void GitSpecsForAnyServerParse(string text, string url, string owner, string repo, string slug, string? web, string? reference, string? subPath)
    {
        Assert.True(RepositoryLocator.TryParse(text, out RepositoryLocator locator, out string error), error);
        Assert.False(locator.IsGitHub);
        Assert.Equal(url, locator.Url);
        Assert.Equal(owner, locator.Owner);
        Assert.Equal(repo, locator.Repository);
        Assert.Equal(slug, locator.Slug);
        Assert.Equal(web, locator.WebUrl);
        Assert.Equal(reference, locator.Ref);
        Assert.Equal(subPath, locator.SubPath);

        // The canonical spec reads back as the same package.
        Assert.True(RepositoryLocator.TryParse(locator.ToSpec(), out RepositoryLocator again, out _));
        Assert.Equal(locator, again);
    }

    [Fact]
    public void GitHubWrittenAsAPlainGitAddressStillGoesThroughGitHub()
    {
        Assert.True(RepositoryLocator.TryParse("ssh://git@github.com/acme/tool.git#v1", out RepositoryLocator ssh));
        Assert.True(ssh.IsGitHub);
        Assert.Equal(("acme", "tool", "v1"), (ssh.Owner, ssh.Repository, ssh.Ref));

        Assert.True(RepositoryLocator.TryParse("git+ssh://git@github.com/acme/tool.git", out RepositoryLocator npm));
        Assert.True(npm.IsGitHub);
    }

    [Fact]
    public void AFolderOnThisComputerIsAGitAddress()
    {
        string folder = Path.Combine(Path.GetTempPath(), "My Repos", "tool");
        Assert.True(RepositoryLocator.TryParse(folder + "#v1.0.0", out RepositoryLocator locator, out string error), error);
        Assert.False(locator.IsGitHub);
        Assert.StartsWith("file://", locator.Url);
        Assert.DoesNotContain(' ', locator.ToSpec());
        Assert.Equal("tool", locator.Repository);
        Assert.Equal("v1.0.0", locator.Ref);
        Assert.Null(locator.WebUrl);
        Assert.True(RepositoryLocator.TryParse(locator.ToSpec(), out RepositoryLocator again));
        Assert.Equal(locator, again);
    }

    [Fact]
    public void TheSameRepositoryIsTheSamePackageHoweverItIsWritten()
    {
        RepositoryLocator.TryParse("https://gitlab.com/acme/tool", out RepositoryLocator plain);
        RepositoryLocator.TryParse("https://GitLab.com/acme/tool.git#v2", out RepositoryLocator withRef);
        RepositoryLocator.TryParse("acme/tool", out RepositoryLocator onGitHub);
        RepositoryLocator.TryParse("https://gitlab.com/acme/tool?path=sub", out RepositoryLocator subfolder);

        Assert.True(plain.SamePackageAs(withRef));
        Assert.False(plain.SamePackageAs(onGitHub));
        Assert.False(plain.SamePackageAs(subfolder));
        Assert.Equal("gitlab.com/acme", plain.Publisher);
        Assert.NotEqual(plain.Publisher, onGitHub.Publisher);
    }

    [Fact]
    public void ASubfolderPackageIsADifferentPackageOfTheSameRepository()
    {
        RepositoryLocator.TryParse("acme/tool?path=a", out RepositoryLocator a);
        RepositoryLocator.TryParse("acme/tool?path=b#v1", out RepositoryLocator b);
        RepositoryLocator.TryParse("https://github.com/ACME/Tool.git?path=a#main", out RepositoryLocator a2);

        Assert.False(a.SamePackageAs(b));
        Assert.True(a.SamePackageAs(a2));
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
        Assert.Null(PackageVersion.Latest(["nightly", "latest"]));
    }

    // ---- Package names and package.json ----

    [Theory]
    [InlineData("com.acme.tool", true)]
    [InlineData("tool", true)]
    [InlineData("my_tool-2", true)]
    [InlineData("Com.Acme.Tool", false)]
    [InlineData("com..acme", false)]
    [InlineData(".tool", false)]
    [InlineData("con.tool", false)]
    [InlineData("editor", false)]
    [InlineData("plugins", false)]
    [InlineData("com.editor", true)]
    public void PackageNamesFollowTheRules(string name, bool valid)
        => Assert.Equal(valid, PackageDescriptor.IsValidName(name));

    [Fact]
    public void ANameWithATrailingNewlineIsNotValid() => Assert.False(PackageDescriptor.IsValidName("com.acme.tool\n"));

    [Fact]
    public void AnythingBecomesAValidName()
    {
        Assert.Equal("my-cool-tool", PackageDescriptor.ToValidName("My Cool  Tool!"));
        Assert.Equal("package", PackageDescriptor.ToValidName("¿¿¿"));
        Assert.True(PackageDescriptor.IsValidName(PackageDescriptor.ToValidName(new string('x', 400))));
    }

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
                "newtonsoft.json": { "source": "nuget:Newtonsoft.Json", "version": "13.0.3" },
              },
            }
            """);

        Assert.Equal("Acme Tool", d.Title);
        Assert.Equal("Acme", d.Author);
        Assert.Equal(new PackageDependency("git:https://github.com/acme/core.git", "v1"), d.Dependencies["com.acme.core"]);
        Assert.Equal(new PackageDependency("nuget:Newtonsoft.Json", "13.0.3"), d.Dependencies["newtonsoft.json"]);

        PackageDescriptor again = PackageDescriptor.Parse(d.ToJson());
        Assert.Equal(d.Name, again.Name);
        Assert.Equal(d.Version, again.Version);
        Assert.Equal(d.Dependencies, again.Dependencies);
    }

    // ---- Manifest and lock ----

    [Fact]
    public void TheClosestFrameworkWins()
    {
        Assert.Equal("net8.0", NuGetFrameworks.BestMatch(["net6.0", "net8.0", "netstandard2.0", "net12.0"], "net11.0"));
        Assert.Equal("netstandard2.1", NuGetFrameworks.BestMatch(["netstandard2.0", "netstandard2.1", "net48"], "net11.0"));
        Assert.Null(NuGetFrameworks.BestMatch(["net48", "net9.0-windows"], "net11.0"));
        Assert.Equal("netstandard2.0", NuGetFrameworks.BestMatch(["net4.5", "net4.6.1", "netstandard2.0"], "net11.0"));
        Assert.Equal("netstandard2.0", NuGetFrameworks.Normalize(".NETStandard2.0"));
    }

    // ---- Archives ----

    [Fact]
    public void ExtractingStripsGitHubsWrapperFolderAndHiddenEntries()
    {
        using ZipArchive zip = Zip(("tool-abc123/package.json", "{}"), ("tool-abc123/Runtime/A.cs", "class A {}"),
            ("tool-abc123/.github/workflow.yml", "x"), ("tool-abc123/.gitignore", "x"));
        string dir = TempDir();
        try
        {
            int count = PackageFiles.ExtractPackage(zip, dir, subPath: null, cancel: TestContext.Current.CancellationToken);

            Assert.Equal(2, count);
            Assert.True(File.Exists(Path.Combine(dir, "package.json")));
            Assert.True(File.Exists(Path.Combine(dir, "Runtime", "A.cs")));
            Assert.False(Directory.Exists(Path.Combine(dir, ".github")));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ExtractingASubfolderTakesOnlyThatFolder()
    {
        using ZipArchive zip = Zip(("repo-1/README.md", "x"), ("repo-1/Packages/core/package.json", "{}"), ("repo-1/Packages/core/A.cs", "x"),
            ("repo-1/Packages/other/package.json", "{}"));
        string dir = TempDir();
        try
        {
            Assert.Equal(2, PackageFiles.ExtractPackage(zip, dir, "Packages/core", cancel: TestContext.Current.CancellationToken));
            Assert.True(File.Exists(Path.Combine(dir, "A.cs")));
            Assert.False(File.Exists(Path.Combine(dir, "README.md")));

            using ZipArchive again = Zip(("repo-1/README.md", "x"));
            Assert.Throws<InvalidDataException>(() => PackageFiles.ExtractPackage(again, TempDir(), "Packages/missing", cancel: TestContext.Current.CancellationToken));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ExtractingRefusesToWriteOutsideTheDestination()
    {
        string parent = TempDir();
        string dir = Path.Combine(parent, "package");
        try
        {
            // A ".." segment is never followed.
            using (ZipArchive zip = Zip(("repo/ok.txt", "x"), ("repo/../../evil.txt", "x"), ("repo/sub/../../../evil2.txt", "x")))
                Assert.Equal(1, PackageFiles.ExtractPackage(zip, dir, null, cancel: TestContext.Current.CancellationToken));
            Assert.True(File.Exists(Path.Combine(dir, "ok.txt")));
            Assert.Empty(Directory.EnumerateFiles(parent, "evil*", SearchOption.AllDirectories));
            Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(parent)!, "evil*"));

            // A rooted entry is refused outright.
            if (OperatingSystem.IsWindows())
            {
                using ZipArchive rooted = Zip(("repo/ok.txt", "x"), ("repo/C:/evil.txt", "x"));
                Assert.Throws<InvalidDataException>(() => PackageFiles.ExtractPackage(rooted, Path.Combine(parent, "rooted"), null, cancel: TestContext.Current.CancellationToken));
            }
        }
        finally { Directory.Delete(parent, true); }
    }

    [Fact]
    public void ExtractingStopsAtTheLimits()
    {
        using ZipArchive zip = Zip(("repo/a.txt", new string('x', 2000)), ("repo/b.txt", "x"), ("repo/c.txt", "x"));
        string dir = TempDir();
        try
        {
            Assert.Throws<InvalidDataException>(() => PackageFiles.ExtractPackage(zip, dir, null, new PackageFiles.Limits(MaxFiles: 2), cancel: TestContext.Current.CancellationToken));
            Assert.Throws<InvalidDataException>(() => PackageFiles.ExtractPackage(zip, TempDir(), null, new PackageFiles.Limits(MaxFileBytes: 1000), cancel: TestContext.Current.CancellationToken));
        }
        finally { Directory.Delete(dir, true); }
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

    [Fact]
    public void ContentHashIgnoresMetaFilesButSeesEveryOtherChange()
    {
        string dir = TempDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "a.txt"), "one");
            string before = PackageFiles.ContentHash(dir, TestContext.Current.CancellationToken);

            File.WriteAllText(Path.Combine(dir, "a.txt.meta"), "importer settings");
            Assert.Equal(before, PackageFiles.ContentHash(dir, TestContext.Current.CancellationToken));

            File.WriteAllText(Path.Combine(dir, "a.txt"), "two");
            Assert.NotEqual(before, PackageFiles.ContentHash(dir, TestContext.Current.CancellationToken));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void APackageWithAFileNameSomeSystemsCannotStoreIsRefused()
    {
        string parent = TempDir();
        try
        {
            foreach (string bad in new[] { "repo/CON.txt", "repo/sub/aux", "repo/trailing./a.txt", "repo/a|b.txt" })
            {
                using ZipArchive zip = Zip(("repo/ok.txt", "x"), (bad, "x"));
                Assert.Throws<InvalidDataException>(() => PackageFiles.ExtractPackage(zip, Path.Combine(parent, Guid.NewGuid().ToString("N")), null, cancel: TestContext.Current.CancellationToken));
            }
        }
        finally { Directory.Delete(parent, true); }
    }

    [Fact]
    public void AFileOfANuGetPackageWithANameSomeSystemsCannotStoreIsRefused()
    {
        string parent = TempDir();
        try
        {
            foreach (string bad in new[] { "lib/net8.0/CON.dll", "lib/net8.0/a|b.dll", "lib/net8.0/x.dll " })
            {
                using ZipArchive zip = Zip((bad, "x"));
                Assert.Throws<InvalidDataException>(() => PackageFiles.ExtractFile(zip.Entries[0], Path.Combine(parent, "a.dll"), 1024, cancel: TestContext.Current.CancellationToken));
            }
        }
        finally { Directory.Delete(parent, true); }
    }

    [Fact]
    public void SystemAndSaveInProgressFilesAreNotAPackagesOwn()
    {
        string dir = TempDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "a.prefab"), "x");
            File.WriteAllText(Path.Combine(dir, "a.prefab.tmp"), "x");
            File.WriteAllText(Path.Combine(dir, "._a.prefab"), "x");
            File.WriteAllText(Path.Combine(dir, "notes.tmp"), "x");
            Assert.Equal(["a.prefab", "notes.tmp"], PackageFiles.ContentFiles(dir).Order(StringComparer.Ordinal));
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---- Helpers ----

    internal static string TempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ProwlPackageTest", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void ASubfolderSpecRoundTripsWhateverItsCharacters()
    {
        var locator = new RepositoryLocator("acme", "mono", "v1.0.0", "My Packages/c#tool");

        Assert.True(RepositoryLocator.TryParse(locator.ToSpec(), out RepositoryLocator parsed, out string error), error);
        Assert.Equal("My Packages/c#tool", parsed.SubPath);
        Assert.Equal("v1.0.0", parsed.Ref);
    }

    [Fact]
    public void TheDefaultVersionHasNoPreReleaseAndComparesSafely()
    {
        PackageVersion none = default;

        Assert.Equal("", none.PreRelease);
        Assert.True(PackageVersion.ParseOrNull("0.0.1") > none);
        Assert.Equal(["v2.0.0", "v1.10.0", "v1.2.0", "latest", "nightly"], PackageVersion.NewestFirst(["nightly", "v1.2.0", "latest", "v2.0.0", "v1.10.0"]));
    }

    [Fact]
    public void LineEndingsDoNotChangeTheHashOfTextButDoOfBinaries()
    {
        string lf = TempDir(), crlf = TempDir();
        try
        {
            File.WriteAllText(Path.Combine(lf, "a.cs"), "line one\nline two\n");
            File.WriteAllText(Path.Combine(crlf, "a.cs"), "line one\r\nline two\r\n");
            Assert.Equal(PackageFiles.ContentHash(lf, TestContext.Current.CancellationToken), PackageFiles.ContentHash(crlf, TestContext.Current.CancellationToken));

            // A NUL byte marks a binary file, whose bytes count as they are.
            File.WriteAllBytes(Path.Combine(lf, "b.bin"), [0, 1, (byte)'\n']);
            File.WriteAllBytes(Path.Combine(crlf, "b.bin"), [0, 1, (byte)'\r', (byte)'\n']);
            Assert.NotEqual(PackageFiles.ContentHash(lf, TestContext.Current.CancellationToken), PackageFiles.ContentHash(crlf, TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(lf, true);
            Directory.Delete(crlf, true);
        }
    }

    [Fact]
    public void ACarriageReturnOnAChunkBoundaryIsReadLikeAnyOther()
    {
        string a = TempDir(), b = TempDir();
        try
        {
            // The hash reads 80 KB at a time; put the CR of a CRLF as the last byte of the first read.
            string head = new('x', 81920 - 1);
            File.WriteAllText(Path.Combine(a, "big.txt"), head + "\r\nend");
            File.WriteAllText(Path.Combine(b, "big.txt"), head + "\nend");
            Assert.Equal(PackageFiles.ContentHash(a, TestContext.Current.CancellationToken), PackageFiles.ContentHash(b, TestContext.Current.CancellationToken));

            File.WriteAllText(Path.Combine(a, "big.txt"), head + "\rend");
            Assert.NotEqual(PackageFiles.ContentHash(a, TestContext.Current.CancellationToken), PackageFiles.ContentHash(b, TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(a, true);
            Directory.Delete(b, true);
        }
    }

    [Theory]
    [InlineData("13.0", "13.0.0")]
    [InlineData("1.0.0.0", "1.0.0")]
    [InlineData("2.1.0-Beta.1", "2.1.0-beta.1")]
    [InlineData("1.2.3.4", "1.2.3.4")]
    [InlineData("1.2.3+build", "1.2.3")]
    public void NuGetVersionsAreNormalisedForDownloads(string version, string expected)
        => Assert.Equal(expected, NuGetClient.NormalizeVersion(version));

    internal static ZipArchive Zip(params (string Path, string Text)[] entries)
    {
        var stream = new MemoryStream();
        using (var write = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach ((string path, string text) in entries)
            {
                using Stream s = write.CreateEntry(path).Open();
                s.Write(Encoding.UTF8.GetBytes(text));
            }
        stream.Position = 0;
        return new ZipArchive(stream, ZipArchiveMode.Read);
    }

    [Fact]
    public void ArchiveEntriesDifferingOnlyInCaseOrUnicodeFormAreRefused()
    {
        string dir = Path.Combine(TempDir(), "package");
        try
        {
            using ZipArchive cases = Zip(("repo/A.cs", "x"), ("repo/a.cs", "y"));
            Assert.Throws<InvalidDataException>(() => PackageFiles.ExtractPackage(cases, dir, null, cancel: TestContext.Current.CancellationToken));
            using ZipArchive forms = Zip(("repo/\u00e9.txt", "x"), ("repo/e\u0301.txt", "y"));
            Assert.Throws<InvalidDataException>(() => PackageFiles.ExtractPackage(forms, Path.Combine(dir, "2"), null, cancel: TestContext.Current.CancellationToken));
        }
        finally { Directory.Delete(Path.GetDirectoryName(dir)!, true); }
    }

    [Fact]
    public void ZippingACheckoutDoesNotFollowSymlinks()
    {
        string root = TempDir();
        try
        {
            string repo = Path.Combine(root, "repo");
            Directory.CreateDirectory(repo);
            File.WriteAllText(Path.Combine(repo, "ok.txt"), "x");
            File.WriteAllText(Path.Combine(root, "secret.txt"), "secret");
            try { File.CreateSymbolicLink(Path.Combine(repo, "link.txt"), Path.Combine(root, "secret.txt")); }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }

            using var output = new MemoryStream();
            GitClient.WriteZip(repo, "abc", output, "repo", null, CancellationToken.None);

            output.Position = 0;
            using var zip = new ZipArchive(output);
            Assert.Equal(["package/ok.txt"], zip.Entries.Select(e => e.FullName));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void DateTagsAreNotVersions() => Assert.Null(PackageVersion.Latest(["2024-01-15", "2023-12-01"], includePreRelease: true));

    [Fact]
    public async Task TagListingReadsPastThreeHundredTags()
    {
        var client = new GitHubClient(new TagPages(350), apiBase: "https://api.test");

        IReadOnlyList<GitHubTag> tags = await client.ListTagsAsync("acme", "tool", CancellationToken.None);

        Assert.Equal(350, tags.Count);
        Assert.Equal("v0.0.349", PackageVersion.Latest(tags.Select(t => t.Name)));
    }

    private sealed class TagPages(int total) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int page = int.Parse(System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["page"] ?? "1");
            var items = Enumerable.Range((page - 1) * 100, 100).Where(n => n < total)
                .Select(n => $"{{\"name\":\"v0.0.{n}\",\"commit\":{{\"sha\":\"{n:x40}\"}}}}");
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("[" + string.Join(",", items) + "]", System.Text.Encoding.UTF8, "application/json") };
            if (page * 100 < total) response.Headers.Add("Link", $"<https://api.test/repos/acme/tool/tags?per_page=100&page={page + 1}>; rel=\"next\"");
            return Task.FromResult(response);
        }
    }
}
