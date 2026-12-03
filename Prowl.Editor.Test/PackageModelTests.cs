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
    [InlineData("github:acme/tool#feature/x", "acme", "tool", "feature/x", null)]
    public void GitHubSpecsInEveryCommonFormParse(string text, string owner, string repo, string? reference, string? subPath)
    {
        Assert.True(GitHubLocator.TryParse(text, out GitHubLocator locator, out string error), error);
        Assert.Equal(owner, locator.Owner);
        Assert.Equal(repo, locator.Repository);
        Assert.Equal(reference, locator.Ref);
        Assert.Equal(subPath, locator.SubPath);

        // The canonical spec reads back as the same package.
        Assert.True(GitHubLocator.TryParse(locator.ToSpec(), out GitHubLocator again, out _));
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
    [InlineData("https://gitlab.com/")]
    public void BadGitHubSpecsAreRejectedWithAReason(string text)
    {
        Assert.False(GitHubLocator.TryParse(text, out _, out string error));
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
        Assert.True(GitHubLocator.TryParse(text, out GitHubLocator locator, out string error), error);
        Assert.False(locator.IsGitHub);
        Assert.Equal(url, locator.Url);
        Assert.Equal(owner, locator.Owner);
        Assert.Equal(repo, locator.Repository);
        Assert.Equal(slug, locator.Slug);
        Assert.Equal(web, locator.WebUrl);
        Assert.Equal(reference, locator.Ref);
        Assert.Equal(subPath, locator.SubPath);

        // The canonical spec reads back as the same package.
        Assert.True(GitHubLocator.TryParse(locator.ToSpec(), out GitHubLocator again, out _));
        Assert.Equal(locator, again);
    }

    [Fact]
    public void GitHubWrittenAsAPlainGitAddressStillGoesThroughGitHub()
    {
        Assert.True(GitHubLocator.TryParse("ssh://git@github.com/acme/tool.git#v1", out GitHubLocator ssh));
        Assert.True(ssh.IsGitHub);
        Assert.Equal(("acme", "tool", "v1"), (ssh.Owner, ssh.Repository, ssh.Ref));

        Assert.True(GitHubLocator.TryParse("git+ssh://git@github.com/acme/tool.git", out GitHubLocator npm));
        Assert.True(npm.IsGitHub);
    }

    [Fact]
    public void AFolderOnThisComputerIsAGitAddress()
    {
        string folder = Path.Combine(Path.GetTempPath(), "My Repos", "tool");
        Assert.True(GitHubLocator.TryParse(folder + "#v1.0.0", out GitHubLocator locator, out string error), error);
        Assert.False(locator.IsGitHub);
        Assert.StartsWith("file://", locator.Url);
        Assert.DoesNotContain(' ', locator.ToSpec());
        Assert.Equal("tool", locator.Repository);
        Assert.Equal("v1.0.0", locator.Ref);
        Assert.Null(locator.WebUrl);
        Assert.True(GitHubLocator.TryParse(locator.ToSpec(), out GitHubLocator again));
        Assert.Equal(locator, again);
    }

    [Fact]
    public void TheSameRepositoryIsTheSamePackageHoweverItIsWritten()
    {
        GitHubLocator.TryParse("https://gitlab.com/acme/tool", out GitHubLocator plain);
        GitHubLocator.TryParse("https://GitLab.com/acme/tool.git#v2", out GitHubLocator withRef);
        GitHubLocator.TryParse("acme/tool", out GitHubLocator onGitHub);
        GitHubLocator.TryParse("https://gitlab.com/acme/tool?path=sub", out GitHubLocator subfolder);

        Assert.True(plain.SamePackageAs(withRef));
        Assert.False(plain.SamePackageAs(onGitHub));
        Assert.False(plain.SamePackageAs(subfolder));
        Assert.Equal("gitlab.com/acme", plain.Publisher);
        Assert.NotEqual(plain.Publisher, onGitHub.Publisher);
    }

    [Fact]
    public void ASubfolderPackageIsADifferentPackageOfTheSameRepository()
    {
        GitHubLocator.TryParse("acme/tool?path=a", out GitHubLocator a);
        GitHubLocator.TryParse("acme/tool?path=b#v1", out GitHubLocator b);
        GitHubLocator.TryParse("https://github.com/ACME/Tool.git?path=a#main", out GitHubLocator a2);

        Assert.False(a.SamePackageAs(b));
        Assert.True(a.SamePackageAs(a2));
    }

    [Fact]
    public void APackageFollowingABranchOfARepositoryWithoutTagsCanBeUpdated()
    {
        static InstalledPackage GitHub(string spec)
        {
            Assert.True(GitHubLocator.TryParse(spec, out GitHubLocator locator));
            return new InstalledPackage { Name = "com.acme.tool", Source = PackageSource.GitHub, GitHub = locator, Commit = "102abc2" };
        }

        // A newer commit on the default branch, and no release anywhere: the update goes to the newest commit.
        var newerCommit = new PackageStatus { UpdateAvailable = true, LatestVersion = null };
        Assert.True(Prowl.Editor.GUI.Panels.PackageManagerPanel.ShowsUpdateButton(GitHub("acme/tool"), newerCommit));
        Assert.True(Prowl.Editor.GUI.Panels.PackageManagerPanel.ShowsUpdateButton(GitHub("acme/tool#develop"), newerCommit));

        // Pinned to a release, it needs a newer release to go to.
        Assert.False(Prowl.Editor.GUI.Panels.PackageManagerPanel.ShowsUpdateButton(GitHub("acme/tool#1.0.0"), newerCommit));
        Assert.True(Prowl.Editor.GUI.Panels.PackageManagerPanel.ShowsUpdateButton(GitHub("acme/tool#1.0.0"),
            new PackageStatus { UpdateAvailable = true, LatestVersion = "1.1.0" }));

        // Nothing newer, nothing offered.
        Assert.False(Prowl.Editor.GUI.Panels.PackageManagerPanel.ShowsUpdateButton(GitHub("acme/tool"), new PackageStatus()));
    }

    // ---- Versions ----

    [Theory]
    [InlineData("1.0.0", "1.0.1")]
    [InlineData("1.9.0", "1.10.0")]
    [InlineData("1.0.0-alpha", "1.0.0")]
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1")]
    [InlineData("1.0.0-alpha.2", "1.0.0-alpha.10")]
    [InlineData("1.0.0-beta", "1.0.0-rc.1")]
    [InlineData("v1.2", "1.2.1")]
    [InlineData("1.2.3", "1.2.3.1")]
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
              "dependencies": { "com.acme.core": "https://github.com/acme/core.git#v1" },
              "nugetDependencies": { "Newtonsoft.Json": "13.0.3" },
            }
            """);

        Assert.Equal("Acme Tool", d.Title);
        Assert.Equal("Acme", d.Author);
        Assert.Equal("https://github.com/acme/core.git#v1", d.Dependencies["com.acme.core"]);
        Assert.Equal("13.0.3", d.NuGetDependencies["newtonsoft.json"]); // NuGet ids are case-insensitive

        PackageDescriptor again = PackageDescriptor.Parse(d.ToJson());
        Assert.Equal(d.Name, again.Name);
        Assert.Equal(d.Version, again.Version);
        Assert.Equal(d.Dependencies, again.Dependencies);
    }

    // ---- Manifest and lock ----

    [Fact]
    public void TheManifestKeepsPropertiesItDoesNotKnow()
    {
        string dir = TempDir();
        try
        {
            string path = Path.Combine(dir, "manifest.json");
            File.WriteAllText(path, """{ "dependencies": { "b": "acme/b", "a": "acme/a" }, "scopedRegistries": [ 1, 2 ] }""");

            ProjectManifest manifest = ProjectManifest.Load(path);
            manifest.Editable["a"] = true;
            manifest.Save(path);

            string text = File.ReadAllText(path);
            Assert.Contains("scopedRegistries", text);
            Assert.True(text.IndexOf("\"a\"", StringComparison.Ordinal) < text.IndexOf("\"b\"", StringComparison.Ordinal)); // sorted, for clean diffs
            Assert.True(ProjectManifest.Load(path).Editable["a"]);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void TheLockRoundTripsItsEntries()
    {
        string dir = TempDir();
        try
        {
            string path = Path.Combine(dir, "packages-lock.json");
            var lockFile = new PackageLock();
            lockFile.Packages["com.acme.tool"] = new PackageLockEntry { Spec = "acme/tool", Commit = new string('a', 40), IntroducedNuGet = ["X"] };
            lockFile.Save(path);

            PackageLockEntry entry = PackageLock.Load(path).Packages["com.acme.tool"];
            Assert.Equal(new string('a', 40), entry.Commit);
            Assert.Equal(["X"], entry.IntroducedNuGet!);
            Assert.DoesNotContain("origin", File.ReadAllText(path)); // unset fields are left out
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---- Directory.Build.props ----

    private const string PropsWithComments =
        "<Project>\r\n" +
        "  <!-- my packages -->\r\n" +
        "  <ItemGroup>\r\n" +
        "    <PackageReference Include=\"Keep.Me\" Version=\"1.0.0\" />\r\n" +
        "  </ItemGroup>\r\n" +
        "</Project>\r\n";

    [Fact]
    public void PropsEditsKeepTheRestOfTheFileAndItsLineEndings()
    {
        string dir = TempDir();
        try
        {
            string path = Path.Combine(dir, "Directory.Build.props");
            File.WriteAllText(path, PropsWithComments);

            Assert.True(NuGetPropsFile.Upsert(path, "Newtonsoft.Json", "13.0.3", editorOnly: false, template: PropsWithComments));
            Assert.False(NuGetPropsFile.Upsert(path, "Newtonsoft.Json", "13.0.3", editorOnly: false, template: PropsWithComments)); // nothing to do

            string text = File.ReadAllText(path);
            Assert.Contains("<!-- my packages -->", text);
            Assert.Contains("Keep.Me", text);
            Assert.DoesNotContain("\n", text.Replace("\r\n", "")); // every line still ends in CRLF
            Assert.Equal("13.0.3", NuGetPropsFile.Find(path, "newtonsoft.json")!.Value.Version);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ChangingScopeMovesTheReferenceAndEmptyGroupsGo()
    {
        string dir = TempDir();
        try
        {
            string path = Path.Combine(dir, "Directory.Build.props");
            File.WriteAllText(path, "<Project>\n</Project>\n");

            NuGetPropsFile.Upsert(path, "Tool.Lib", "1.0.0", editorOnly: true, template: "");
            Assert.True(NuGetPropsFile.Find(path, "Tool.Lib")!.Value.EditorOnly);
            Assert.Contains(NuGetPropsFile.EditorOnlyCondition, File.ReadAllText(path));

            NuGetPropsFile.Upsert(path, "Tool.Lib", "1.0.0", editorOnly: false, template: "");
            Assert.False(NuGetPropsFile.Find(path, "Tool.Lib")!.Value.EditorOnly);
            Assert.DoesNotContain(NuGetPropsFile.EditorOnlyCondition, File.ReadAllText(path));

            Assert.True(NuGetPropsFile.Remove(path, "Tool.Lib"));
            Assert.Empty(NuGetPropsFile.Read(path));
            Assert.DoesNotContain("ItemGroup", File.ReadAllText(path));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("Newtonsoft.Json", true)]
    [InlineData("Some_Lib-2", true)]
    [InlineData("bad id", false)]
    [InlineData("../evil", false)]
    [InlineData("", false)]
    public void NuGetIdsAreChecked(string id, bool valid) => Assert.Equal(valid, NuGetPropsFile.IsValidId(id));

    [Fact]
    public void TheClosestFrameworkWins()
    {
        Assert.Equal("net8.0", NuGetFrameworks.BestMatch(["net6.0", "net8.0", "netstandard2.0", "net12.0"], "net11.0"));
        Assert.Equal("netstandard2.1", NuGetFrameworks.BestMatch(["netstandard2.0", "netstandard2.1", "net48"], "net11.0"));
        Assert.Null(NuGetFrameworks.BestMatch(["net48", "net9.0-windows"], "net11.0"));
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
            int count = PackageFiles.ExtractPackage(zip, dir, subPath: null);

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
            Assert.Equal(2, PackageFiles.ExtractPackage(zip, dir, "Packages/core"));
            Assert.True(File.Exists(Path.Combine(dir, "A.cs")));
            Assert.False(File.Exists(Path.Combine(dir, "README.md")));

            using ZipArchive again = Zip(("repo-1/README.md", "x"));
            Assert.Throws<InvalidDataException>(() => PackageFiles.ExtractPackage(again, TempDir(), "Packages/missing"));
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
                Assert.Equal(1, PackageFiles.ExtractPackage(zip, dir, null));
            Assert.True(File.Exists(Path.Combine(dir, "ok.txt")));
            Assert.Empty(Directory.EnumerateFiles(parent, "evil*", SearchOption.AllDirectories));
            Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(parent)!, "evil*"));

            // A rooted entry is refused outright.
            if (OperatingSystem.IsWindows())
            {
                using ZipArchive rooted = Zip(("repo/ok.txt", "x"), ("repo/C:/evil.txt", "x"));
                Assert.Throws<InvalidDataException>(() => PackageFiles.ExtractPackage(rooted, Path.Combine(parent, "rooted"), null));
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
            Assert.Throws<InvalidDataException>(() => PackageFiles.ExtractPackage(zip, dir, null, new PackageFiles.Limits(MaxFiles: 2)));
            Assert.Throws<InvalidDataException>(() => PackageFiles.ExtractPackage(zip, TempDir(), null, new PackageFiles.Limits(MaxFileBytes: 1000)));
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
            string before = PackageFiles.ContentHash(dir);

            File.WriteAllText(Path.Combine(dir, "a.txt.meta"), "importer settings");
            Assert.Equal(before, PackageFiles.ContentHash(dir));

            File.WriteAllText(Path.Combine(dir, "a.txt"), "two");
            Assert.NotEqual(before, PackageFiles.ContentHash(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AFolderThatCantBeMovedIsAskedAboutByItsVisibleFilesFirst_NotACloneDotGitsAlone()
    {
        string dir = TempDir();
        try
        {
            string script = Path.Combine(dir, "Runtime", "Thing.cs");
            Directory.CreateDirectory(Path.GetDirectoryName(script)!);
            File.WriteAllText(script, "class Thing {}");
            for (int i = 0; i < 10; i++)
            {
                string gitObject = Path.Combine(dir, ".git", "objects", $"{i:x2}", "cdef");
                Directory.CreateDirectory(Path.GetDirectoryName(gitObject)!);
                File.WriteAllText(gitObject, "x");
            }

            Assert.Equal(script, Assert.Single(FolderHolders.FilesAsked(dir, max: 1)));
            string[] all = FolderHolders.FilesAsked(dir, max: 100);
            Assert.Equal(11, all.Length);
            Assert.Equal(script, all[0]);
        }
        finally
        {
            PackageFiles.DeleteDirectory(dir);
        }
    }

    [Fact]
    public void LockingAGitCloneMarksNoneOfItsFiles_AndUnlockingClearsEverythingSoItCanBeDeleted()
    {
        string dir = TempDir();
        try
        {
            string content = Path.Combine(dir, "Data", "a.txt");
            string meta = content + ".meta";
            string head = Path.Combine(dir, ".git", "HEAD");
            string gitObject = Path.Combine(dir, ".git", "objects", "ab", "cdef");
            foreach (string file in new[] { content, meta, head, gitObject })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, "x");
            }
            File.SetAttributes(gitObject, FileAttributes.ReadOnly); // as git writes its objects

            // git rewrites the files on a pull or a checkout, which on Windows fails on a read only one: a lock marks
            // none, and clears a mark one made before. git's own marks are git's.
            File.SetAttributes(content, FileAttributes.ReadOnly);
            PackageFiles.SetReadOnly(dir, true);
            Assert.False(new FileInfo(content).IsReadOnly);
            Assert.False(new FileInfo(meta).IsReadOnly);
            Assert.False(new FileInfo(head).IsReadOnly);
            Assert.True(new FileInfo(gitObject).IsReadOnly);

            // Without its .git, a lock marks its content as ever.
            Directory.Move(Path.Combine(dir, ".git"), Path.Combine(dir, ".git-away"));
            PackageFiles.SetReadOnly(dir, true);
            Assert.True(new FileInfo(content).IsReadOnly);
            Assert.False(new FileInfo(meta).IsReadOnly);
            Directory.Move(Path.Combine(dir, ".git-away"), Path.Combine(dir, ".git"));

            PackageFiles.SetReadOnly(dir, false);
            Assert.False(new FileInfo(content).IsReadOnly);
            Assert.False(new FileInfo(gitObject).IsReadOnly);

            File.SetAttributes(gitObject, FileAttributes.ReadOnly);
            PackageFiles.DeleteDirectory(dir);
            Assert.False(Directory.Exists(dir));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                PackageFiles.SetReadOnly(dir, false);
                Directory.Delete(dir, true);
            }
        }
    }

    [Fact]
    public void ARollBackThatFailsPartWayIsTriedAgainForWhatDidNotGoBackOnly()
    {
        string dir = TempDir();
        try
        {
            string root = Path.Combine(dir, "tx"), held = Path.Combine(dir, "held.txt"), other = Path.Combine(dir, "other.txt");
            File.WriteAllText(held, "held before");
            File.WriteAllText(other, "other before");
            var warnings = new List<string>();
            PackageTransaction change = PackageTransaction.Begin(root, [held, other], warnings.Add, scope: dir);
            File.WriteAllText(held, "held after");
            File.WriteAllText(other, "other after");

            // Open elsewhere, so it can't be put back.
            using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read))
                change.Rollback();
            Assert.Single(warnings);
            Assert.Equal("other before", File.ReadAllText(other));
            Assert.True(PackageTransaction.HasUnfinished(root));

            // Written by hand since: trying again leaves it, and puts back only the file that did not go back.
            File.WriteAllText(other, "edited by hand");
            Assert.True(PackageTransaction.RecoverIfInterrupted(root, scope: dir));
            Assert.Equal("held before", File.ReadAllText(held));
            Assert.Equal("edited by hand", File.ReadAllText(other));
            Assert.False(PackageTransaction.HasUnfinished(root));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AChangeThatCannotPutItsFilesAsideLeavesNothingToRollBack()
    {
        string dir = TempDir();
        try
        {
            string root = Path.Combine(dir, "tx"), held = Path.Combine(dir, "held.txt"), other = Path.Combine(dir, "other.txt");
            File.WriteAllText(held, "x");
            File.WriteAllText(other, "y");
            using (new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.ThrowsAny<IOException>(() => PackageTransaction.Begin(root, [other, held], scope: dir));
            Assert.False(PackageTransaction.HasUnfinished(root));
            Assert.Equal("y", File.ReadAllText(other));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ARollBackThatPutsEverythingBackLeavesNothingToFinish()
    {
        string dir = TempDir();
        try
        {
            string root = Path.Combine(dir, "tx"), file = Path.Combine(dir, "a.txt");
            File.WriteAllText(file, "before");
            PackageTransaction change = PackageTransaction.Begin(root, [file], scope: dir);
            File.WriteAllText(file, "after");

            change.Rollback();
            Assert.Equal("before", File.ReadAllText(file));
            Assert.False(PackageTransaction.HasUnfinished(root));
            Assert.False(Directory.Exists(root));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void FileChangesHeldBackStayQueuedUntilTheyAreLetThrough()
    {
        var watcher = new AssetWatcher();
        string assets = Path.Combine(Path.GetTempPath(), "Assets");
        string inPackages = Path.Combine(assets, "Packages", "a.txt"), script = Path.Combine(assets, "Scripts", "b.cs");
        watcher.QueueEvent(FileEventType.Created, inPackages);
        watcher.QueueEvent(FileEventType.Created, script);
        // Moved out of Assets/Packages: held as well, by where it came from.
        watcher.QueueEvent(FileEventType.Renamed, Path.Combine(assets, "c.txt"), Path.Combine(assets, "Packages", "c.txt"));

        List<FileEvent> first = watcher.DrainEvents(force: true, path => path.Contains("Packages"));
        Assert.Equal(script, Assert.Single(first).Path);

        // Let through later, the held events coalesce with what came after them.
        watcher.QueueEvent(FileEventType.Deleted, inPackages);
        FileEvent rename = Assert.Single(watcher.DrainEvents(force: true));
        Assert.Equal(FileEventType.Renamed, rename.Type);
        Assert.Empty(watcher.DrainEvents(force: true));
    }

    [Fact]
    public void TryingARollBackAgainLeavesAFileThatChangedSinceItFailed()
    {
        string dir = TempDir();
        try
        {
            string root = Path.Combine(dir, "tx"), file = Path.Combine(dir, "a.txt");
            File.WriteAllText(file, "before");
            PackageTransaction change = PackageTransaction.Begin(root, [file], _ => { }, scope: dir);
            File.WriteAllText(file, "after");
            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                change.Rollback();
            Assert.True(PackageTransaction.HasUnfinished(root));

            // A pull writes it before the roll back is tried again: the pull's is newer than the journal's.
            File.WriteAllText(file, "pulled");
            var notes = new List<string>();
            Assert.True(PackageTransaction.RecoverIfInterrupted(root, scope: dir, notes.Add));
            Assert.Equal("pulled", File.ReadAllText(file));
            Assert.Contains(notes, n => n.Contains("a.txt"));
            Assert.False(PackageTransaction.HasUnfinished(root));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void TheEndOfAChangeIsToldOnceWhetherItStandsOrIsRolledBack()
    {
        string dir = TempDir();
        try
        {
            string root = Path.Combine(dir, "tx"), file = Path.Combine(dir, "a.txt");
            File.WriteAllText(file, "x");
            int ended = 0;
            using (PackageTransaction change = PackageTransaction.Begin(root, [file], scope: dir))
            {
                change.Ended = () => ended++;
                change.Commit();
            }
            Assert.Equal(1, ended);

            using (PackageTransaction change = PackageTransaction.Begin(root, [file], scope: dir))
                change.Ended = () => ended++;
            Assert.Equal(2, ended);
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
                Assert.Throws<InvalidDataException>(() => PackageFiles.ExtractPackage(zip, Path.Combine(parent, Guid.NewGuid().ToString("N")), null));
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
                Assert.Throws<InvalidDataException>(() => PackageFiles.ExtractFile(zip.Entries[0], Path.Combine(parent, "a.dll"), 1024));
            }
        }
        finally { Directory.Delete(parent, true); }
    }

    [Fact]
    public void WhetherToKeepAFolderIsDecidedOnceItIsPutAside()
    {
        string dir = TempDir();
        try
        {
            string root = Path.Combine(dir, "tx"), target = Path.Combine(dir, "pkg"), keep = Path.Combine(dir, "kept");
            void Fill(string text)
            {
                Directory.CreateDirectory(target);
                File.WriteAllText(Path.Combine(target, "a.txt"), text);
            }

            // Judged where it was put aside, away from its place, and kept where the judge says.
            Fill("mine");
            string? judged = null;
            using (PackageTransaction change = PackageTransaction.Begin(root, [], _ => { }, scope: dir))
            {
                change.RemoveFolder(target, keepIf: aside =>
                {
                    Assert.False(Directory.Exists(target));
                    judged = File.ReadAllText(Path.Combine(aside, "a.txt"));
                    return keep;
                });
                change.Commit();
            }
            Assert.Equal("mine", judged);
            Assert.Equal("mine", File.ReadAllText(Path.Combine(keep, "a.txt")));

            // Refused by the judge: the change rolls back, and the folder is where it was.
            Fill("edited");
            using (PackageTransaction change = PackageTransaction.Begin(root, [], _ => { }, scope: dir))
                Assert.Throws<PackageException>(() => change.RemoveFolder(target, keepIf: _ => throw new PackageException("has changes")));
            Assert.Equal("edited", File.ReadAllText(Path.Combine(target, "a.txt")));

            // Kept, then rolled back: it comes back from where it was kept.
            using (PackageTransaction change = PackageTransaction.Begin(root, [], _ => { }, scope: dir))
                change.RemoveFolder(target, keepIf: _ => Path.Combine(dir, "kept2"));
            Assert.Equal("edited", File.ReadAllText(Path.Combine(target, "a.txt")));
            Assert.False(Directory.Exists(Path.Combine(dir, "kept2")));

            // The move to where it's kept fails after the journal says it's there: it comes back from where it was put aside.
            File.WriteAllText(Path.Combine(dir, "afile"), "");
            using (PackageTransaction change = PackageTransaction.Begin(root, [], _ => { }, scope: dir))
                Assert.ThrowsAny<IOException>(() => change.RemoveFolder(target, keepIf: _ => Path.Combine(dir, "afile", "kept3")));
            Assert.Equal("edited", File.ReadAllText(Path.Combine(target, "a.txt")));
            Assert.False(PackageTransaction.HasUnfinished(root));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ANewFolderIsNeverPlacedOverOneThatAppeared()
    {
        string dir = TempDir();
        try
        {
            string root = Path.Combine(dir, "tx"), target = Path.Combine(dir, "pkg"), staged = Path.Combine(dir, "staged");
            Directory.CreateDirectory(staged);
            File.WriteAllText(Path.Combine(staged, "new.txt"), "new");

            // Appeared after the look for it: the move fails, and the roll back leaves it as it is.
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "mine.txt"), "mine");
            using (PackageTransaction change = PackageTransaction.Begin(root, [], _ => { }, scope: dir))
                Assert.ThrowsAny<IOException>(() => change.ReplaceFolder(staged, target, isNew: true));
            Assert.Equal("mine", File.ReadAllText(Path.Combine(target, "mine.txt")));
            Assert.False(File.Exists(Path.Combine(target, "new.txt")));
            Assert.False(PackageTransaction.HasUnfinished(root));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ARollBackKeepsWhatAppearedWhereTheOldFolderGoesBack()
    {
        string dir = TempDir();
        try
        {
            string root = Path.Combine(dir, "Library", "PackageManager", "Transaction");
            string target = Path.Combine(dir, "Assets", "Packages", "pkg"), backup = Path.Combine(root, "folders", "0");
            void Journal(string? backupAt) => File.WriteAllText(Path.Combine(root, "journal.json"), JsonSerializer.Serialize(new
            {
                Files = Array.Empty<object>(),
                Folders = new[] { new { Target = target, Backup = backupAt, Kept = false, Aside = (string?)null } },
                CreatedFolders = Array.Empty<string>(),
            }));

            // The editor died after the old folder went aside, and before the new one was placed; then a folder
            // appeared there, as by a copy by hand. The old one goes back, and what appeared is kept beside the backups.
            Directory.CreateDirectory(backup);
            File.WriteAllText(Path.Combine(backup, "a.txt"), "old");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "mine.txt"), "mine");
            Journal(backup);
            var notes = new List<string>();
            Assert.True(PackageTransaction.RecoverIfInterrupted(root, dir, notes.Add));
            Assert.Equal("old", File.ReadAllText(Path.Combine(target, "a.txt")));
            Assert.False(File.Exists(Path.Combine(target, "mine.txt")));
            string kept = Assert.Single(Directory.GetDirectories(Path.Combine(dir, "Library", "PackageManager", "Backups")));
            Assert.Equal("mine", File.ReadAllText(Path.Combine(kept, "mine.txt")));
            Assert.Contains(notes, n => n.Contains("appeared"));

            // Nothing was there before, and the change never placed its own: what is there is left alone.
            Directory.CreateDirectory(root);
            Journal(null);
            Assert.True(PackageTransaction.RecoverIfInterrupted(root, dir));
            Assert.Equal("old", File.ReadAllText(Path.Combine(target, "a.txt")));

            // The editor died after moving its new folder in, before writing that down: the folder holds the change's
            // token, so it is the change's own, and goes. The token is never one of the package's files.
            File.WriteAllText(Path.Combine(target, PackageTransaction.PlacingTokenName), "t1");
            Assert.DoesNotContain(PackageTransaction.PlacingTokenName, PackageFiles.ContentFiles(target));
            WriteFolderJournal(root, target, backup: null, token: "t1");
            Assert.True(PackageTransaction.RecoverIfInterrupted(root, dir));
            Assert.False(Directory.Exists(target));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AFolderAChangeNeverPlacedStaysWhateverBecameOfWhatItStaged()
    {
        string dir = TempDir();
        try
        {
            string root = Path.Combine(dir, "Library", "PackageManager", "Transaction");
            string target = Path.Combine(dir, "Assets", "Packages", "pkg");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "a.txt"), "edited");
            // A token another change left in it, whose deletion failed: not this change's.
            File.WriteAllText(Path.Combine(target, PackageTransaction.PlacingTokenName), "older");

            // The editor died after writing down that the old folder would go aside, before moving it. The staged folder
            // and the work folder around it may be gone since (tidied by another editor): the folder there is the old
            // one, with the user's edits, and stays.
            WriteFolderJournal(root, target, backup: Path.Combine(root, "folders", "0"), token: "t2");
            Assert.True(PackageTransaction.RecoverIfInterrupted(root, dir));
            Assert.Equal("edited", File.ReadAllText(Path.Combine(target, "a.txt")));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ARollBackCutShortAndRunAgainKeepsTheFolderItPutBack()
    {
        // Only Windows refuses to move a folder with a file in it held open, or to write over a read-only journal.
        if (!OperatingSystem.IsWindows()) return;
        string dir = TempDir();
        try
        {
            string root = Path.Combine(dir, "Library", "PackageManager", "Transaction");
            string target = Path.Combine(dir, "Assets", "Packages", "pkg"), backup = Path.Combine(root, "folders", "0");
            Directory.CreateDirectory(backup);
            File.WriteAllText(Path.Combine(backup, "a.txt"), "old");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "a.txt"), "new");
            File.WriteAllText(Path.Combine(target, PackageTransaction.PlacingTokenName), "t1");
            WriteFolderJournal(root, target, backup, token: "t1");
            string journal = Path.Combine(root, "journal.json");

            // The journal can't be written at all, as when a sync client holds it. The change's folder goes, then the
            // old one can't go back while a file in it is held open.
            File.SetAttributes(journal, FileAttributes.ReadOnly);
            using (new FileStream(Path.Combine(backup, "a.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.ThrowsAny<AggregateException>(() => PackageTransaction.RecoverIfInterrupted(root, dir));
            Assert.False(Directory.Exists(target));

            // Run again over the same journal: the old folder goes back, and the journal still can't go.
            Assert.Throws<PackageException>(() => PackageTransaction.RecoverIfInterrupted(root, dir));
            Assert.Equal("old", File.ReadAllText(Path.Combine(target, "a.txt")));

            // And once more, the journal writable now and saying all it said at first: the folder that went back
            // doesn't hold the change's token, so it stays.
            File.SetAttributes(journal, FileAttributes.Normal);
            Assert.True(PackageTransaction.RecoverIfInterrupted(root, dir));
            Assert.Equal("old", File.ReadAllText(Path.Combine(target, "a.txt")));
            Assert.False(PackageTransaction.HasUnfinished(root));
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void AFolderThatCantBeMovedSaysWhatHasAFileInItOpen()
    {
        // Only Windows refuses to move a folder with something inside it held open.
        if (!OperatingSystem.IsWindows()) return;
        string dir = TempDir();
        try
        {
            string package = Path.Combine(dir, "Assets", "Packages", "pkg"), held = Path.Combine(package, "Runtime", "a.cs");
            Directory.CreateDirectory(Path.GetDirectoryName(held)!);
            File.WriteAllText(held, "x");
            Directory.CreateDirectory(Path.Combine(dir, "Library"));
            Exception ex;
            using (new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                ex = Assert.ThrowsAny<Exception>(() => PackageFiles.MoveDirectory(package, Path.Combine(dir, "Library", "moved")));

            // The user is told which folder, by its place in the project, and what has which file open.
            string said = PackageManager.Describe(ex);
            Assert.Contains("'Assets/Packages/pkg'", said);
            Assert.Contains("this editor has Runtime/a.cs open", said);
            Assert.DoesNotContain(dir, said);
            Assert.True(File.Exists(held));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AFolderHeldWithNoFileInItOpenSaysWhatUsuallyHoldsOne()
    {
        if (!OperatingSystem.IsWindows()) return;
        string dir = TempDir();
        try
        {
            // A folder inside held open, as a terminal holds its current folder: no file is open, so nothing can be
            // named, and the message says what most often holds one.
            string package = Path.Combine(dir, "Assets", "Packages", "pkg"), inside = Path.Combine(package, "Runtime");
            Directory.CreateDirectory(inside);
            File.WriteAllText(Path.Combine(inside, "a.cs"), "x");
            Directory.CreateDirectory(Path.Combine(dir, "Library"));
            Exception ex;
            using (Microsoft.Win32.SafeHandles.SafeFileHandle handle = OpenFolder(inside))
            {
                Assert.False(handle.IsInvalid);
                ex = Assert.ThrowsAny<Exception>(() => PackageFiles.MoveDirectory(package, Path.Combine(dir, "Library", "moved")));
            }

            string said = PackageManager.Describe(ex);
            Assert.Contains("'Assets/Packages/pkg'", said);
            Assert.Contains("File Explorer window", said);
            Assert.Contains("terminal", said);
            Assert.DoesNotContain("another program", said);

            // Let go of, it moves.
            PackageFiles.MoveDirectory(package, Path.Combine(dir, "Library", "moved"));
            Assert.True(File.Exists(Path.Combine(dir, "Library", "moved", "Runtime", "a.cs")));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AFolderIsNamedFromAssetsOrLibraryOn()
    {
        string root = Path.Combine(Path.GetTempPath(), "proj");
        Assert.Equal("Assets/Packages/pkg", FolderHolders.Label(Path.Combine(root, "Assets", "Packages", "pkg")));
        Assert.Equal("Library/PackageManager/Transaction/folders/0",
            FolderHolders.Label(Path.Combine(root, "Library", "PackageManager", "Transaction", "folders", "0")));
        string elsewhere = Path.Combine(root, "Other", "pkg");
        Assert.Equal(elsewhere, FolderHolders.Label(elsewhere));
    }

    // A folder opened the way a terminal holds its current one: others may read and write in it, but not move it.
    private static Microsoft.Win32.SafeHandles.SafeFileHandle OpenFolder(string path)
        => CreateFileW(path, 0x80000000 /* GENERIC_READ */, 0x1 | 0x2 /* share read, write */, IntPtr.Zero, 3 /* OPEN_EXISTING */,
            0x02000000 /* BACKUP_SEMANTICS */, IntPtr.Zero);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [Fact]
    public void AChangesFolderPutAsideByTheSameChangeGoesWhenItRollsBack()
    {
        string dir = TempDir();
        try
        {
            string root = Path.Combine(dir, "Library", "PackageManager", "Transaction");
            string target = Path.Combine(dir, "Assets", "Packages", "pkg");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "a.txt"), "old");
            string staged = Path.Combine(dir, "staged");
            Directory.CreateDirectory(staged);
            File.WriteAllText(Path.Combine(staged, "a.txt"), "new");

            // Placed, then taken away again in the same change: rolled back, the old folder is what is left.
            using (PackageTransaction change = PackageTransaction.Begin(root, [], scope: dir))
            {
                change.ReplaceFolder(staged, target);
                Assert.True(File.Exists(Path.Combine(target, PackageTransaction.PlacingTokenName))); // until it commits
                change.RemoveFolder(target);
            }
            Assert.Equal("old", File.ReadAllText(Path.Combine(target, "a.txt")));
            Assert.False(File.Exists(Path.Combine(target, PackageTransaction.PlacingTokenName)));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AnEmptiedJournalIsNothingToRollBack()
    {
        string dir = TempDir();
        try
        {
            string root = Path.Combine(dir, "Library", "PackageManager", "Transaction");
            WriteJournal(root, new { Files = Array.Empty<object>(), Folders = Array.Empty<object>(), CreatedFolders = Array.Empty<string>() });
            // Nothing unfinished either, so changes aren't kept waiting on it.
            Assert.False(PackageTransaction.HasUnfinished(root));
            Assert.False(PackageTransaction.RecoverIfInterrupted(root, dir));
            Assert.False(Directory.Exists(root));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ACentralFileAboveTheProjectSetsItsVersionsAndIsNeverHidden()
    {
        string dir = TempDir();
        try
        {
            string project = Path.Combine(dir, "Game");
            Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(dir, NuGetPropsFile.CentralFileName), """
                <Project>
                  <ItemGroup>
                    <PackageVersion Include="Fake.Core" Version="2.0.0" />
                  </ItemGroup>
                </Project>
                """);
            string props = Path.Combine(project, "Directory.Build.props");
            File.WriteAllText(props, """
                <Project>
                  <PropertyGroup>
                    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                  </PropertyGroup>
                </Project>
                """);

            // Declared in the project, but MSBuild takes the versions from the file above: one made here would hide them.
            Assert.Equal(NuGetVersioning.CentralElsewhere, NuGetPropsFile.VersioningOf(props));
            Assert.Equal("2.0.0", NuGetPropsFile.CentralVersion(props, "fake.core"));

            // A reference at the version set there is the project's to add, and to move between groups; another
            // version is the other file's to set.
            Assert.True(NuGetPropsFile.Upsert(props, "Fake.Core", "2.0.0", editorOnly: false, "<Project />"));
            Assert.Contains("""<PackageReference Include="Fake.Core" />""", File.ReadAllText(props));
            Assert.Throws<PackageException>(() => NuGetPropsFile.Upsert(props, "Fake.Core", "3.0.0", editorOnly: false, "<Project />"));
            Assert.True(NuGetPropsFile.Upsert(props, "Fake.Core", "2.0.0", editorOnly: true, "<Project />"));
            Assert.True(NuGetPropsFile.Find(props, "Fake.Core")!.Value.EditorOnly);
            Assert.False(File.Exists(Path.Combine(project, NuGetPropsFile.CentralFileName)));

            // A version the project's reference carries itself (a VersionOverride) is the project's, and changes.
            File.WriteAllText(props, File.ReadAllText(props).Replace("""<PackageReference Include="Fake.Core" />""", """<PackageReference Include="Fake.Core" VersionOverride="2.5.0" />"""));
            Assert.Equal("2.5.0", NuGetPropsFile.Find(props, "Fake.Core")!.Value.Version);
            Assert.True(NuGetPropsFile.Upsert(props, "Fake.Core", "3.0.0", editorOnly: true, "<Project />"));
            Assert.Contains("""VersionOverride="3.0.0" """, File.ReadAllText(props));

            // MSBuild imports the nearest: the one above, until the project has its own.
            Assert.Equal(Path.Combine(dir, NuGetPropsFile.CentralFileName), NuGetPropsFile.ImportedCentralFile(project));
            File.WriteAllText(Path.Combine(project, NuGetPropsFile.CentralFileName), "<Project />");
            Assert.Equal(Path.Combine(project, NuGetPropsFile.CentralFileName), NuGetPropsFile.ImportedCentralFile(project));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void CentralPackageManagementIsOnlyWhereSomethingTurnsItOn()
    {
        string dir = TempDir();
        try
        {
            string project = Path.Combine(dir, "Game");
            Directory.CreateDirectory(project);
            string props = Path.Combine(project, "Directory.Build.props"), own = Path.Combine(project, NuGetPropsFile.CentralFileName);
            string above = Path.Combine(dir, NuGetPropsFile.CentralFileName);
            const string On = "<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup></Project>";
            void Props(bool versionless) => File.WriteAllText(props, versionless
                ? """<Project><ItemGroup><PackageReference Include="Fake.Typo" /></ItemGroup></Project>"""
                : """<Project><ItemGroup><PackageReference Include="Fake.Core" Version="1.0.0" /></ItemGroup></Project>""");

            // The project's own file sets versions once it, or Directory.Build.props, turns it on: a reference without
            // a version alone doesn't, as MSBuild wouldn't read the versions written there.
            File.WriteAllText(own, "<Project />");
            Props(versionless: true);
            Assert.Equal(NuGetVersioning.PerReference, NuGetPropsFile.VersioningOf(props));
            Props(versionless: false);
            Assert.Equal(NuGetVersioning.PerReference, NuGetPropsFile.VersioningOf(props));
            File.WriteAllText(own, On);
            Assert.Equal(NuGetVersioning.Central, NuGetPropsFile.VersioningOf(props));
            File.Delete(own);

            // The same for one above the project, which sets them, there, once it turns it on.
            File.WriteAllText(above, "<Project />");
            Props(versionless: true);
            Assert.Equal(NuGetVersioning.PerReference, NuGetPropsFile.VersioningOf(props));
            Assert.True(NuGetPropsFile.Upsert(props, "Fake.Json", "1.0.0", editorOnly: false, "<Project />"));
            Assert.Equal("1.0.0", NuGetPropsFile.Find(props, "Fake.Json")!.Value.Version);
            File.WriteAllText(above, On);
            Assert.Equal(NuGetVersioning.CentralElsewhere, NuGetPropsFile.VersioningOf(props));
            // One that can't be read is taken to set the versions references here go without, rather than hidden.
            File.WriteAllText(above, "<Project>");
            Assert.Equal(NuGetVersioning.CentralElsewhere, NuGetPropsFile.VersioningOf(props));
            Props(versionless: false);
            Assert.Equal(NuGetVersioning.PerReference, NuGetPropsFile.VersioningOf(props));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AVersionSetAboveAsARangeIsTakenAsItIs()
    {
        string dir = TempDir();
        try
        {
            string project = Path.Combine(dir, "Game");
            Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(dir, NuGetPropsFile.CentralFileName), """
                <Project>
                  <PropertyGroup>
                    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageVersion Include="Fake.Core" Version="[1.0.0,2.0.0)" />
                  </ItemGroup>
                </Project>
                """);
            string props = Path.Combine(project, "Directory.Build.props");

            // Nothing about the version is written here, so it goes in as that file sets it; only a version written must parse.
            Assert.True(NuGetPropsFile.Upsert(props, "Fake.Core", "[1.0.0,2.0.0)", editorOnly: false, "<Project />"));
            Assert.Contains("""<PackageReference Include="Fake.Core" />""", File.ReadAllText(props));
            Assert.Throws<PackageException>(() => NuGetPropsFile.Upsert(props, "Fake.Core", "not-a-version", editorOnly: false, "<Project />"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ThePackageCacheKeyFollowsWhatThePropsFilesHold()
    {
        string dir = TempDir();
        try
        {
            string props = Path.Combine(dir, "Directory.Build.props"), central = Path.Combine(dir, NuGetPropsFile.CentralFileName);
            File.WriteAllText(props, "<Project />");
            string Key(string? centralFile) => Prowl.Editor.Projects.Scripting.NuGetReferenceResolver.InputsKey(props, centralFile);
            string none = Key(null);

            File.WriteAllText(central, """<Project><ItemGroup><PackageVersion Include="A" Version="1.0.0" /></ItemGroup></Project>""");
            string first = Key(central);
            Assert.NotEqual(none, first);
            DateTime time = File.GetLastWriteTimeUtc(central);

            // Changed mid-change, then put back as it was with its old time, as a roll back does: each is told apart.
            File.WriteAllText(central, """<Project><ItemGroup><PackageVersion Include="A" Version="2.0.0" /></ItemGroup></Project>""");
            File.SetLastWriteTimeUtc(central, time);
            string half = Key(central);
            Assert.NotEqual(first, half);
            File.WriteAllText(central, """<Project><ItemGroup><PackageVersion Include="A" Version="1.0.0" /></ItemGroup></Project>""");
            File.SetLastWriteTimeUtc(central, time.AddDays(-1));
            Assert.Equal(first, Key(central));

            // Gone again: what MSBuild imports now is nothing, or a file elsewhere.
            File.Delete(central);
            Assert.Equal(none, Key(null));
            Assert.NotEqual(first, Key(central));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AReferenceWithoutAVersionAndNoCentralFileKeepsNothingElseFromBeingAdded()
    {
        string dir = TempDir();
        try
        {
            string props = Path.Combine(dir, "Directory.Build.props");
            File.WriteAllText(props, """
                <Project>
                  <ItemGroup>
                    <PackageReference Include="Fake.Typo" />
                  </ItemGroup>
                </Project>
                """);
            // No Directory.Packages.props anywhere: a reference written without a version, not central management.
            Assert.Equal(NuGetVersioning.PerReference, NuGetPropsFile.VersioningOf(props));
            Assert.Null(NuGetPropsFile.CentralFile(props));
            Assert.True(NuGetPropsFile.Upsert(props, "Fake.Json", "1.0.0", editorOnly: false, "<Project />"));
            Assert.Equal("1.0.0", NuGetPropsFile.Find(props, "Fake.Json")!.Value.Version);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ARollBackTellsWhereItKeptAFolderEvenWhenSomethingElseFailsToGoBack()
    {
        string dir = TempDir();
        try
        {
            string root = Path.Combine(dir, "Library", "PackageManager", "Transaction");
            string target = Path.Combine(dir, "Assets", "Packages", "pkg"), backup = Path.Combine(root, "folders", "0");
            Directory.CreateDirectory(backup);
            File.WriteAllText(Path.Combine(backup, "a.txt"), "old");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "mine.txt"), "mine");
            // A file to put back where there's a folder now, which can't be done.
            string blocked = Path.Combine(dir, "Packages", "manifest.json"), copy = Path.Combine(root, "files", "0");
            Directory.CreateDirectory(blocked);
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.WriteAllText(copy, "{}");
            WriteJournal(root, new
            {
                Files = new[] { new { Path = blocked, Copy = (string?)copy, Left = (string?)null } },
                Folders = new[] { new { Target = target, Backup = (string?)backup, Kept = false, Aside = (string?)null, Token = (string?)null } },
                CreatedFolders = Array.Empty<string>(),
            });

            var notes = new List<string>();
            Assert.ThrowsAny<AggregateException>(() => PackageTransaction.RecoverIfInterrupted(root, dir, notes.Add));
            Assert.Contains(notes, n => n.Contains("appeared"));
            Assert.Equal("old", File.ReadAllText(Path.Combine(target, "a.txt")));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void WriteJournal(string root, object journal)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "journal.json"), JsonSerializer.Serialize(journal));
    }

    [Fact]
    public void AJournalThatWouldTakeAwayMoreThanAPackageFolderIsNotFollowed()
    {
        string dir = TempDir();
        try
        {
            string root = Path.Combine(dir, "Library", "PackageManager", "Transaction");
            string install = Path.Combine(dir, "Assets", "Packages");
            Directory.CreateDirectory(Path.Combine(install, "mine"));
            File.WriteAllText(Path.Combine(install, "mine", "a.txt"), "mine");
            // A corrupt journal saying the change placed all of Assets/Packages.
            WriteJournal(root, new
            {
                Files = Array.Empty<object>(),
                Folders = new[] { new { Target = install, Backup = (string?)null, Kept = false, Aside = (string?)null, Token = (string?)"t" } },
                CreatedFolders = Array.Empty<string>(),
            });
            bool PackageFolder(string path) => string.Equals(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))),
                Path.GetFullPath(install), StringComparison.OrdinalIgnoreCase);

            Assert.Throws<PackageException>(() => PackageTransaction.RecoverIfInterrupted(root, dir, allowedTarget: PackageFolder));
            Assert.Equal("mine", File.ReadAllText(Path.Combine(install, "mine", "a.txt")));

            // Nor one that would move another package's folder onto the target as the old one.
            WriteFolderJournal(root, Path.Combine(install, "gone"), backup: Path.Combine(install, "mine"), token: null);
            Assert.Throws<PackageException>(() => PackageTransaction.RecoverIfInterrupted(root, dir, allowedTarget: PackageFolder));
            Assert.Equal("mine", File.ReadAllText(Path.Combine(install, "mine", "a.txt")));
            Assert.False(Directory.Exists(Path.Combine(install, "gone")));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void WriteFolderJournal(string root, string target, string? backup, string? token) => WriteJournal(root, new
    {
        Files = Array.Empty<object>(),
        Folders = new[] { new { Target = target, Backup = backup, Kept = false, Aside = (string?)null, Token = token } },
        CreatedFolders = Array.Empty<string>(),
    });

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
        var locator = new GitHubLocator("acme", "mono", "v1.0.0", "My Packages/c#tool");

        Assert.True(GitHubLocator.TryParse(locator.ToSpec(), out GitHubLocator parsed, out string error), error);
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
            Assert.Equal(PackageFiles.ContentHash(lf), PackageFiles.ContentHash(crlf));

            // A NUL byte marks a binary file, whose bytes count as they are.
            File.WriteAllBytes(Path.Combine(lf, "b.bin"), [0, 1, (byte)'\n']);
            File.WriteAllBytes(Path.Combine(crlf, "b.bin"), [0, 1, (byte)'\r', (byte)'\n']);
            Assert.NotEqual(PackageFiles.ContentHash(lf), PackageFiles.ContentHash(crlf));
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
            Assert.Equal(PackageFiles.ContentHash(a), PackageFiles.ContentHash(b));

            File.WriteAllText(Path.Combine(a, "big.txt"), head + "\rend");
            Assert.NotEqual(PackageFiles.ContentHash(a), PackageFiles.ContentHash(b));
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
}
