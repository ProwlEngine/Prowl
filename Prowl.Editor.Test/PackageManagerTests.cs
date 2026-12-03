// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>
/// The package manager end to end, against a fake GitHub and NuGet: installing, updating, locking, local copies,
/// removing, restoring a fresh clone, and the asset database refusing to touch a locked package.
/// </summary>
public sealed class PackageManagerTests : EditorTestHarness
{
    private readonly FakePackageServer _server = new();
    private readonly TestPackageHost _host = new();
    private readonly PackageManager _manager;

    // github.com packages through the fake GitHub API, never through git (GitPackageTests covers that).
    internal static GitClient ApiOnly => new() { GitHubBase = null };

    public PackageManagerTests()
    {
        var http = new HttpClient(_server);
        _manager = PackageManager.Attach(Project, _host,
            new GitHubClient(http, token: null, FakePackageServer.ApiBase, FakePackageServer.CodeloadBase),
            new NuGetClient(http, FakePackageServer.NuGetIndex), restoreMissing: false, git: ApiOnly);
    }

    public override void Dispose()
    {
        PackageManager.Detach();
        // Locked packages are read-only on disk, which would stop the test project being deleted.
        if (Directory.Exists(_manager.InstallRoot)) PackageFiles.SetReadOnly(_manager.InstallRoot, false);
        if (Directory.Exists(_manager.AssetsInstallRoot)) PackageFiles.SetReadOnly(_manager.AssetsInstallRoot, false);
        base.Dispose();
    }

    private static PackageOperation Run(PackageOperation operation)
    {
        Assert.True(operation.Completion.Wait(TimeSpan.FromSeconds(60)), $"'{operation.Title}' did not finish.");
        Assert.True(operation.State == PackageOperationState.Succeeded, $"'{operation.Title}' {operation.State}: {operation.Error}");
        return operation;
    }

    private static PackageOperation RunExpectingFailure(PackageOperation operation)
    {
        Assert.True(operation.Completion.Wait(TimeSpan.FromSeconds(60)), $"'{operation.Title}' did not finish.");
        Assert.Equal(PackageOperationState.Failed, operation.State);
        return operation;
    }

    private string PackageFile(string name, string relative) => Path.Combine(_manager.InstallRoot, name, relative);

    private static string ToolPackageJson(string version, string extra = "")
        => $$"""{ "name": "com.acme.tool", "displayName": "Acme Tool", "version": "{{version}}" {{extra}} }""";

    // ---- Adding from GitHub ----

    [Fact]
    public void AddingFromGitHubInstallsTheFilesPinnedToACommit()
    {
        string commit = _server.Commit("acme/tool", "main", new()
        {
            ["package.json"] = ToolPackageJson("1.0.0"),
            ["Runtime/Tool.cs"] = "public class Tool {}",
            [".github/ci.yml"] = "ignored",
        });

        PackageOperation op = Run(_manager.AddFromGitHub("https://github.com/acme/tool.git"));

        Assert.Equal("com.acme.tool", op.InstalledName);
        Assert.True(File.Exists(PackageFile("com.acme.tool", "Runtime/Tool.cs")));
        Assert.False(Directory.Exists(PackageFile("com.acme.tool", ".github")));

        Assert.Equal("https://github.com/acme/tool.git", ProjectManifest.Load(_manager.ManifestPath).Dependencies["com.acme.tool"]);
        Assert.Equal(commit, PackageLock.Load(_manager.LockPath).Packages["com.acme.tool"].Commit);

        InstalledPackage package = _manager.Find("com.acme.tool")!;
        Assert.Equal(PackageSource.GitHub, package.Source);
        Assert.Equal("Acme Tool", package.Title);
        Assert.Equal("1.0.0", package.Version);
        Assert.True(package.IsLocked);
    }

    [Fact]
    public void PackageFilesGetTheSameGuidsOnEveryMachine()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Runtime/Tool.cs"] = "class Tool {}" });

        Run(_manager.AddFromGitHub("acme/tool"));

        string meta = File.ReadAllText(PackageFile("com.acme.tool", "Runtime/Tool.cs") + ".meta");
        Assert.Contains(PackageFiles.StableGuid("com.acme.tool", "Runtime/Tool.cs").ToString(), meta);
    }

    [Fact]
    public void UpdatingKeepsTheGuidsOfFilesThatStay()
    {
        _server.Commit("acme/tool", "v1.0.0", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Runtime/Tool.cs"] = "class Tool {}" });
        _server.Commit("acme/tool", "v1.1.0", new() { ["package.json"] = ToolPackageJson("1.1.0"), ["Runtime/Tool.cs"] = "class Tool { int x; }", ["Runtime/New.cs"] = "class New {}" });

        Run(_manager.AddFromGitHub("acme/tool#v1.0.0"));
        Assets.Refresh();
        Guid before = Assets.PathToGuid("Packages/com.acme.tool/Runtime/Tool.cs");
        Assert.NotEqual(Guid.Empty, before);

        Run(_manager.ChangeVersion("com.acme.tool", "v1.1.0"));
        Assets.Refresh();

        Assert.Equal("1.1.0", _manager.Find("com.acme.tool")!.Version);
        Assert.Equal(before, Assets.PathToGuid("Packages/com.acme.tool/Runtime/Tool.cs"));
        Assert.True(File.Exists(PackageFile("com.acme.tool", "Runtime/New.cs")));
        Assert.Equal("https://github.com/acme/tool.git#v1.1.0", ProjectManifest.Load(_manager.ManifestPath).Dependencies["com.acme.tool"]);
    }

    [Fact]
    public void ARepositoryWithoutAPackageJsonStillInstallsUnderADerivedName()
    {
        _server.Commit("acme/Cool-Thing", "main", new() { ["Scripts/A.cs"] = "class A {}" });

        PackageOperation op = Run(_manager.AddFromGitHub("acme/Cool-Thing"));

        Assert.Equal("com.github.acme.cool-thing", op.InstalledName);
        Assert.NotEmpty(op.Warnings);
    }

    [Fact]
    public void ASubfolderOfARepositoryCanBeThePackage()
    {
        _server.Commit("acme/mono", "main", new()
        {
            ["README.md"] = "repo readme",
            ["Packages/core/package.json"] = """{ "name": "com.acme.core", "version": "2.0.0" }""",
            ["Packages/core/Core.cs"] = "class Core {}",
        });

        Run(_manager.AddFromGitHub("https://github.com/acme/mono.git?path=/Packages/core"));

        Assert.True(File.Exists(PackageFile("com.acme.core", "Core.cs")));
        Assert.False(File.Exists(PackageFile("com.acme.core", "README.md")));
    }

    [Fact]
    public void DependenciesInstallFirstAndBringTheirNuGetPackages()
    {
        _server.Commit("acme/core", "main", new() { ["package.json"] = """{ "name": "com.acme.core", "version": "1.0.0" }""" });
        _server.Commit("acme/tool", "main", new()
        {
            ["package.json"] = ToolPackageJson("1.0.0", """, "dependencies": { "com.acme.core": "acme/core" }, "nugetDependencies": { "Fake.Json": "2.0.0" }"""),
        });
        _server.NuGet("Fake.Json", "1.0.0", "2.0.0", "2.1.0");

        Run(_manager.AddFromGitHub("acme/tool"));

        Assert.NotNull(_manager.Find("com.acme.core"));
        Assert.Equal("2.0.0", NuGetPropsFile.Find(_manager.PropsPath, "Fake.Json")!.Value.Version);
        Assert.Equal(["Fake.Json"], PackageLock.Load(_manager.LockPath).Packages["com.acme.tool"].IntroducedNuGet!);
        Assert.Single(_manager.DependentsOf("com.acme.core"));
    }

    [Fact]
    public void AMissingRepositoryFailsWithAClearMessageAndLeavesNothingBehind()
    {
        PackageOperation op = RunExpectingFailure(_manager.AddFromGitHub("acme/nope"));

        Assert.Contains("Could not find", op.Error);
        Assert.Empty(_manager.Packages);
        Assert.False(File.Exists(_manager.ManifestPath) && ProjectManifest.Load(_manager.ManifestPath).Dependencies.Count > 0);
    }

    // ---- Locking ----

    [Fact]
    public void ALockedPackageIsReadOnlyOnDiskAndToTheAssetDatabase()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Data/a.txt"] = "x" });
        Run(_manager.AddFromGitHub("acme/tool"));
        Assets.Refresh();

        string file = PackageFile("com.acme.tool", "Data/a.txt");
        Assert.True(new FileInfo(file).IsReadOnly);
        Assert.False(new FileInfo(file + ".meta").IsReadOnly); // importers may still rewrite metas

        Assert.True(AssetWriteGuard.IsReadOnly("Packages/com.acme.tool/Data/a.txt"));
        Assert.True(AssetWriteGuard.BlocksRemoval("Packages/com.acme.tool"));
        Assert.True(AssetWriteGuard.BlocksRemoval("Packages"));
        Assert.False(AssetWriteGuard.IsReadOnly("Scenes/Main.scene"));

        Assets.DeleteAsset("Packages/com.acme.tool/Data/a.txt");
        Assets.MoveAsset("Packages/com.acme.tool/Data/a.txt", "a.txt");
        Assert.True(File.Exists(file));
        Assert.False(File.Exists(AssetAbsolutePath("a.txt")));
    }

    [Fact]
    public void UnlockingMakesTheFilesWritableAndLockingAgainProtectsThem()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Data/a.txt"] = "x" });
        Run(_manager.AddFromGitHub("acme/tool"));
        string file = PackageFile("com.acme.tool", "Data/a.txt");

        Run(_manager.SetEditable("com.acme.tool", true));
        Assert.False(new FileInfo(file).IsReadOnly);
        Assert.False(AssetWriteGuard.IsReadOnly("Packages/com.acme.tool/Data/a.txt"));
        Assert.True(ProjectManifest.Load(_manager.ManifestPath).Editable["com.acme.tool"]);

        Run(_manager.SetEditable("com.acme.tool", false));
        Assert.True(new FileInfo(file).IsReadOnly);
        Assert.False(ProjectManifest.Load(_manager.ManifestPath).Editable.ContainsKey("com.acme.tool")); // back to the default
    }

    [Fact]
    public async Task EditsAreNoticedAndCanBeDiscarded()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Data/a.txt"] = "original" });
        Run(_manager.AddFromGitHub("acme/tool"));
        Run(_manager.SetEditable("com.acme.tool", true));

        await _manager.RefreshModifiedAsync();
        Assert.False(_manager.StatusOf("com.acme.tool").Modified);

        File.WriteAllText(PackageFile("com.acme.tool", "Data/a.txt"), "edited, and longer");
        await _manager.RefreshModifiedAsync();
        Assert.True(_manager.StatusOf("com.acme.tool").Modified);

        Run(_manager.DiscardChanges("com.acme.tool"));
        Assert.Equal("original", File.ReadAllText(PackageFile("com.acme.tool", "Data/a.txt")));
        await _manager.RefreshModifiedAsync();
        Assert.False(_manager.StatusOf("com.acme.tool").Modified);
    }

    // ---- Local copies ----

    [Fact]
    public void ALocalCopyKeepsTheFilesStopsUpdatingAndCanBeReverted()
    {
        string commit = _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Data/a.txt"] = "original" });
        Run(_manager.AddFromGitHub("acme/tool"));

        Run(_manager.MakeLocalCopy("com.acme.tool"));
        InstalledPackage copy = _manager.Find("com.acme.tool")!;
        Assert.Equal(PackageSource.Local, copy.Source);
        Assert.True(copy.IsLocalCopy);
        Assert.Equal(commit, copy.OriginCommit);
        Assert.False(copy.IsLocked);
        Assert.False(ProjectManifest.Load(_manager.ManifestPath).Dependencies.ContainsKey("com.acme.tool"));

        File.WriteAllText(PackageFile("com.acme.tool", "Data/a.txt"), "mine");

        Run(_manager.RevertToOrigin("com.acme.tool"));
        InstalledPackage reverted = _manager.Find("com.acme.tool")!;
        Assert.Equal(PackageSource.GitHub, reverted.Source);
        Assert.Equal(commit, reverted.Commit);
        Assert.Equal("original", File.ReadAllText(PackageFile("com.acme.tool", "Data/a.txt")));
    }

    [Fact]
    public void ANewPackageCanBeCreatedExportedAndAddedBack()
    {
        PackageOperation op = Run(_manager.CreateLocal(new PackageManager.NewPackageOptions("com.studio.cool-tool", "Cool Tool", "Does things", "Studio")));

        Assert.Equal("com.studio.cool-tool", op.InstalledName);
        Assert.True(File.Exists(PackageFile("com.studio.cool-tool", "package.json")));
        Assert.True(File.Exists(PackageFile("com.studio.cool-tool", "Runtime/Studio.CoolTool.asmdef")));
        Assert.True(File.Exists(PackageFile("com.studio.cool-tool", "Editor/Studio.CoolTool.Editor.asmdef")));

        InstalledPackage created = _manager.Find("com.studio.cool-tool")!;
        Assert.Equal(PackageSource.Local, created.Source);
        Assert.Equal("Cool Tool", created.Title);
        Assert.True(created.Editable);

        string export = PackageModelTests.TempDir();
        try
        {
            Run(_manager.ExportCopy("com.studio.cool-tool", export));
            string exported = Path.Combine(export, "com.studio.cool-tool");
            Assert.True(File.Exists(Path.Combine(exported, "package.json")));

            Run(_manager.Remove("com.studio.cool-tool"));
            Assert.Null(_manager.Find("com.studio.cool-tool"));
            Assert.False(Directory.Exists(PackageFile("com.studio.cool-tool", "")));

            Run(_manager.AddFromDisk(exported));
            Assert.NotNull(_manager.Find("com.studio.cool-tool"));
        }
        finally { Directory.Delete(export, true); }
    }

    [Fact]
    public void AGitCloneOfTheProjectsOwnIsLockedByTheEditorOnly_AndCopiedWithoutItsHistory()
    {
        Run(_manager.CreateLocal(new PackageManager.NewPackageOptions("com.studio.tool", "Tool")));
        string folder = PackageFile("com.studio.tool", "");
        string gitObject = Path.Combine(folder, ".git", "objects", "ab", "cdef");
        Directory.CreateDirectory(Path.GetDirectoryName(gitObject)!);
        File.WriteAllText(gitObject, "git's");
        File.WriteAllText(Path.Combine(folder, ".editorconfig"), "root = true");

        // Locked, git can still pull into it; the editor keeps to the lock, and says so.
        PackageOperation locked = Run(_manager.SetEditable("com.studio.tool", false));
        Assert.True(_manager.Find("com.studio.tool")!.IsLocked);
        Assert.False(new FileInfo(PackageFile("com.studio.tool", "package.json")).IsReadOnly);
        Assert.Contains(locked.Notes, n => n.Contains("git clone", StringComparison.Ordinal));
        Run(_manager.SetEditable("com.studio.tool", true));

        string export = PackageModelTests.TempDir();
        try
        {
            // An export is the package, not the repository: its other hidden files go with it.
            Run(_manager.ExportCopy("com.studio.tool", export));
            string exported = Path.Combine(export, "com.studio.tool");
            Assert.True(File.Exists(Path.Combine(exported, "package.json")));
            Assert.True(File.Exists(Path.Combine(exported, ".editorconfig")));
            Assert.False(Directory.Exists(Path.Combine(exported, ".git")));

            // Added from disk, nothing hidden comes in, as before; a .git isn't even read.
            Run(_manager.Remove("com.studio.tool"));
            File.WriteAllText(Path.Combine(exported, ".git"), "gitdir: ../elsewhere"); // a worktree's
            Run(_manager.AddFromDisk(exported));
            Assert.True(File.Exists(PackageFile("com.studio.tool", "package.json")));
            Assert.False(File.Exists(PackageFile("com.studio.tool", ".git")));
            Assert.False(File.Exists(PackageFile("com.studio.tool", ".editorconfig")));
        }
        finally { Directory.Delete(export, true); }
    }

    [Fact]
    public void ANameThatIsTakenIsRefused()
    {
        Run(_manager.CreateLocal(new PackageManager.NewPackageOptions("com.studio.tool", "Tool")));
        PackageOperation again = RunExpectingFailure(_manager.CreateLocal(new PackageManager.NewPackageOptions("com.studio.tool", "Tool")));
        Assert.Contains("already", again.Error);
    }

    // ---- Where a package's folder is ----

    [Fact]
    public void APackageGoesInTheProjectsPackagesFolder_AndIsPackagesNameInTheAssetDatabase()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Data/a.txt"] = "a" });
        Run(_manager.AddFromGitHub("acme/tool"));

        // Beside manifest.json, outside Assets, with its folder's .meta beside it and nothing for the Packages folder itself.
        string folder = Path.Combine(Project.PackagesPath, "com.acme.tool");
        Assert.True(Directory.Exists(folder));
        Assert.False(Directory.Exists(Path.Combine(Project.AssetPackagesPath, "com.acme.tool")));
        Assert.True(File.Exists(folder + ".meta"));
        Assert.False(File.Exists(Path.Combine(Project.RootPath, "Packages.meta")));
        InstalledPackage package = _manager.Find("com.acme.tool")!;
        Assert.False(package.InAssets);
        Assert.Equal("Packages/com.acme.tool", package.AssetFolder);

        // To the asset database it is Packages/<name>, as one in Assets/Packages always was.
        Assets.Refresh();
        string asset = "Packages/com.acme.tool/Data/a.txt";
        Assert.Equal(PackageFiles.StableGuid("com.acme.tool", "Data/a.txt"), Assets.PathToGuid(asset));
        Assert.Equal(Path.GetFullPath(Path.Combine(folder, "Data", "a.txt")), Path.GetFullPath(Project.GetAbsolutePath(asset)));
        Assert.Equal(asset, Project.GetAssetPath(Path.Combine(folder, "Data", "a.txt")));
        Assert.Contains(Assets.GetSubFolders(""), f => f.RelativePath == "Packages");
        Assert.Contains(Assets.GetSubFolders("Packages"), f => f.RelativePath == "Packages/com.acme.tool");
        Assert.Contains(Assets.GetFolderFiles("Packages/com.acme.tool/Data"), f => f.Name == "a.txt");

        // What else is beside the packages is no asset, and a locked package's files are protected wherever they are.
        Assert.Null(Project.GetAssetPath(_manager.ManifestPath));
        Assert.Null(Assets.GetEntry("manifest.json"));
        Assert.True(AssetWriteGuard.IsReadOnly(asset, out _));
        Assert.True(AssetWriteGuard.IsReadOnlyAbsolute(Path.Combine(folder, "Data", "a.txt"), out _));
    }

    [Fact]
    public void MovingAPackageIntoAssetsAndBackKeepsItsGuidsAndAssetPaths()
    {
        Run(_manager.CreateLocal(new PackageManager.NewPackageOptions("com.studio.tool", "Tool")));
        string outside = Path.Combine(Project.PackagesPath, "com.studio.tool");
        string inAssets = Path.Combine(Project.AssetPackagesPath, "com.studio.tool");
        File.WriteAllText(Path.Combine(outside, "a.txt"), "a");
        Assets.Refresh();
        const string asset = "Packages/com.studio.tool/a.txt";
        Guid guid = Assets.PathToGuid(asset);
        Assert.NotEqual(Guid.Empty, guid);
        string folderMeta = File.ReadAllText(outside + ".meta");

        Run(_manager.MoveIntoAssets("com.studio.tool", intoAssets: true));

        Assert.True(File.Exists(Path.Combine(inAssets, "a.txt")));
        Assert.False(Directory.Exists(outside));
        Assert.False(File.Exists(outside + ".meta"));
        Assert.Equal(folderMeta, File.ReadAllText(inAssets + ".meta"));
        Assert.True(_manager.Find("com.studio.tool")!.InAssets);
        Assert.Contains((outside, inAssets), _host.Moved);
        Assets.Refresh();
        Assert.Equal(guid, Assets.PathToGuid(asset));
        Assert.Equal(Path.GetFullPath(Path.Combine(inAssets, "a.txt")), Path.GetFullPath(Project.GetAbsolutePath(asset)));

        Run(_manager.MoveIntoAssets("com.studio.tool", intoAssets: false));

        Assert.True(File.Exists(Path.Combine(outside, "a.txt")));
        Assert.False(Directory.Exists(inAssets));
        Assert.Equal(folderMeta, File.ReadAllText(outside + ".meta"));
        Assert.False(_manager.Find("com.studio.tool")!.InAssets);
        Assets.Refresh();
        Assert.Equal(guid, Assets.PathToGuid(asset));
        Assert.Null(_manager.Find("com.studio.tool")!.Problem);
    }

    [Fact]
    public void AGitHubPackageKeptInAssetsIsRestoredThere()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        Run(_manager.AddFromGitHub("acme/tool"));
        Run(_manager.MoveIntoAssets("com.acme.tool", intoAssets: true));
        Assert.Contains("com.acme.tool", ProjectManifest.Load(_manager.ManifestPath).InAssets);
        // Locked as before: the move takes the files as they are.
        Assert.True(_manager.Find("com.acme.tool")!.IsLocked);

        // On a fresh clone the manifest says where it goes.
        DeleteInstalledPackages();
        Assert.Equal(Path.Combine(Project.AssetPackagesPath, "com.acme.tool"), _manager.Find("com.acme.tool")!.Folder);
        Run(_manager.RestoreMissing());
        Assert.True(File.Exists(Path.Combine(Project.AssetPackagesPath, "com.acme.tool", "package.json")));
        Assert.False(Directory.Exists(Path.Combine(Project.PackagesPath, "com.acme.tool")));

        Run(_manager.MoveIntoAssets("com.acme.tool", intoAssets: false));
        Assert.DoesNotContain("com.acme.tool", ProjectManifest.Load(_manager.ManifestPath).InAssets);
        Assert.True(File.Exists(Path.Combine(Project.PackagesPath, "com.acme.tool", "package.json")));
    }

    [Fact]
    public void AMoveThatDidNotFinishIsMovedBack()
    {
        Run(_manager.CreateLocal(new PackageManager.NewPackageOptions("com.studio.tool", "Tool")));
        PackageManager.Detach();

        // The folder got to Assets/Packages, token and all, and then the editor died.
        string from = Path.Combine(Project.PackagesPath, "com.studio.tool");
        string to = Path.Combine(Project.AssetPackagesPath, "com.studio.tool");
        Directory.CreateDirectory(Project.AssetPackagesPath);
        File.WriteAllText(Path.Combine(from, PackageTransaction.PlacingTokenName), "t");
        Directory.Move(from, to);
        string journal = Path.Combine(Project.LibraryPath, "PackageManager", "Transaction");
        Directory.CreateDirectory(journal);
        File.WriteAllText(Path.Combine(journal, "journal.json"), JsonSerializer.Serialize(new
        {
            Files = Array.Empty<object>(),
            Folders = new[] { new { Target = to, MovedFrom = (string?)from, Backup = (string?)null, Kept = false, Aside = (string?)null, Token = "t" } },
            CreatedFolders = Array.Empty<string>(),
        }));

        PackageManager reopened = Reopen();
        Assert.Equal(PackageBlock.None, reopened.Block);
        Assert.True(File.Exists(Path.Combine(from, PackageDescriptor.FileName)));
        Assert.False(Directory.Exists(to));
        Assert.False(File.Exists(Path.Combine(from, PackageTransaction.PlacingTokenName)));
        Assert.False(reopened.Find("com.studio.tool")!.InAssets);
    }

    [Fact]
    public void AJournalMovingAFolderFromOutsideThePackagesIsNotFollowed()
    {
        PackageManager.Detach();
        string source = Path.Combine(Project.RootPath, "ProjectSettings");
        string to = Path.Combine(Project.PackagesPath, "settings");
        string journal = Path.Combine(Project.LibraryPath, "PackageManager", "Transaction");
        Directory.CreateDirectory(journal);
        File.WriteAllText(Path.Combine(journal, "journal.json"), JsonSerializer.Serialize(new
        {
            Files = Array.Empty<object>(),
            Folders = new[] { new { Target = to, MovedFrom = (string?)source, Backup = (string?)null, Kept = false, Aside = (string?)null, Token = "t" } },
            CreatedFolders = Array.Empty<string>(),
        }));

        PackageManager reopened = Reopen();
        Assert.Equal(PackageBlock.Unfinished, reopened.Block);
        Assert.True(Directory.Exists(source));
    }

    [Fact]
    public void APackageInBothPlacesIsTheOneInAssets()
    {
        Run(_manager.CreateLocal(new PackageManager.NewPackageOptions("com.studio.tool", "Tool")));
        string outside = Path.Combine(Project.PackagesPath, "com.studio.tool");
        string inAssets = Path.Combine(Project.AssetPackagesPath, "com.studio.tool");
        PackageFiles.CopyDirectory(outside, inAssets, includeMeta: true, CancellationToken.None);
        File.WriteAllText(Path.Combine(outside, "only-outside.txt"), "x");
        _manager.Reload();
        Assets.Refresh();

        Assert.True(_manager.Find("com.studio.tool")!.InAssets);
        Assert.Equal(Path.GetFullPath(inAssets), Path.GetFullPath(_manager.Find("com.studio.tool")!.Folder!));
        Assert.Null(Project.GetAssetPath(Path.Combine(outside, "only-outside.txt")));
        Assert.Null(Assets.GetEntry("Packages/com.studio.tool/only-outside.txt"));
        // Moving it out would land on the other folder, so it's refused and both stay.
        RunExpectingFailure(_manager.MoveIntoAssets("com.studio.tool", intoAssets: false));
        Assert.True(Directory.Exists(inAssets));
        Assert.True(File.Exists(Path.Combine(outside, "only-outside.txt")));
    }

    // ---- Removing and restoring ----

    [Fact]
    public void RemovingAGitHubPackageTakesItsFilesEntriesAndNuGetPackages()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0", """, "nugetDependencies": { "Fake.Json": "1.0.0" }""") });
        _server.NuGet("Fake.Json", "1.0.0");
        Run(_manager.AddFromGitHub("acme/tool"));
        Assert.Equal(["Fake.Json"], _manager.NuGetRemovedWith("com.acme.tool"));

        Run(_manager.Remove("com.acme.tool"));

        Assert.False(Directory.Exists(PackageFile("com.acme.tool", "")));
        Assert.False(File.Exists(Path.Combine(_manager.InstallRoot, "com.acme.tool.meta")));
        Assert.False(ProjectManifest.Load(_manager.ManifestPath).Dependencies.ContainsKey("com.acme.tool"));
        Assert.False(PackageLock.Load(_manager.LockPath).Packages.ContainsKey("com.acme.tool"));
        Assert.Null(NuGetPropsFile.Find(_manager.PropsPath, "Fake.Json"));
    }

    [Fact]
    public void AFreshCloneRestoresTheLockedCommitNotTheNewestOne()
    {
        string first = _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        Run(_manager.AddFromGitHub("acme/tool"));

        // Someone pushes; then the project is cloned without the package folders, which aren't committed.
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("2.0.0") });
        DeletePackageFolders(_manager);
        _manager.Reload();
        Assert.True(_manager.Find("com.acme.tool")!.IsMissing);

        Run(_manager.RestoreMissing());

        InstalledPackage restored = _manager.Find("com.acme.tool")!;
        Assert.False(restored.IsMissing);
        Assert.Equal(first, restored.Commit);
        Assert.Equal("1.0.0", restored.Version);
    }

    // ---- Updates ----

    [Fact]
    public async Task AReleasePinnedPackageIsOfferedTheNewestRelease()
    {
        _server.Commit("acme/tool", "v1.0.0", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        _server.Commit("acme/tool", "v1.2.0", new() { ["package.json"] = ToolPackageJson("1.2.0") });
        _server.Commit("acme/tool", "v2.0.0-beta", new() { ["package.json"] = ToolPackageJson("2.0.0-beta") });
        Run(_manager.AddFromGitHub("acme/tool#v1.0.0"));

        await _manager.CheckForUpdatesAsync();

        PackageStatus status = _manager.StatusOf("com.acme.tool");
        Assert.Null(status.UpdateCheckError);
        Assert.True(status.UpdateAvailable);
        Assert.Equal("v1.2.0", status.LatestVersion);
        Assert.Equal("v2.0.0-beta", status.AvailableVersions[0]);
    }

    [Fact]
    public async Task ABranchFollowingPackageIsOfferedNewCommits()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        Run(_manager.AddFromGitHub("acme/tool"));

        await _manager.CheckForUpdatesAsync();
        Assert.False(_manager.StatusOf("com.acme.tool").UpdateAvailable);

        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.1") });
        await _manager.CheckForUpdatesAsync();
        Assert.True(_manager.StatusOf("com.acme.tool").UpdateAvailable);
    }

    // ---- NuGet ----

    [Fact]
    public void NuGetPackagesAreCheckedAgainstTheFeedBeforeBeingAdded()
    {
        _server.NuGet("Fake.Json", "1.0.0", "1.5.0", "2.0.0-preview");

        RunExpectingFailure(_manager.AddNuGet("Not.There", null, editorOnly: false));
        RunExpectingFailure(_manager.AddNuGet("Fake.Json", "9.9.9", editorOnly: false));

        Run(_manager.AddNuGet("Fake.Json", null, editorOnly: false));
        Assert.Equal("1.5.0", NuGetPropsFile.Find(_manager.PropsPath, "Fake.Json")!.Value.Version); // newest stable

        Run(_manager.SetNuGetEditorOnly("Fake.Json", true));
        Assert.True(_manager.Find("Fake.Json")!.EditorOnly);

        Run(_manager.Remove("Fake.Json"));
        Assert.Null(NuGetPropsFile.Find(_manager.PropsPath, "Fake.Json"));
    }

    [Fact]
    public async Task SearchReadsTheFeedsResults()
    {
        _server.NuGet("Fake.Json", "1.0.0", "2.0.0");

        IReadOnlyList<NuGetSearchResult> results = await _manager.SearchNuGetAsync("fake", includePreRelease: false, CancellationToken.None);

        NuGetSearchResult result = Assert.Single(results);
        Assert.Equal("Fake.Json", result.Id);
        Assert.Equal(["1.0.0", "2.0.0"], result.Versions);
    }

    // ---- Names read from files ----

    [Fact]
    public void AManifestNameThatPointsOutsideThePackagesFolderIsNeverFollowed()
    {
        string outside = Path.Combine(Project.RootPath, "Keep");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "precious.txt"), "do not touch");
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        Directory.CreateDirectory(Path.GetDirectoryName(_manager.ManifestPath)!);
        File.WriteAllText(_manager.ManifestPath, """{ "dependencies": { "../../Keep": "acme/tool" } }""");
        _manager.Reload();

        InstalledPackage listed = Assert.Single(_manager.Packages);
        Assert.Null(listed.Folder);
        Assert.False(listed.IsMissing);
        Assert.Contains("not a valid package name", listed.Problem);

        RunExpectingFailure(_manager.RestoreMissing());
        Run(_manager.Remove("../../Keep"));

        Assert.Equal("do not touch", File.ReadAllText(Path.Combine(outside, "precious.txt")));
        Assert.Empty(ProjectManifest.Load(_manager.ManifestPath).Dependencies);
    }

    [Fact]
    public void ADependencyNameThatIsNotAPackageNameStopsTheAdd()
    {
        _server.Commit("acme/evil", "main", new() { ["package.json"] = """{ "name": "com.acme.evil" }""" });
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0", """, "dependencies": { "../../Escape": "acme/evil" }""") });

        PackageOperation op = RunExpectingFailure(_manager.AddFromGitHub("acme/tool"));

        Assert.Contains("not a valid package name", op.Error);
        Assert.False(Directory.Exists(Path.Combine(Project.RootPath, "Escape")));
        Assert.Empty(_manager.Packages);
    }

    // ---- All or nothing ----

    [Fact]
    public void ADependencyThatCannotBeFoundStopsTheWholeAddAndChangesNothing()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0", """, "dependencies": { "com.acme.gone": "acme/gone" }""") });
        Dictionary<string, string> before = ProjectFiles();

        RunExpectingFailure(_manager.AddFromGitHub("acme/tool"));

        Assert.Equal(before, ProjectFiles());
    }

    [Fact]
    public void AnAddThatFailsWhilePuttingFilesInPlaceIsRolledBackCompletely()
    {
        _server.Commit("acme/core", "main", new() { ["package.json"] = """{ "name": "com.acme.core", "version": "1.0.0", "nugetDependencies": { "Fake.Json": "1.0.0" } }""" });
        _server.Commit("acme/tool", "v1.0.0", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Data/a.txt"] = "original" });
        _server.Commit("acme/tool", "v2.0.0", new() { ["package.json"] = ToolPackageJson("2.0.0", """, "dependencies": { "com.acme.core": "acme/core" }"""), ["Data/a.txt"] = "v2" });
        _server.NuGet("Fake.Json", "1.0.0");
        Run(_manager.AddFromGitHub("acme/tool#v1.0.0"));
        Run(_manager.SetEditable("com.acme.tool", true));
        File.WriteAllText(PackageFile("com.acme.tool", "Data/a.txt"), "my edit");
        Dictionary<string, string> before = ProjectFiles();

        // The dependency goes in first; the package itself is then refused for its edits, which must undo the dependency too.
        PackageOperation op = RunExpectingFailure(_manager.AddFromGitHub("acme/tool#v2.0.0"));

        Assert.Contains("changes of its own", op.Error);
        Assert.Equal(before, ProjectFiles());
        Assert.Null(_manager.Find("com.acme.core"));
    }

    [Fact]
    public void AnInterruptedChangeIsRolledBackWhenTheProjectOpens()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Data/a.txt"] = "original" });
        Run(_manager.AddFromGitHub("acme/tool"));
        Dictionary<string, string> before = ProjectFiles();

        // A change gets halfway (the package folder swapped, the manifest emptied), then the editor dies.
        string transactionRoot = Path.Combine(Project.LibraryPath, "PackageManager", "Transaction");
        string staged = PackageModelTests.TempDir();
        File.WriteAllText(Path.Combine(staged, "half.txt"), "half written");
        PackageTransaction change = PackageTransaction.Begin(transactionRoot, [_manager.ManifestPath, _manager.LockPath]);
        change.ReplaceFolder(staged, PackageFile("com.acme.tool", ""));
        File.WriteAllText(_manager.ManifestPath, "{ \"dependencies\": {} }");

        PackageManager reopened = PackageManager.Attach(Project, _host,
            new GitHubClient(new HttpClient(_server), null, FakePackageServer.ApiBase, FakePackageServer.CodeloadBase),
            new NuGetClient(new HttpClient(_server), FakePackageServer.NuGetIndex), restoreMissing: false, git: ApiOnly);

        Assert.Equal(before, ProjectFiles());
        Assert.NotNull(reopened.Find("com.acme.tool"));
        Assert.Contains(reopened.Operations, o => o.Warnings.Any(w => w.Contains("rolled back")));
    }

    // ---- Restoring ----

    [Fact]
    public void RestoreBringsBackEveryListedPackageAtItsLockedCommitWhateverTheNameOrder()
    {
        // The dependency's name sorts after its dependent's, so a restore in name order meets the dependent first.
        string zlib = _server.Commit("acme/zlib", "main", new() { ["package.json"] = """{ "name": "com.acme.zlib", "version": "1.0.0" }""" });
        string app = _server.Commit("acme/app", "main", new() { ["package.json"] = """{ "name": "com.acme.app", "version": "1.0.0", "dependencies": { "com.acme.zlib": "acme/zlib" } }""" });
        Run(_manager.AddFromGitHub("acme/app"));

        _server.Commit("acme/zlib", "main", new() { ["package.json"] = """{ "name": "com.acme.zlib", "version": "9.0.0" }""" });
        _server.Commit("acme/app", "main", new() { ["package.json"] = """{ "name": "com.acme.app", "version": "9.0.0", "dependencies": { "com.acme.zlib": "acme/zlib" } }""" });
        DeleteInstalledPackages();

        Run(_manager.RestoreMissing());

        Assert.Equal(app, _manager.Find("com.acme.app")!.Commit);
        Assert.Equal(zlib, _manager.Find("com.acme.zlib")!.Commit);
        Assert.Equal("1.0.0", _manager.Find("com.acme.zlib")!.Version);
    }

    [Fact]
    public void RestoreInstallsOnlyWhatTheManifestListsAndSaysWhatIsMissing()
    {
        _server.Commit("acme/core", "main", new() { ["package.json"] = """{ "name": "com.acme.core" }""" });
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0", """, "dependencies": { "com.acme.core": "acme/core" }""") });
        Run(_manager.AddFromGitHub("acme/tool"));

        // Someone takes the dependency out of the manifest by hand.
        ProjectManifest manifest = ProjectManifest.Load(_manager.ManifestPath);
        manifest.Dependencies.Remove("com.acme.core");
        manifest.Save(_manager.ManifestPath);
        DeleteInstalledPackages();

        PackageOperation op = Run(_manager.RestoreMissing());

        Assert.NotNull(_manager.Find("com.acme.tool"));
        Assert.Null(_manager.Find("com.acme.core"));
        Assert.Contains(op.Warnings, w => w.Contains("com.acme.core") && w.Contains("does not list"));
    }

    [Fact]
    public void ARestoreThatPartlyFailsSaysSoAndKeepsWhatItRestored()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        Run(_manager.AddFromGitHub("acme/tool"));
        ProjectManifest manifest = ProjectManifest.Load(_manager.ManifestPath);
        manifest.Dependencies["com.acme.gone"] = "acme/gone";
        manifest.Save(_manager.ManifestPath);
        DeleteInstalledPackages();

        PackageOperation op = RunExpectingFailure(_manager.RestoreMissing());

        Assert.Contains("1 of 2", op.Error);
        Assert.Contains("com.acme.gone", op.Error);
        Assert.False(_manager.Find("com.acme.tool")!.IsMissing);
    }

    // ---- Local changes ----

    [Fact]
    public void LineEndingsChangedByACheckoutAreNotEdits()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Runtime/Tool.cs"] = "class Tool\n{\n}\n" });
        Run(_manager.AddFromGitHub("acme/tool"));
        Run(_manager.SetEditable("com.acme.tool", true));

        File.WriteAllText(PackageFile("com.acme.tool", "Runtime/Tool.cs"), "class Tool\r\n{\r\n}\r\n");

        _manager.RefreshModifiedAsync().Wait(TimeSpan.FromSeconds(30));
        Assert.False(_manager.StatusOf("com.acme.tool").Modified);
    }

    [Fact]
    public void AnUpdateLeavesEditsAloneUnlessToldToAndThenKeepsThem()
    {
        _server.Commit("acme/tool", "v1.0.0", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Data/a.txt"] = "original" });
        _server.Commit("acme/tool", "v1.1.0", new() { ["package.json"] = ToolPackageJson("1.1.0"), ["Data/a.txt"] = "new" });
        Run(_manager.AddFromGitHub("acme/tool#v1.0.0"));
        Run(_manager.SetEditable("com.acme.tool", true));
        File.WriteAllText(PackageFile("com.acme.tool", "Data/a.txt"), "my edit");

        PackageOperation refused = RunExpectingFailure(_manager.ChangeVersion("com.acme.tool", "v1.1.0"));
        Assert.Contains("changes of its own", refused.Error);
        Assert.Equal("my edit", File.ReadAllText(PackageFile("com.acme.tool", "Data/a.txt")));

        PackageOperation updated = Run(_manager.ChangeVersion("com.acme.tool", "v1.1.0", overwriteChanges: true));
        Assert.Equal("new", File.ReadAllText(PackageFile("com.acme.tool", "Data/a.txt")));

        string backup = Assert.Single(Directory.GetDirectories(_manager.BackupRoot));
        Assert.Equal("my edit", File.ReadAllText(Path.Combine(backup, "Data", "a.txt")));
        Assert.Contains(updated.Notes, w => w.Contains("kept in"));
    }

    // ---- Removing ----

    [Fact]
    public void RemovingAPackageTakesTheDependenciesOnlyItNeeded()
    {
        _server.Commit("acme/core", "main", new() { ["package.json"] = """{ "name": "com.acme.core" }""" });
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0", """, "dependencies": { "com.acme.core": "acme/core" }""") });
        Run(_manager.AddFromGitHub("acme/tool"));
        Assert.Equal(["com.acme.core"], _manager.PackagesRemovedWith("com.acme.tool"));

        Run(_manager.Remove("com.acme.tool"));

        Assert.Empty(_manager.Packages);
        Assert.Empty(ProjectManifest.Load(_manager.ManifestPath).Dependencies);
    }

    [Fact]
    public void ADependencyTheUserAddedThemselvesStaysWhenItsDependentGoes()
    {
        _server.Commit("acme/core", "main", new() { ["package.json"] = """{ "name": "com.acme.core" }""" });
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0", """, "dependencies": { "com.acme.core": "acme/core" }""") });
        Run(_manager.AddFromGitHub("acme/core"));
        Run(_manager.AddFromGitHub("acme/tool"));

        Assert.Empty(_manager.PackagesRemovedWith("com.acme.tool"));
        Run(_manager.Remove("com.acme.tool"));
        Assert.NotNull(_manager.Find("com.acme.core"));
    }

    [Fact]
    public void RemovingALocalPackageKeepsItsFilesInTheBackups()
    {
        Run(_manager.CreateLocal(new PackageManager.NewPackageOptions("com.studio.mine", "Mine")));

        PackageOperation op = Run(_manager.Remove("com.studio.mine"));

        string backup = Assert.Single(Directory.GetDirectories(_manager.BackupRoot));
        Assert.True(File.Exists(Path.Combine(backup, "package.json")));
        Assert.Contains(op.Notes, w => w.Contains("kept in"));
    }

    [Fact]
    public void AFolderAroundOrInsideTheProjectCannotBeAddedFromDisk()
    {
        RunExpectingFailure(_manager.AddFromDisk(Project.RootPath));
        Directory.CreateDirectory(Path.Combine(Project.RootPath, "Other"));
        File.WriteAllText(Path.Combine(Project.RootPath, "Other", "package.json"), """{ "name": "com.studio.other" }""");
        RunExpectingFailure(_manager.AddFromDisk(Path.Combine(Project.RootPath, "Other")));
    }

    // ---- NuGet, more ----

    [Fact]
    public void AnUnlistedVersionIsNotTakenByDefault()
    {
        _server.NuGet("Fake.Json", "1.0.0", "1.5.0");
        _server.Unlist("Fake.Json", "1.5.0");

        Run(_manager.AddNuGet("Fake.Json", null, editorOnly: false));

        Assert.Equal("1.0.0", NuGetPropsFile.Find(_manager.PropsPath, "Fake.Json")!.Value.Version);
    }

    [Fact]
    public void AShortVersionMeansTheSameAsTheFullOne()
    {
        _server.NuGet("Fake.Json", "1.5.0");

        Run(_manager.AddNuGet("Fake.Json", "1.5", editorOnly: false));

        Assert.Equal("1.5.0", NuGetPropsFile.Find(_manager.PropsPath, "Fake.Json")!.Value.Version);
    }

    // ---- Updates, more ----

    [Fact]
    public async Task TagsThatAreNotVersionsDoNotSpoilTheUpdateCheck()
    {
        _server.Commit("acme/tool", "v1.0.0", new() { ["package.json"] = ToolPackageJson("1.0.0") }, tag: true);
        _server.Commit("acme/tool", "nightly", new() { ["package.json"] = ToolPackageJson("1.1.0-nightly") }, tag: true);
        _server.Commit("acme/tool", "v1.1.0", new() { ["package.json"] = ToolPackageJson("1.1.0") }, tag: true);
        Run(_manager.AddFromGitHub("acme/tool#v1.0.0"));

        await _manager.CheckForUpdatesAsync();

        PackageStatus status = _manager.StatusOf("com.acme.tool");
        Assert.Null(status.UpdateCheckError);
        Assert.True(status.UpdateAvailable);
        Assert.Equal(["v1.1.0", "v1.0.0", "nightly"], status.AvailableVersions);
    }

    // ---- Queue ----

    [Fact]
    public void OperationsRunInTheOrderTheyWereAskedFor()
    {
        string[] ids = ["Fake.A", "Fake.B", "Fake.C", "Fake.D", "Fake.E", "Fake.F"];
        foreach (string id in ids) _server.NuGet(id, "1.0.0");

        List<PackageOperation> ops = [.. ids.Select(id => _manager.AddNuGet(id, null, editorOnly: false))];
        foreach (PackageOperation op in ops) Run(op);

        List<string> finished;
        lock (_host.Finished) finished = [.. _host.Finished.Select(o => o.PackageName!)];
        Assert.Equal(ids, finished);
    }

    // ---- Version control ----

    [Fact]
    public void APulledLockThatPinsAnotherCommitIsNoticedAndRestoreCatchesUp()
    {
        string first = _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Data/a.txt"] = "one" });
        Run(_manager.AddFromGitHub("acme/tool"));

        // Someone updates the package and commits the lock file. This computer pulls it; its folder, not committed, keeps the old commit.
        string second = _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("2.0.0"), ["Data/a.txt"] = "two" });
        PackageLock pulled = PackageLock.Load(_manager.LockPath);
        pulled.Packages["com.acme.tool"].Commit = second;
        pulled.Save(_manager.LockPath);
        _manager.Reload();

        InstalledPackage stale = _manager.Find("com.acme.tool")!;
        Assert.True(stale.OutOfSync);
        Assert.True(stale.NeedsRestore);
        Assert.Equal(first, stale.Commit);
        Assert.Equal(second, stale.LockedCommit);

        Run(_manager.RestoreMissing());

        InstalledPackage synced = _manager.Find("com.acme.tool")!;
        Assert.False(synced.OutOfSync);
        Assert.Equal(second, synced.Commit);
        Assert.Equal("two", File.ReadAllText(PackageFile("com.acme.tool", "Data/a.txt")));
        // Nothing was edited here, so there was nothing to keep.
        Assert.False(Directory.Exists(_manager.BackupRoot) && Directory.EnumerateDirectories(_manager.BackupRoot).Any());
    }

    [Fact]
    public void APackageRemovedElsewhereIsShownAsOnlyOnThisComputer()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        Run(_manager.AddFromGitHub("acme/tool"));

        // The removal arrives as a manifest and lock file without it; the folder was never committed, so it stays here.
        ProjectManifest manifest = ProjectManifest.Load(_manager.ManifestPath);
        manifest.Dependencies.Remove("com.acme.tool");
        manifest.Save(_manager.ManifestPath);
        PackageLock lockFile = PackageLock.Load(_manager.LockPath);
        lockFile.Packages.Remove("com.acme.tool");
        lockFile.Save(_manager.LockPath);
        _manager.Reload();

        InstalledPackage orphan = _manager.Find("com.acme.tool")!;
        Assert.True(orphan.Orphaned);
        Assert.Contains("no longer lists it", orphan.Problem);
        // Still the repository's files, read only as installed: locked, and the editor says what to do instead of
        // writing into them and failing.
        Assert.True(orphan.IsLocked);
        Assert.True(AssetWriteGuard.IsReadOnly("Packages/com.acme.tool/package.json", out string reason));
        Assert.Contains("removed from the project elsewhere", reason);
        Assert.Equal(["com.acme.tool"], PackageManager.LockedPackages(Project).FromRepository);

        Run(_manager.Remove("com.acme.tool"));
        Assert.Null(_manager.Find("com.acme.tool"));
    }

    [Fact]
    public void APackageRemovedElsewhereCanBeAddedBackAsItIs()
    {
        string first = _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        Run(_manager.AddFromGitHub("acme/tool"));
        string spec = ProjectManifest.Load(_manager.ManifestPath).Dependencies["com.acme.tool"];

        ProjectManifest manifest = ProjectManifest.Load(_manager.ManifestPath);
        manifest.Dependencies.Remove("com.acme.tool");
        manifest.Save(_manager.ManifestPath);
        PackageLock lockFile = PackageLock.Load(_manager.LockPath);
        lockFile.Packages.Remove("com.acme.tool");
        lockFile.Save(_manager.LockPath);
        _manager.Reload();
        Assert.True(_manager.Find("com.acme.tool")!.Orphaned);

        // A newer commit upstream is not fetched: adding back lists what this computer has.
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("2.0.0") });
        Run(_manager.AddBack("com.acme.tool"));

        InstalledPackage back = _manager.Find("com.acme.tool")!;
        Assert.False(back.Orphaned);
        Assert.False(back.NeedsRestore);
        Assert.Equal(PackageSource.GitHub, back.Source);
        Assert.Equal("1.0.0", back.Version);
        Assert.True(back.IsLocked);
        Assert.Equal(spec, ProjectManifest.Load(_manager.ManifestPath).Dependencies["com.acme.tool"]);
        Assert.Equal(first, PackageLock.Load(_manager.LockPath).Packages["com.acme.tool"].Commit);

        // Only a package the manifest dropped can be added back.
        Assert.Equal(PackageOperationState.Failed, _manager.AddBack("com.acme.tool").State);
    }

    [Fact]
    public void ABrokenPackageJsonIsShownAndDoesNotStopTheProjectOpening()
    {
        string folder = Path.Combine(_manager.InstallRoot, "com.acme.broken");
        Directory.CreateDirectory(folder);
        // A duplicate key makes the JSON reader throw ArgumentException rather than JsonException.
        File.WriteAllText(Path.Combine(folder, "package.json"), """{ "name": "com.acme.broken", "name": "again" }""");

        PackageManager reopened = Reopen();

        Assert.Null(reopened.LoadError);
        Assert.Contains("could not be read", reopened.Find("com.acme.broken")!.Problem);
    }

    [Fact]
    public void ABuildDoesNotGoAheadWhenThePackageFilesCannotBeRead()
    {
        File.WriteAllText(_manager.ManifestPath, "<<<<<<< HEAD\n{ }\n=======\n{ }\n>>>>>>> theirs\n");

        Assert.False(EditorPackageHost.RestoreForBuild(Project));
    }

    [Fact]
    public void RevertingACopyAlwaysKeepsItsFiles()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Data/a.txt"] = "original" });
        Run(_manager.AddFromGitHub("acme/tool"));

        // Edited in place while unlocked, then copied: the copy's hash takes the edit as where it started.
        Run(_manager.SetEditable("com.acme.tool", true));
        File.WriteAllText(PackageFile("com.acme.tool", "Data/a.txt"), "edited in place");
        Run(_manager.MakeLocalCopy("com.acme.tool"));

        Run(_manager.RevertToOrigin("com.acme.tool"));

        Assert.Equal("original", File.ReadAllText(PackageFile("com.acme.tool", "Data/a.txt")));
        string backup = Assert.Single(Directory.GetDirectories(_manager.BackupRoot));
        Assert.Equal("edited in place", File.ReadAllText(Path.Combine(backup, "Data", "a.txt")));
    }

    [Fact]
    public void FilesKeptAsABackupSurviveACrashAtAnyPoint()
    {
        string root = Path.Combine(Project.LibraryPath, "PackageManager", "Transaction");
        string target = Path.Combine(_manager.InstallRoot, "com.acme.kept");
        string backup = Path.Combine(_manager.BackupRoot, "com.acme.kept-1");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "mine.txt"), "my edit");

        // The editor dies right after the old folder went aside: it comes back, and no half backup is left.
        string staged = PackageModelTests.TempDir();
        File.WriteAllText(Path.Combine(staged, "new.txt"), "new");
        PackageTransaction crashed = PackageTransaction.Begin(root, [], scope: Project.RootPath);
        crashed.ReplaceFolder(staged, target, keepOldAs: backup);
        Assert.True(PackageTransaction.RecoverIfInterrupted(root, Project.RootPath));
        Assert.Equal("my edit", File.ReadAllText(Path.Combine(target, "mine.txt")));
        Assert.False(File.Exists(Path.Combine(target, "new.txt")));
        Assert.False(Directory.Exists(backup));

        // Committed, the old files are in their backup already, and clearing the journal away leaves them there.
        staged = PackageModelTests.TempDir();
        File.WriteAllText(Path.Combine(staged, "new.txt"), "new");
        using (PackageTransaction change = PackageTransaction.Begin(root, [], scope: Project.RootPath))
        {
            change.ReplaceFolder(staged, target, keepOldAs: backup);
            Assert.Empty(change.Commit());
        }
        PackageTransaction.Begin(root, []).Dispose();
        Assert.Equal("my edit", File.ReadAllText(Path.Combine(backup, "mine.txt")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(target, "new.txt")));
    }

    [Fact]
    public void AJournalNamingFilesOutsideTheProjectIsNotFollowed()
    {
        string root = Path.Combine(Project.LibraryPath, "PackageManager", "Transaction");
        string outside = PackageModelTests.TempDir();
        try
        {
            // Recorded as absent before the change, so rolling it back would delete it.
            string victim = Path.Combine(outside, "keep.txt");
            PackageTransaction.Begin(root, [victim]);
            File.WriteAllText(victim, "not the project's");

            Assert.Throws<PackageException>(() => PackageTransaction.RecoverIfInterrupted(root, Project.RootPath));
            Assert.True(File.Exists(victim));
        }
        finally
        {
            Directory.Delete(root, true);
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public void AFinishedOperationIgnoresALateCancel()
    {
        _server.NuGet("Fake.A", "1.0.0");
        PackageOperation op = _manager.AddNuGet("Fake.A", null, editorOnly: false);
        Run(op);

        // Done is done; a late cancel changes nothing about what it reports.
        op.Cancel();
        Assert.Equal(PackageOperationState.Succeeded, op.State);
        Assert.False(op.CanCancel);
    }

    [Fact]
    public void ACancelOnlyCountsBeforeTheChangeStartsOrBetweenSteps()
    {
        var op = new PackageOperation("Test", null);
        op.BeginCommit();
        op.Cancel();
        Assert.False(op.Token.IsCancellationRequested);
        Assert.False(op.CanCancel);

        // A stepwise operation between two steps can be stopped again, and then starts no further step.
        op.EndCommit();
        Assert.True(op.CanCancel);
        op.Cancel();
        Assert.True(op.Token.IsCancellationRequested);
        Assert.Throws<OperationCanceledException>(op.BeginCommit);
        Assert.True(op.ChangedAnything);
    }

    [Fact]
    public void APulledLockIsNoticedEvenAfterLibraryIsDeleted()
    {
        string first = _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        Run(_manager.AddFromGitHub("acme/tool"));

        // Library is wiped, a routine fix; the package's folder still says what it holds.
        File.Delete(Path.Combine(Project.LibraryPath, "PackageManager", "installed.json"));
        string second = _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("2.0.0") });
        PackageLock pulled = PackageLock.Load(_manager.LockPath);
        pulled.Packages["com.acme.tool"].Commit = second;
        pulled.Save(_manager.LockPath);
        _manager.Reload();

        InstalledPackage stale = _manager.Find("com.acme.tool")!;
        Assert.True(stale.OutOfSync);
        Assert.Equal(first, stale.Commit);
    }

    [Fact]
    public void AManifestThatNowAsksForAnotherRefIsNoticedWithoutACommitInTheLock()
    {
        _server.Commit("acme/tool", "v1.0.0", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        _server.Commit("acme/tool", "v2.0.0", new() { ["package.json"] = ToolPackageJson("2.0.0") });
        Run(_manager.AddFromGitHub("acme/tool#v1.0.0"));

        // A teammate moved it to v2 without resolving the commit (rate limited, say), so the lock has none.
        const string moved = "https://github.com/acme/tool.git#v2.0.0";
        ProjectManifest manifest = ProjectManifest.Load(_manager.ManifestPath);
        manifest.Dependencies["com.acme.tool"] = moved;
        manifest.Save(_manager.ManifestPath);
        PackageLock lockFile = PackageLock.Load(_manager.LockPath);
        lockFile.Packages["com.acme.tool"].Spec = moved;
        lockFile.Packages["com.acme.tool"].Commit = null;
        lockFile.Save(_manager.LockPath);
        _manager.Reload();

        Assert.True(_manager.Find("com.acme.tool")!.OutOfSync);
        Run(_manager.RestoreMissing());
        Assert.Equal("2.0.0", _manager.Find("com.acme.tool")!.Version);
        Assert.False(_manager.Find("com.acme.tool")!.OutOfSync);
    }

    [Fact]
    public void ALocalCopyPulledFromATeammateLosesTheRestoreOnlyFiles()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        Run(_manager.AddFromGitHub("acme/tool"));
        Assert.True(File.Exists(PackageFile("com.acme.tool", ".gitignore")));
        Assert.True(File.Exists(PackageFile("com.acme.tool", InstalledRecords.MarkerName)));

        // A teammate made it a local copy and committed it. The pull brings their manifest, lock and files, but leaves
        // this computer's untracked .gitignore, which would keep new files in the copy out of version control.
        ProjectManifest manifest = ProjectManifest.Load(_manager.ManifestPath);
        manifest.Dependencies.Remove("com.acme.tool");
        manifest.Save(_manager.ManifestPath);
        PackageLock lockFile = PackageLock.Load(_manager.LockPath);
        lockFile.Packages["com.acme.tool"].Origin = "https://github.com/acme/tool.git";
        lockFile.Save(_manager.LockPath);
        // Its marker is still here until the reload clears it, but the lock says it's a copy: the project's own, so a
        // migration writes into it.
        Assert.True(File.Exists(PackageFile("com.acme.tool", InstalledRecords.MarkerName)));
        Assert.Empty(PackageManager.LockedPackages(Project).FromRepository);
        _manager.Reload();

        InstalledPackage copy = _manager.Find("com.acme.tool")!;
        Assert.True(copy.IsLocalCopy);
        Assert.False(copy.Orphaned);
        Assert.False(File.Exists(PackageFile("com.acme.tool", ".gitignore")));
        Assert.False(File.Exists(PackageFile("com.acme.tool", InstalledRecords.MarkerName)));
    }

    [Fact]
    public void OpeningTheProjectRestoresOnlyPackagesThatCannotHoldEdits()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Data/a.txt"] = "one" });
        Run(_manager.AddFromGitHub("acme/tool"));
        Run(_manager.SetEditable("com.acme.tool", true));
        File.WriteAllText(PackageFile("com.acme.tool", "Data/a.txt"), "my edit");

        string second = _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("2.0.0"), ["Data/a.txt"] = "two" });
        PackageLock pulled = PackageLock.Load(_manager.LockPath);
        pulled.Packages["com.acme.tool"].Commit = second;
        pulled.Save(_manager.LockPath);
        _manager.Reload();

        // Unlocked, so it may hold edits: left for the user rather than replaced behind their back.
        Run(_manager.RestoreMissing(automatic: true));
        Assert.Equal("my edit", File.ReadAllText(PackageFile("com.acme.tool", "Data/a.txt")));
        Assert.True(_manager.Find("com.acme.tool")!.OutOfSync);

        // Asked for, just that package is restored, and the edit is kept aside.
        PackageOperation restore = _manager.RestoreMissing("com.acme.tool");
        Assert.True(restore.IsFor("com.acme.tool"));
        Run(restore);
        Assert.Equal("two", File.ReadAllText(PackageFile("com.acme.tool", "Data/a.txt")));
        string backup = Assert.Single(Directory.GetDirectories(_manager.BackupRoot));
        Assert.Equal("my edit", File.ReadAllText(Path.Combine(backup, "Data", "a.txt")));
    }

    // The installed package's folder made a clone of its repository, files unchanged, to work on it in place.
    private string CloneInPlace(string name)
    {
        string folder = PackageFile(name, "");
        PackageFiles.SetReadOnly(folder, false);
        File.Delete(Path.Combine(folder, InstalledRecords.MarkerName));
        File.Delete(Path.Combine(folder, ".gitignore"));
        Directory.CreateDirectory(Path.Combine(folder, ".git", "objects"));
        File.WriteAllText(Path.Combine(folder, ".git", "HEAD"), "ref: refs/heads/main\n");
        return folder;
    }

    [Fact]
    public void AGitCloneInAPackagesFolderIsNeverReplaced_RestoredOrAskedFor()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Data/a.txt"] = "one" });
        Run(_manager.AddFromGitHub("acme/tool"));
        string folder = CloneInPlace("com.acme.tool");

        // A teammate moved the lock on, so this computer's copy is out of date.
        string second = _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("2.0.0"), ["Data/a.txt"] = "two" });
        PackageLock pulled = PackageLock.Load(_manager.LockPath);
        pulled.Packages["com.acme.tool"].Commit = second;
        pulled.Save(_manager.LockPath);
        _manager.Reload();

        PackageOperation automatic = Run(_manager.RestoreMissing(automatic: true));
        Assert.Contains(automatic.Notes, n => n.Contains("git clone", StringComparison.Ordinal));

        PackageOperation asked = RunExpectingFailure(_manager.RestoreMissing("com.acme.tool"));
        Assert.Contains("git clone", asked.Error);

        Assert.Equal("one", File.ReadAllText(Path.Combine(folder, "Data", "a.txt")));
        Assert.True(File.Exists(Path.Combine(folder, ".git", "HEAD")));
        Assert.False(Directory.Exists(_manager.BackupRoot) && Directory.EnumerateFileSystemEntries(_manager.BackupRoot).Any());
    }

    [Fact]
    public void AGitClonesHistoryIsNoChangeToItsFiles_AndRemovingItKeepsIt()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Data/a.txt"] = "one" });
        Run(_manager.AddFromGitHub("acme/tool"));
        string hash = PackageFiles.ContentHash(PackageFile("com.acme.tool", ""));
        string folder = CloneInPlace("com.acme.tool");

        // git's own files are git's: a fetch is no edit.
        File.WriteAllText(Path.Combine(folder, ".git", "FETCH_HEAD"), "fetched");
        Assert.Equal(hash, PackageFiles.ContentHash(folder));

        // Its files unchanged, it's still kept on removal: its history isn't in them.
        Run(_manager.Remove("com.acme.tool"));
        string backup = Assert.Single(Directory.GetDirectories(_manager.BackupRoot));
        Assert.True(File.Exists(Path.Combine(backup, ".git", "FETCH_HEAD")));
    }

    [Fact]
    public void DependenciesFromAnotherOwnerAreShownFirstAndANoInstallsNothing()
    {
        _server.Commit("other/core", "main", new() { ["package.json"] = """{ "name": "com.other.core", "version": "1.0.0" }""" });
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0", """, "dependencies": { "com.other.core": "other/core" }""") });
        _host.ApproveDependencies = false;

        PackageOperation declined = _manager.AddFromGitHub("acme/tool");
        Assert.True(declined.Completion.Wait(TimeSpan.FromSeconds(60)));
        Assert.Equal(PackageOperationState.Cancelled, declined.State);
        Assert.Contains(_host.AskedAbout, list => list.Any(d => d.Contains("other/core", StringComparison.Ordinal)));
        Assert.Null(_manager.Find("com.acme.tool"));
        Assert.Null(_manager.Find("com.other.core"));

        _host.ApproveDependencies = true;
        Run(_manager.AddFromGitHub("acme/tool"));
        Assert.NotNull(_manager.Find("com.other.core"));
    }

    [Fact]
    public void ANuGetPackageAddedByHandStaysWhenThePackageThatBroughtItGoes()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0", """, "nugetDependencies": { "Fake.Json": "1.0.0" }""") });
        _server.NuGet("Fake.Json", "1.0.0", "1.1.0");
        Run(_manager.AddFromGitHub("acme/tool"));
        Run(_manager.AddNuGet("Fake.Json", "1.1.0", editorOnly: false));

        Assert.Empty(_manager.NuGetRemovedWith("com.acme.tool"));
        Run(_manager.Remove("com.acme.tool"));
        Assert.Equal("1.1.0", NuGetPropsFile.Find(_manager.PropsPath, "Fake.Json")!.Value.Version);
    }

    [Fact]
    public void AChangeThatCannotBeRolledBackKeepsThePackagesProtected()
    {
        PackageManager.Detach();
        string root = Path.Combine(Project.LibraryPath, "PackageManager", "Transaction");
        string outside = PackageModelTests.TempDir();
        try
        {
            // A journal naming a file outside the project is never followed, so it stays unfinished.
            PackageTransaction.Begin(root, [Path.Combine(outside, "keep.txt")]);
            PackageManager reopened = Reopen();

            Assert.True(reopened.NeedsRecovery);
            Assert.NotNull(reopened.LoadError);
            Assert.True(AssetWriteGuard.IsReadOnly("Packages/com.acme.mine/a.txt"));

            // Once the journal is dealt with, trying again lets the packages be used.
            Directory.Delete(root, true);
            Run(reopened.RetryRecovery());
            Assert.False(reopened.NeedsRecovery);
            Assert.Null(reopened.LoadError);
            Assert.False(AssetWriteGuard.IsReadOnly("Packages/com.acme.mine/a.txt"));
        }
        finally
        {
            if (Directory.Exists(outside)) Directory.Delete(outside, true);
        }
    }

    [Fact]
    public void AChangeRolledBackBeforeTheProjectOpensIsToldByTheManager()
    {
        PackageManager.Detach();
        string root = Path.Combine(Project.LibraryPath, "PackageManager", "Transaction");
        const string before = """{ "dependencies": { } }""";
        File.WriteAllText(_manager.ManifestPath, before);
        PackageTransaction.Begin(root, [_manager.ManifestPath], scope: Project.RootPath);
        File.WriteAllText(_manager.ManifestPath, "half written");

        // Rolled back before scripts compile; the manager attached after says so, rather than looking again.
        PackageManager.RecoverBeforeOpen(Project);
        Assert.Equal(before, File.ReadAllText(_manager.ManifestPath));

        PackageManager reopened = Reopen();
        Assert.Null(reopened.LoadError);
        Assert.False(reopened.NeedsRecovery);
        Assert.Contains(reopened.Operations, o => o.Title == PackageManager.RecoverTitle);
    }

    [Fact]
    public void AStepwiseOperationAskedToStopMidStepFinishesThatStepAndStartsNoOther()
    {
        var op = new PackageOperation("Test", null) { Stepwise = true };
        op.BeginCommit();
        Assert.True(op.CanCancel);
        op.Cancel();
        Assert.False(op.Token.IsCancellationRequested);

        op.EndCommit();
        Assert.True(op.Token.IsCancellationRequested);
        Assert.Throws<OperationCanceledException>(op.BeginCommit);
    }

    // A teammate moved the package on; this computer still has the old commit, unlocked and edited.
    private string PullNewerCommitOverAnEditedCopy()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Data/a.txt"] = "one" });
        Run(_manager.AddFromGitHub("acme/tool"));
        Run(_manager.SetEditable("com.acme.tool", true));
        File.WriteAllText(PackageFile("com.acme.tool", "Data/a.txt"), "my edit");

        string second = _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("2.0.0"), ["Data/a.txt"] = "two" });
        PackageLock pulled = PackageLock.Load(_manager.LockPath);
        pulled.Packages["com.acme.tool"].Commit = second;
        pulled.Save(_manager.LockPath);
        _manager.Reload();
        Assert.True(_manager.Find("com.acme.tool")!.OutOfSync);
        return second;
    }

    [Fact]
    public void DiscardingChangesToAPackageThatMovedOnElsewhereIsRefusedAndLeavesTheLockAlone()
    {
        string second = PullNewerCommitOverAnEditedCopy();

        PackageOperation discard = _manager.DiscardChanges("com.acme.tool");
        Assert.Equal(PackageOperationState.Failed, discard.State);
        Assert.Contains("Restore it instead", discard.Error);
        Assert.Equal(second, PackageLock.Load(_manager.LockPath).Packages["com.acme.tool"].Commit);
        Assert.Equal("my edit", File.ReadAllText(PackageFile("com.acme.tool", "Data/a.txt")));
    }

    [Fact]
    public void ALocalCopyOfAPackageThatMovedOnElsewhereRecordsWhatIsOnDisk()
    {
        _server.Commit("acme/tool", "v1.0.0", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        _server.Commit("acme/tool", "v2.0.0", new() { ["package.json"] = ToolPackageJson("2.0.0") });
        Run(_manager.AddFromGitHub("acme/tool#v1.0.0"));
        string installed = PackageLock.Load(_manager.LockPath).Packages["com.acme.tool"].Commit!;
        string onDisk = ProjectManifest.Load(_manager.ManifestPath).Dependencies["com.acme.tool"];

        // The pull moves the manifest to v2; the folder still holds v1.
        const string moved = "https://github.com/acme/tool.git#v2.0.0";
        ProjectManifest manifest = ProjectManifest.Load(_manager.ManifestPath);
        manifest.Dependencies["com.acme.tool"] = moved;
        manifest.Save(_manager.ManifestPath);
        _manager.Reload();
        Assert.True(_manager.Find("com.acme.tool")!.OutOfSync);

        Run(_manager.MakeLocalCopy("com.acme.tool"));
        PackageLockEntry copy = PackageLock.Load(_manager.LockPath).Packages["com.acme.tool"];
        Assert.Equal(onDisk, copy.Origin);
        Assert.Equal(installed, copy.OriginCommit);
    }

    [Fact]
    public void TheSamePackageWrittenAnotherWayIsNotOutOfSync()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        Run(_manager.AddFromGitHub("acme/tool"));

        // Someone rewrote the manifest's spec by hand, as owner/repo rather than the URL.
        ProjectManifest manifest = ProjectManifest.Load(_manager.ManifestPath);
        manifest.Dependencies["com.acme.tool"] = "acme/tool";
        manifest.Save(_manager.ManifestPath);
        _manager.Reload();

        Assert.False(_manager.Find("com.acme.tool")!.OutOfSync);
        Assert.True(PackageManager.SameSpec("acme/tool", "https://github.com/Acme/tool.git"));
        Assert.False(PackageManager.SameSpec("acme/tool", "acme/tool#v1.0.0"));
    }

    [Fact]
    public void OpeningTheProjectDoesNotReplaceALockedPackageWhoseFilesChangedHere()
    {
        PullNewerCommitOverAnEditedCopy();
        // The same pull locked it again; the edit made while it was unlocked is still in its files.
        ProjectManifest manifest = ProjectManifest.Load(_manager.ManifestPath);
        manifest.Editable.Remove("com.acme.tool");
        manifest.Save(_manager.ManifestPath);
        _manager.Reload();

        Run(_manager.RestoreMissing(automatic: true));
        Assert.Equal("my edit", File.ReadAllText(PackageFile("com.acme.tool", "Data/a.txt")));
        Assert.True(_manager.Find("com.acme.tool")!.OutOfSync);
    }

    [Fact]
    public void ALockChangedByAPullSetsTheFilesReadOnlyMarks()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Data/a.txt"] = "x" });
        Run(_manager.AddFromGitHub("acme/tool"));
        string file = PackageFile("com.acme.tool", "Data/a.txt");
        Assert.True(new FileInfo(file).IsReadOnly);

        // A teammate unlocked it; the pull brings only the manifest.
        ProjectManifest manifest = ProjectManifest.Load(_manager.ManifestPath);
        manifest.Editable["com.acme.tool"] = true;
        manifest.Save(_manager.ManifestPath);
        _manager.Reload();
        Assert.True(_manager.WhenIdle().Wait(TimeSpan.FromSeconds(60))); // the queued lock change
        Assert.False(new FileInfo(file).IsReadOnly);

        manifest.Editable.Remove("com.acme.tool");
        manifest.Save(_manager.ManifestPath);
        _manager.Reload();
        Assert.True(_manager.WhenIdle().Wait(TimeSpan.FromSeconds(60)));
        Assert.True(new FileInfo(file).IsReadOnly);
    }

    [Fact]
    public void AddingBackAPackageBringsBackTheNuGetPackagesItNeeds()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0", """, "nugetDependencies": { "Fake.Json": "1.0.0" }""") });
        _server.NuGet("Fake.Json", "1.0.0");
        Run(_manager.AddFromGitHub("acme/tool"));
        Assert.NotNull(NuGetPropsFile.Find(_manager.PropsPath, "Fake.Json"));

        // Removed elsewhere: the pull brings a manifest, lock and props file without it, and leaves its folder here.
        ProjectManifest manifest = ProjectManifest.Load(_manager.ManifestPath);
        manifest.Dependencies.Remove("com.acme.tool");
        manifest.Save(_manager.ManifestPath);
        PackageLock lockFile = PackageLock.Load(_manager.LockPath);
        lockFile.Packages.Remove("com.acme.tool");
        lockFile.Save(_manager.LockPath);
        NuGetPropsFile.Remove(_manager.PropsPath, "Fake.Json");
        _manager.Reload();

        Run(_manager.AddBack("com.acme.tool"));
        Assert.Equal("1.0.0", NuGetPropsFile.Find(_manager.PropsPath, "Fake.Json")!.Value.Version);
        Assert.Contains("Fake.Json", PackageLock.Load(_manager.LockPath).Packages["com.acme.tool"].IntroducedNuGet!);
    }

    [Fact]
    public void ANewLocalPackageNamedLikeOneRemovedHereIsNotTakenForIt()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        Run(_manager.AddFromGitHub("acme/tool"));
        ProjectManifest manifest = ProjectManifest.Load(_manager.ManifestPath);
        manifest.Dependencies.Remove("com.acme.tool");
        manifest.Save(_manager.ManifestPath);
        _manager.Reload();
        Assert.True(_manager.Find("com.acme.tool")!.Orphaned);

        // Its folder is deleted by hand, and a package of the same name is made: Library still has the old record.
        PackageFiles.DeleteDirectory(Path.Combine(_manager.InstallRoot, "com.acme.tool"));
        _manager.Reload();
        Run(_manager.CreateLocal(new PackageManager.NewPackageOptions("com.acme.tool", "Mine")));

        InstalledPackage mine = _manager.Find("com.acme.tool")!;
        Assert.False(mine.Orphaned);
        Assert.Equal(PackageSource.Local, mine.Source);
    }

    [Fact]
    public void ARepositoryWithoutAPackageJsonIsStillShownOnceTheManifestDropsIt()
    {
        _server.Commit("acme/Cool-Thing", "main", new() { ["Scripts/A.cs"] = "class A {}" });
        PackageOperation op = Run(_manager.AddFromGitHub("acme/Cool-Thing"));
        string name = op.InstalledName!;

        ProjectManifest manifest = ProjectManifest.Load(_manager.ManifestPath);
        manifest.Dependencies.Remove(name);
        manifest.Save(_manager.ManifestPath);
        _manager.Reload();

        Assert.True(_manager.Find(name)!.Orphaned);
    }

    [Fact]
    public void ALockedPackageTakesNoNewFilesFromEditorCodeThatWritesItself()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        Run(_manager.AddFromGitHub("acme/tool"));
        var refused = new List<string>();
        void Heard(string reason) => refused.Add(reason);
        AssetWriteGuard.Refused += Heard;
        try
        {
            Assert.True(AssetWriteGuard.Refuses("Packages/com.acme.tool", "create files in"));
            Assert.True(AssetWriteGuard.Refuses("Packages\\com.acme.tool\\Scripts\\", "create files in"));
            Assert.False(AssetWriteGuard.Refuses("Scenes", "create files in"));
            Assert.Equal(2, refused.Count);
        }
        finally
        {
            AssetWriteGuard.Refused -= Heard;
        }
    }

    [Fact]
    public async Task AnUpdateCheckCalledOffBeforeItStartsIsNotLeftRunning()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try { await _manager.CheckForUpdatesAsync(cancel: cancelled.Token); }
        catch (OperationCanceledException) { }
        Assert.False(_manager.IsCheckingForUpdates);
    }

    [Fact]
    public void AChangeWhoseRollBackFailsKeepsThePackagesProtectedUntilItIsFinished()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        _server.Commit("acme/other", "main", new() { ["package.json"] = """{ "name": "com.acme.other", "version": "1.0.0" }""" });
        Run(_manager.AddFromGitHub("acme/tool"));
        string before = File.ReadAllText(_manager.LockPath);

        // Something holds the lock file open: the change can't write it, and its roll back can't put it back either.
        PackageOperation add;
        using (new FileStream(_manager.LockPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            add = RunExpectingFailure(_manager.AddFromGitHub("acme/other"));

        Assert.Equal(PackageOperationState.Failed, add.State);
        Assert.True(_manager.NeedsRecovery);
        Assert.True(AssetWriteGuard.IsReadOnly("Packages/com.acme.mine/a.txt"));
        Assert.False(Directory.Exists(Path.Combine(_manager.InstallRoot, "com.acme.other")));
        RunExpectingFailure(_manager.AddFromGitHub("acme/other"));
        Assert.False(AssetWriteGuard.HoldsFileChanges);

        // Edited by hand meanwhile: trying again puts back only what did not go back, so this stays.
        ProjectManifest manifest = ProjectManifest.Load(_manager.ManifestPath);
        manifest.Editable["com.acme.tool"] = true;
        manifest.Save(_manager.ManifestPath);

        Run(_manager.RetryRecovery());
        Assert.False(_manager.NeedsRecovery);
        Assert.Equal(before, File.ReadAllText(_manager.LockPath));
        Assert.True(ProjectManifest.Load(_manager.ManifestPath).Editable["com.acme.tool"]);
        Assert.Equal(PackageOperationState.Succeeded, Run(_manager.AddFromGitHub("acme/other")).State);
    }

    [Fact]
    public void APackageIsFoundByItsExactNameBeforeOneThatDiffersInCase()
    {
        _server.NuGet("Fake.Json", "1.0.0");
        Run(_manager.CreateLocal(new PackageManager.NewPackageOptions("fake.json", "Mine")));
        Run(_manager.AddNuGet("Fake.Json", "1.0.0", editorOnly: false));

        Assert.Equal(PackageSource.NuGet, _manager.Find("Fake.Json")!.Source);
        Assert.Equal(PackageSource.Local, _manager.Find("fake.json")!.Source);
    }

    [Fact]
    public void APackageRemovedElsewhereIsNotAddedBackWhenTheProjectHasItByAnotherName()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        Run(_manager.AddFromGitHub("acme/tool"));

        // The pull lists the same repository under another name.
        ProjectManifest manifest = ProjectManifest.Load(_manager.ManifestPath);
        manifest.Dependencies.Remove("com.acme.tool");
        manifest.Dependencies["com.acme.renamed"] = "https://github.com/acme/tool.git";
        manifest.Save(_manager.ManifestPath);
        PackageLock lockFile = PackageLock.Load(_manager.LockPath);
        lockFile.Packages.Remove("com.acme.tool");
        lockFile.Save(_manager.LockPath);
        _manager.Reload();
        Assert.True(_manager.Find("com.acme.tool")!.Orphaned);

        PackageOperation back = _manager.AddBack("com.acme.tool");
        Assert.Equal(PackageOperationState.Failed, back.State);
        Assert.Contains("com.acme.renamed", back.Error);
        Assert.False(ProjectManifest.Load(_manager.ManifestPath).Dependencies.ContainsKey("com.acme.tool"));
    }

    [Fact]
    public void ALockChangedWhileTheEditorWasClosedSetsTheFilesReadOnlyMarksOnOpen()
    {
        Run(_manager.CreateLocal(new PackageManager.NewPackageOptions("com.me.tool", "Tool")));
        Run(_manager.SetEditable("com.me.tool", false));
        string file = PackageFile("com.me.tool", "package.json");
        Assert.True(new FileInfo(file).IsReadOnly);

        // Closed; a pull unlocks it; opened again.
        PackageManager.Detach();
        ProjectManifest manifest = ProjectManifest.Load(_manager.ManifestPath);
        manifest.Editable.Remove("com.me.tool");
        manifest.Save(_manager.ManifestPath);
        PackageManager reopened = Reopen();
        Assert.True(reopened.WhenIdle().Wait(TimeSpan.FromSeconds(60))); // the queued lock change

        Assert.True(reopened.Find("com.me.tool")!.Editable);
        Assert.False(new FileInfo(file).IsReadOnly);
    }

    [Fact]
    public void RemovingAPackageRemovesTheOneOfThatExactName()
    {
        _server.NuGet("Fake.Json", "1.0.0");
        Run(_manager.CreateLocal(new PackageManager.NewPackageOptions("fake.json", "Mine")));
        Run(_manager.AddNuGet("Fake.Json", "1.0.0", editorOnly: false));

        Run(_manager.Remove("Fake.Json"));
        Assert.Null(NuGetPropsFile.Find(_manager.PropsPath, "Fake.Json"));
        Assert.Equal(PackageSource.Local, _manager.Find("fake.json")!.Source);
        Assert.True(Directory.Exists(Path.Combine(_manager.InstallRoot, "fake.json")));
    }

    [Fact]
    public void TheSameRepositoryIsNotInstalledASecondTimeUnderAnotherName()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        Run(_manager.AddFromGitHub("acme/tool"));
        _server.Commit("acme/tool", "next", new() { ["package.json"] = """{ "name": "com.acme.renamed", "version": "2.0.0" }""" }, tag: false);

        PackageOperation add = RunExpectingFailure(_manager.AddFromGitHub("acme/tool#next"));
        Assert.Contains("com.acme.tool", add.Error);
        Assert.False(Directory.Exists(Path.Combine(_manager.InstallRoot, "com.acme.renamed")));
        Assert.False(ProjectManifest.Load(_manager.ManifestPath).Dependencies.ContainsKey("com.acme.renamed"));
    }

    [Fact]
    public void OpeningTheProjectRestoresAnUnlockedPackageNobodyEditedHere()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Data/a.txt"] = "one" });
        _server.Commit("acme/other", "main", new() { ["package.json"] = """{ "name": "com.acme.other", "version": "1.0.0" }""", ["Data/b.txt"] = "one" });
        Run(_manager.AddFromGitHub("acme/tool"));
        Run(_manager.AddFromGitHub("acme/other"));
        Run(_manager.SetEditable("com.acme.tool", true));
        Run(_manager.SetEditable("com.acme.other", true));
        File.WriteAllText(PackageFile("com.acme.tool", "Data/a.txt"), "my edit");

        // A pull moves both on.
        string tool = _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("2.0.0"), ["Data/a.txt"] = "two" });
        string other = _server.Commit("acme/other", "main", new() { ["package.json"] = """{ "name": "com.acme.other", "version": "2.0.0" }""", ["Data/b.txt"] = "two" });
        PackageLock pulled = PackageLock.Load(_manager.LockPath);
        pulled.Packages["com.acme.tool"].Commit = tool;
        pulled.Packages["com.acme.other"].Commit = other;
        pulled.Save(_manager.LockPath);
        _manager.Reload();

        Run(_manager.RestoreMissing(automatic: true));
        Assert.Equal("two", File.ReadAllText(PackageFile("com.acme.other", "Data/b.txt")));
        Assert.False(_manager.Find("com.acme.other")!.OutOfSync);
        Assert.Equal("my edit", File.ReadAllText(PackageFile("com.acme.tool", "Data/a.txt")));
        Assert.True(_manager.Find("com.acme.tool")!.OutOfSync);
    }

    [Fact]
    public void ARefreshWhileAPackageChangeMovesFoldersStillTakesInTheRestOfTheProject()
    {
        string inPackages = Path.Combine(Project.AssetsPath, "Packages", "com.me.loose", "b.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(inPackages)!);
        File.WriteAllText(Path.Combine(Project.AssetsPath, "a.txt"), "a");
        File.WriteAllText(inPackages, "b");

        using (AssetWriteGuard.HoldFileChanges())
        {
            Assets.Refresh();
            Assert.NotNull(Assets.GetEntry("a.txt"));
            Assert.Null(Assets.GetEntry("Packages/com.me.loose/b.txt"));
        }
        Assets.Refresh();
        Assert.NotNull(Assets.GetEntry("Packages/com.me.loose/b.txt"));
    }

    [Fact]
    public void ARestoreLetsTheAssetDatabaseTakeInEachPackageAsItLands()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        _server.Commit("acme/other", "main", new() { ["package.json"] = """{ "name": "com.acme.other", "version": "1.0.0" }""" });
        Run(_manager.AddFromGitHub("acme/tool"));
        Run(_manager.AddFromGitHub("acme/other"));
        DeleteInstalledPackages();

        // Whether the asset database is held off Assets/Packages while each package downloads.
        var heldWhileDownloading = new List<bool>();
        _server.OnRequest = url =>
        {
            if (url.StartsWith(FakePackageServer.CodeloadBase, StringComparison.Ordinal))
                lock (heldWhileDownloading) heldWhileDownloading.Add(AssetWriteGuard.HoldsFileChanges);
        };
        int before = _host.Refreshes;
        lock (_host.HeldAtRefresh) _host.HeldAtRefresh.Clear();

        Run(_manager.RestoreMissing());
        Assert.Equal([false, false], heldWhileDownloading);
        Assert.True(_host.Refreshes - before >= 3, $"{_host.Refreshes - before} refreshes"); // after each package, and at the end
        lock (_host.HeldAtRefresh) Assert.DoesNotContain(true, _host.HeldAtRefresh);
    }

    [Fact]
    public void AnEditMadeWhileTheProjectRestoresOnOpenIsLeftAlone()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Data/a.txt"] = "one" });
        _server.Commit("acme/other", "main", new() { ["package.json"] = """{ "name": "com.acme.other", "version": "1.0.0" }""", ["Data/a.txt"] = "one" });
        Run(_manager.AddFromGitHub("acme/tool"));
        Run(_manager.AddFromGitHub("acme/other"));
        Run(_manager.SetEditable("com.acme.tool", true));
        Run(_manager.SetEditable("com.acme.other", true));

        PackageLock pulled = PackageLock.Load(_manager.LockPath);
        pulled.Packages["com.acme.tool"].Commit = _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("2.0.0"), ["Data/a.txt"] = "two" });
        pulled.Packages["com.acme.other"].Commit = _server.Commit("acme/other", "main", new() { ["package.json"] = """{ "name": "com.acme.other", "version": "2.0.0" }""", ["Data/a.txt"] = "two" });
        pulled.Save(_manager.LockPath);
        _manager.Reload();

        // Neither is edited when the restore starts; while the first downloads, the user edits the second.
        string? first = null, second = null;
        _server.OnRequest = url =>
        {
            if (!url.StartsWith(FakePackageServer.CodeloadBase, StringComparison.Ordinal) || first != null) return;
            (first, second) = url.Contains("/acme/tool/") ? ("com.acme.tool", "com.acme.other") : ("com.acme.other", "com.acme.tool");
            File.WriteAllText(PackageFile(second, "Data/a.txt"), "my edit");
        };
        PackageOperation restore = Run(_manager.RestoreMissing(automatic: true));

        Assert.Equal("two", File.ReadAllText(PackageFile(first!, "Data/a.txt")));
        Assert.Equal("my edit", File.ReadAllText(PackageFile(second!, "Data/a.txt")));
        Assert.True(_manager.Find(second!)!.OutOfSync);
        Assert.False(restore.IsFor(second!));
        Assert.Contains(restore.Notes, n => n.Contains(_manager.Find(second!)!.Title));
    }

    [Fact]
    public void AnotherEditorWithTheProjectOpenKeepsThisOneFromChangingItsPackages()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        string file = Path.Combine(Project.RootPath, "Directory.Build.props");
        string journal = Path.Combine(Project.LibraryPath, "PackageManager", "Transaction");
        PackageManager.Detach();

        PackageManager reopened;
        string owner = Path.Combine(Project.LibraryPath, "PackageManager", "owner.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(owner)!);
        using (new FileStream(owner, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            // The other one is in the middle of a change: its journal is not this editor's to roll back.
            PackageTransaction.Begin(journal, [file], scope: Project.RootPath);
            reopened = Reopen();
            Assert.True(reopened.NeedsRecovery);
            Assert.True(PackageTransaction.HasUnfinished(journal));

            PackageOperation add = reopened.AddFromGitHub("acme/tool");
            Assert.Equal(PackageOperationState.Failed, add.State);
            Assert.Contains("Another Prowl editor", add.Error);
            // Paused, not broken: the journal is the other editor's, and Try Again waits for it.
            Assert.Equal(PackageBlock.Paused, reopened.Block);
            // Pressed too soon, Resume is "not now", not a failure: it isn't kept with the problems.
            PackageOperation resume = RunExpectingFailure(reopened.RetryRecovery());
            Assert.Equal(PackageManager.ResumeTitle, resume.Title);
            Assert.True(resume.Refused);
            // Tried on its own, as the editor does every few seconds, it says nothing either.
            PackageOperation auto = RunExpectingFailure(reopened.RetryRecovery(automatic: true));
            Assert.True(auto.Refused);
            Assert.True(auto.Quiet);
        }

        // Closed: trying again takes the packages, and finishes what it left.
        Run(reopened.RetryRecovery());
        Assert.False(reopened.NeedsRecovery);
        Assert.False(PackageTransaction.HasUnfinished(journal));
        Assert.Equal(PackageBlock.None, reopened.Block);
        Run(reopened.AddFromGitHub("acme/tool"));
    }

    [Fact]
    public void ACommandLineBuildReadsPackagesTheEditorHasOpenButChangesNone()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        Run(_manager.AddFromGitHub("acme/tool"));
        string root = _manager.InstallRoot;
        PackageManager.Detach();

        string owner = Path.Combine(Project.LibraryPath, "PackageManager", "owner.lock");
        using (new FileStream(owner, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            // All in place: the build reads them as they are.
            Assert.True(EditorPackageHost.RestoreForBuild(Project));
            Assert.Equal(PackageBlock.Paused, PackageManager.Instance!.Block);

            // One to restore is the editor's to restore, so the build doesn't go ahead without it.
            PackageFiles.SetReadOnly(root, false);
            Directory.Delete(Path.Combine(root, "com.acme.tool"), true);
            Assert.False(EditorPackageHost.RestoreForBuild(Project));
            Assert.False(Directory.Exists(Path.Combine(root, "com.acme.tool")));
        }
    }

    [Fact]
    public void ABuildAndAPackageChangeNeverOverlap()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });

        // While a build reads the project, a change is refused rather than made under it.
        using (IDisposable? build = _manager.HoldForBuild(out string? none))
        {
            Assert.NotNull(build);
            Assert.Null(none);
            Assert.True(_manager.IsBuilding);
            PackageOperation refused = _manager.AddFromGitHub("acme/tool");
            Assert.Equal(PackageOperationState.Failed, refused.State);
            Assert.Contains("build", refused.Error);
            // Not now, rather than a failure of the package: told, but not kept with it.
            Assert.True(refused.Refused);
            Assert.DoesNotContain(refused, _manager.Operations);
            Assert.Equal(PackageBlock.Building, _manager.Block);
        }
        Assert.False(_manager.IsBuilding);
        Assert.Equal(PackageBlock.None, _manager.Block);

        // While a change runs, a build doesn't start.
        using var gate = new ManualResetEventSlim();
        _server.OnRequest = _ => gate.Wait(TimeSpan.FromSeconds(30));
        PackageOperation add = _manager.AddFromGitHub("acme/tool");
        Assert.Null(_manager.HoldForBuild(out string? why));
        Assert.Contains("changing the project's packages", why);
        gate.Set();
        Run(add);

        using IDisposable? after = _manager.HoldForBuild(out _);
        Assert.NotNull(after);
    }

    [Fact]
    public void ABuildInAnotherProcessAndAChangeHereNeverOverlap()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        string buildLock = Path.Combine(Project.LibraryPath, "PackageManager", "build.lock");

        // Held shared, as a command line build holds it while it reads the project: a change here waits for it.
        using (new FileStream(buildLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            // Turned away once its download was done, before it changed anything: "not now", too.
            PackageOperation turned = RunExpectingFailure(_manager.AddFromGitHub("acme/tool"));
            Assert.Contains("build", turned.Error);
            Assert.True(turned.Refused);
            _manager.ReloadIfChanged();
            Assert.Equal(PackageBlock.Building, _manager.Block);
            Assert.True(_manager.Find("com.acme.tool") == null);
        }
        _manager.ReloadIfChanged();
        Assert.Equal(PackageBlock.None, _manager.Block);

        // Held unshared, as another editor's change holds it: a build here doesn't start.
        using (new FileStream(buildLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Null(_manager.HoldForBuild(out string? why));
            Assert.Contains("Another Prowl editor", why);
            Assert.Equal(why, _manager.BuildBlocked());
        }

        Run(_manager.AddFromGitHub("acme/tool"));
        Assert.Null(_manager.BuildBlocked());
        using IDisposable? build = _manager.HoldForBuild(out _);
        Assert.NotNull(build);
    }

    [Fact]
    public void ABuildDoesNotStartOverAnotherEditorsUnfinishedChange()
    {
        PackageManager.Detach();
        string owner = Path.Combine(Project.LibraryPath, "PackageManager", "owner.lock");
        string journal = Path.Combine(Project.LibraryPath, "PackageManager", "Transaction");
        using (new FileStream(owner, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            // The other editor's change, under way: like every change, it has put the project's package files aside.
            PackageTransaction.Begin(journal, [Path.Combine(Project.RootPath, "Directory.Build.props")], scope: Project.RootPath);
            PackageManager reopened = Reopen();
            Assert.Equal(PackageBlock.Paused, reopened.Block);
            Assert.Null(reopened.HoldForBuild(out string? why));
            Assert.Contains("didn't finish", why);
            // This editor's asset database leaves Assets/Packages be while the other editor's change runs there.
            Assert.True(EditorAssetBackend.HeldPackagePaths()("Packages/com.acme.tool/a.txt"));
        }
    }

    [Fact]
    public void APassOverAssetsHeldAtItsStartStaysHeldToItsEnd()
    {
        IDisposable hold = AssetWriteGuard.HoldFileChanges();
        Func<string, bool> skip = EditorAssetBackend.HeldPackagePaths();
        hold.Dispose();
        // Let go partway, the pass still leaves what it passed over as the database has it, so none of it is taken for gone.
        Assert.True(skip("Packages/com.acme.tool/a.txt"));
        Assert.False(skip("Scenes/a.scene"));

        // Not held at the start, one that begins partway holds it from then on, even once it ends.
        Func<string, bool> later = EditorAssetBackend.HeldPackagePaths();
        Assert.False(later("Packages/com.acme.tool/a.txt"));
        using (AssetWriteGuard.HoldFileChanges()) Assert.True(later("Packages/com.acme.tool/a.txt"));
        Assert.True(later("Packages/com.acme.tool/a.txt"));
    }

    [Fact]
    public void ARemoveTakesNoNuGetPackageTheUserWasNotShown()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0", """, "nugetDependencies": { "Fake.Json": "1.0.0" }""") });
        _server.NuGet("Fake.Json", "1.0.0");
        Run(_manager.AddFromGitHub("acme/tool"));

        Run(_manager.Remove("com.acme.tool", alsoConfirmed: [], nugetConfirmed: []));
        Assert.Null(_manager.Find("com.acme.tool"));
        Assert.NotNull(NuGetPropsFile.Find(_manager.PropsPath, "Fake.Json"));
    }

    [Fact]
    public void AJournalNamingFilesNoPackageChangeTouchesIsNotFollowed()
    {
        PackageManager.Detach();
        // A project zipped with its Library, say, whose journal names the project's .git as a folder the change placed.
        string git = Path.Combine(Project.RootPath, ".git");
        Directory.CreateDirectory(git);
        File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/main");
        string journal = Path.Combine(Project.LibraryPath, "PackageManager", "Transaction");
        Directory.CreateDirectory(journal);
        File.WriteAllText(Path.Combine(journal, "journal.json"), JsonSerializer.Serialize(new
        {
            Files = Array.Empty<object>(),
            Folders = new[] { new { Target = git, Backup = (string?)null, Kept = false, Aside = (string?)null, Token = "t" } },
            CreatedFolders = Array.Empty<string>(),
        }));

        PackageManager reopened = Reopen();
        Assert.True(reopened.NeedsRecovery);
        Assert.Equal(PackageBlock.Unfinished, reopened.Block);
        Assert.True(File.Exists(Path.Combine(git, "HEAD")));
        Assert.True(PackageTransaction.HasUnfinished(journal));
        PackageManager.Detach();

        // Nor one that would take away Assets/Packages itself, which holds the project's own packages too.
        string install = Path.Combine(Project.AssetsPath, PackageManager.InstallFolderName);
        Directory.CreateDirectory(Path.Combine(install, "com.me.own"));
        File.WriteAllText(Path.Combine(install, "com.me.own", "package.json"), """{ "name": "com.me.own" }""");
        File.WriteAllText(Path.Combine(journal, "journal.json"), JsonSerializer.Serialize(new
        {
            Files = Array.Empty<object>(),
            Folders = new[] { new { Target = install, Backup = (string?)null, Kept = false, Aside = (string?)null, Token = "t" } },
            CreatedFolders = Array.Empty<string>(),
        }));
        reopened = Reopen();
        Assert.Equal(PackageBlock.Unfinished, reopened.Block);
        Assert.True(File.Exists(Path.Combine(install, "com.me.own", "package.json")));
    }

    [Fact]
    public void AnInstalledPackageKeepsNoPlacingToken()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        Run(_manager.AddFromGitHub("acme/tool"));
        Assert.False(File.Exists(PackageFile("com.acme.tool", PackageTransaction.PlacingTokenName)));
        Run(_manager.MakeLocalCopy("com.acme.tool"));
        Assert.False(File.Exists(PackageFile("com.acme.tool", PackageTransaction.PlacingTokenName)));
    }

    [Fact]
    public void UnderCentralPackageManagementAVersionGoesInDirectoryPackagesProps()
    {
        _server.NuGet("Fake.Json", "1.0.0", "1.5.0");
        _server.NuGet("Fake.Core", "2.0.0", "3.0.0");
        string central = Path.Combine(Project.RootPath, NuGetPropsFile.CentralFileName);
        File.WriteAllText(central, """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Fake.Core" Version="2.0.0" />
              </ItemGroup>
            </Project>
            """);
        Assert.Equal(NuGetVersioning.Central, NuGetPropsFile.VersioningOf(_manager.PropsPath));
        string? CentralVersion(string id) => System.Xml.Linq.XDocument.Load(central).Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "PackageVersion" && (string?)e.Attribute("Include") == id)?.Attribute("Version")?.Value;

        // The reference carries no version; the version goes beside the others.
        Run(_manager.AddNuGet("Fake.Json", "1.0.0", editorOnly: false));
        Assert.Contains("""<PackageReference Include="Fake.Json" />""", File.ReadAllText(_manager.PropsPath));
        Assert.Equal("1.0.0", CentralVersion("Fake.Json"));

        // One the project set already is the version it gets, unless another is asked for, which changes it there.
        Run(_manager.AddNuGet("Fake.Core", null, editorOnly: false));
        Assert.Equal("2.0.0", CentralVersion("Fake.Core"));
        Assert.NotNull(NuGetPropsFile.Find(_manager.PropsPath, "Fake.Core"));
        PackageOperation changed = Run(_manager.AddNuGet("Fake.Core", "3.0.0", editorOnly: false));
        Assert.Equal("3.0.0", CentralVersion("Fake.Core"));
        Assert.Contains(changed.Notes, n => n.Contains("2.0.0"));

        // The list shows the version set there, so the package moves between groups like any other.
        Assert.Equal("3.0.0", _manager.Find("Fake.Core")!.Version);
        Run(_manager.SetNuGetEditorOnly("Fake.Core", true));
        Assert.True(NuGetPropsFile.Find(_manager.PropsPath, "Fake.Core")!.Value.EditorOnly);
        Assert.Equal("3.0.0", CentralVersion("Fake.Core"));

        // A version of the reference's own would win over the central one, so setting one there takes it out.
        File.WriteAllText(_manager.PropsPath, File.ReadAllText(_manager.PropsPath)
            .Replace("""<PackageReference Include="Fake.Core" />""", """<PackageReference Include="Fake.Core" VersionOverride="2.0.0" />"""));
        _manager.Reload();
        Assert.Equal("2.0.0", _manager.Find("Fake.Core")!.Version);
        PackageOperation overridden = Run(_manager.AddNuGet("Fake.Core", "3.0.0", editorOnly: true));
        Assert.DoesNotContain("VersionOverride", File.ReadAllText(_manager.PropsPath));
        Assert.Contains(overridden.Notes, n => n.Contains("2.0.0"));

        // A package needing a newer one raises it where it is set.
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0", """, "nugetDependencies": { "Fake.Json": "1.5.0" }""") });
        PackageOperation add = Run(_manager.AddFromGitHub("acme/tool"));
        Assert.Equal("1.5.0", CentralVersion("Fake.Json"));
        Assert.Contains(add.Notes, n => n.Contains("Raised"));
        Run(_manager.Remove("com.acme.tool"));

        // Removed, the version this wrote goes with it; the one the project set stays.
        Run(_manager.Remove("Fake.Json"));
        Assert.Null(CentralVersion("Fake.Json"));
        Run(_manager.Remove("Fake.Core"));
        Assert.Equal("3.0.0", CentralVersion("Fake.Core"));
    }

    [Fact]
    public void WhatARollBackKeptIsToldEvenWhenTheRestCouldNotGoBack()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Data/a.txt"] = "original" });
        Run(_manager.AddFromGitHub("acme/tool"));
        PackageManager.Detach();

        // A change put the package aside, then the editor died. Meanwhile a folder of the same name appeared, and a file
        // to put back has a folder in its way.
        string root = Path.Combine(Project.LibraryPath, "PackageManager", "Transaction");
        string target = PackageFile("com.acme.tool", ""), backup = Path.Combine(root, "folders", "0");
        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        Directory.Move(target, backup);
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "mine.txt"), "mine");
        string blocked = Path.Combine(Project.RootPath, NuGetPropsFile.CentralFileName), copy = Path.Combine(root, "files", "0");
        Directory.CreateDirectory(blocked);
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.WriteAllText(copy, "<Project />");
        File.WriteAllText(Path.Combine(root, "journal.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            Files = new[] { new { Path = blocked, Copy = (string?)copy, Left = (string?)null } },
            Folders = new[] { new { Target = target, Backup = (string?)backup, Kept = false, Aside = (string?)null, Token = (string?)null } },
            CreatedFolders = Array.Empty<string>(),
        }));

        // The package went back, and where the folder that appeared went is said, though the roll back didn't finish.
        PackageManager reopened = Reopen();
        Assert.Equal(PackageBlock.Unfinished, reopened.Block);
        Assert.Contains("appeared", reopened.BlockReason);
        Assert.Equal("original", File.ReadAllText(PackageFile("com.acme.tool", "Data/a.txt")));

        Directory.Delete(blocked);
        Run(reopened.RetryRecovery());
        Assert.Equal(PackageBlock.None, reopened.Block);
    }

    [Fact]
    public void NuGetVersionsSetCentrallyFromAboveTheProjectAreNotWrittenOver()
    {
        _server.NuGet("Fake.Json", "1.0.0");
        // A reference without a version, set by a Directory.Packages.props above the project, which isn't its to change.
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(Project.RootPath)!, NuGetPropsFile.CentralFileName), """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Fake.Core" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(_manager.PropsPath, """
            <Project>
              <ItemGroup>
                <PackageReference Include="Fake.Core" />
              </ItemGroup>
            </Project>
            """);
        _manager.Reload();
        Assert.Equal(NuGetVersioning.CentralElsewhere, NuGetPropsFile.VersioningOf(_manager.PropsPath));
        // Its version is read from there, and fixed here.
        Assert.Equal("1.0.0", _manager.Find("Fake.Core")!.Version);
        Assert.True(_manager.Find("Fake.Core")!.VersionSetAbove);

        PackageOperation refused = RunExpectingFailure(_manager.AddNuGet("Fake.Json", "1.0.0", editorOnly: false));
        Assert.Contains("Directory.Packages.props", refused.Error);
        Assert.DoesNotContain("Fake.Json", File.ReadAllText(_manager.PropsPath));
        Assert.False(File.Exists(Path.Combine(Project.RootPath, NuGetPropsFile.CentralFileName)));
    }

    [Fact]
    public void APackagesNuGetDependenciesUnderVersionsSetAboveAreTakenAsSetThere()
    {
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(Project.RootPath)!, NuGetPropsFile.CentralFileName), """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Fake.Core" Version="[1.0.0,2.0.0)" />
              </ItemGroup>
            </Project>
            """);
        _manager.Reload();
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0", """, "nugetDependencies": { "Fake.Core": "1.0.0", "Fake.Json": "1.0.0" }""") });
        PackageOperation add = Run(_manager.AddFromGitHub("acme/tool"));

        // One set there as a range goes in as set there, with a word to check it; one that file doesn't list is its
        // owner's to add, and the package goes in without it.
        Assert.NotNull(_manager.Find("com.acme.tool"));
        string props = File.ReadAllText(_manager.PropsPath);
        Assert.Contains("""<PackageReference Include="Fake.Core" />""", props);
        Assert.DoesNotContain("Fake.Json", props);
        Assert.Contains(add.Warnings, w => w.Contains("Fake.Core") && w.Contains("can't compare"));
        Assert.Contains(add.Warnings, w => w.Contains("Fake.Json") && w.Contains("doesn't list"));
        Assert.False(File.Exists(Path.Combine(Project.RootPath, NuGetPropsFile.CentralFileName)));
    }

    [Fact]
    public void ANuGetPackageSetAboveAsARangeIsAddedAsSetThere()
    {
        _server.NuGet("Fake.Json", "1.0.0", "1.5.0");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(Project.RootPath)!, NuGetPropsFile.CentralFileName), """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Fake.Json" Version="[1.0.0,2.0.0)" />
              </ItemGroup>
            </Project>
            """);
        _manager.Reload();

        // Added with no version asked for, as from the search, it takes the range set there and writes none.
        PackageOperation add = Run(_manager.AddNuGet("Fake.Json", null, editorOnly: false));
        Assert.Contains("""<PackageReference Include="Fake.Json" />""", File.ReadAllText(_manager.PropsPath));
        Assert.Contains(add.Notes, n => n.Contains("[1.0.0,2.0.0)"));
        Assert.Equal("[1.0.0,2.0.0)", _manager.Find("Fake.Json")!.Version);

        // Moved between groups with the version it has, as the Editor only switch does.
        Run(_manager.SetNuGetEditorOnly("Fake.Json", true));
        Assert.True(_manager.Find("Fake.Json")!.EditorOnly);
        Assert.False(File.Exists(Path.Combine(Project.RootPath, NuGetPropsFile.CentralFileName)));
    }

    [Fact]
    public void ARangeInTheProjectsOwnCentralFileIsLeftAsItIs()
    {
        _server.NuGet("Fake.Json", "1.0.0");
        string central = Path.Combine(Project.RootPath, NuGetPropsFile.CentralFileName);
        File.WriteAllText(central, """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Fake.Json" Version="[1.0.0,2.0.0)" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(_manager.PropsPath, """
            <Project>
              <ItemGroup>
                <PackageReference Include="Fake.Json" />
              </ItemGroup>
            </Project>
            """);
        _manager.Reload();

        // Changing its group leaves the version the project chose.
        Run(_manager.SetNuGetEditorOnly("Fake.Json", true));
        Assert.True(_manager.Find("Fake.Json")!.EditorOnly);
        Assert.Contains("""Version="[1.0.0,2.0.0)" """, File.ReadAllText(central));

        // So does a package needing it, which says to check the range covers what it needs.
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0", """, "nugetDependencies": { "Fake.Json": "1.0.0" }""") });
        PackageOperation add = Run(_manager.AddFromGitHub("acme/tool"));
        Assert.Contains("""Version="[1.0.0,2.0.0)" """, File.ReadAllText(central));
        Assert.Contains(add.Warnings, w => w.Contains("Fake.Json") && w.Contains("can't compare"));
    }

    [Fact]
    public void AnAutomaticRestoreLeavesAPackageWithUnreadableOrUnsavedFiles()
    {
        PullNewCommitsOfTwoEditablePackages();

        // A file held open can't be told unchanged, so its package is left, and the other goes ahead.
        PackageOperation restore;
        using (new FileStream(PackageFile("com.acme.other", "Data/a.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            restore = Run(_manager.RestoreMissing(automatic: true));
        Assert.Equal("two", File.ReadAllText(PackageFile("com.acme.tool", "Data/a.txt")));
        Assert.Equal("one", File.ReadAllText(PackageFile("com.acme.other", "Data/a.txt")));
        Assert.Contains(restore.Notes, n => n.Contains("couldn't be read"));
        Assert.False(restore.IsFor("com.acme.other"));

        // A script open on it with unsaved edits is an edit too.
        _host.Unsaved.Add("com.acme.other");
        restore = Run(_manager.RestoreMissing(automatic: true));
        Assert.Equal("one", File.ReadAllText(PackageFile("com.acme.other", "Data/a.txt")));
        Assert.Contains(restore.Notes, n => n.Contains("unsaved"));

        // Saved and closed, it's restored.
        _host.Unsaved.Clear();
        Run(_manager.RestoreMissing(automatic: true));
        Assert.Equal("two", File.ReadAllText(PackageFile("com.acme.other", "Data/a.txt")));
    }

    [Fact]
    public void ARestoreByNameRestoresJustThose()
    {
        PullNewCommitsOfTwoEditablePackages();

        PackageOperation restore = Run(_manager.RestoreMissing(names: ["com.acme.tool"]));
        Assert.Equal("two", File.ReadAllText(PackageFile("com.acme.tool", "Data/a.txt")));
        Assert.Equal("one", File.ReadAllText(PackageFile("com.acme.other", "Data/a.txt")));
        Assert.True(_manager.Find("com.acme.other")!.OutOfSync);
        Assert.False(restore.IsFor("com.acme.other"));
    }

    [Fact]
    public void ARemoveTakesNoDependencyTheUserWasNotShown()
    {
        _server.Commit("acme/core", "main", new() { ["package.json"] = """{ "name": "com.acme.core" }""" });
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0", """, "dependencies": { "com.acme.core": "acme/core" }""") });
        Run(_manager.AddFromGitHub("acme/tool"));

        // The dialog listed nothing else going (it was opened before the dependency came to be removable with it).
        Run(_manager.Remove("com.acme.tool", alsoConfirmed: []));
        Assert.Null(_manager.Find("com.acme.tool"));
        Assert.NotNull(_manager.Find("com.acme.core"));
    }

    // Two editable GitHub packages, then a pull that moves both to new commits: both out of line, their folders there.
    private void PullNewCommitsOfTwoEditablePackages()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Data/a.txt"] = "one" });
        _server.Commit("acme/other", "main", new() { ["package.json"] = """{ "name": "com.acme.other", "version": "1.0.0" }""", ["Data/a.txt"] = "one" });
        Run(_manager.AddFromGitHub("acme/tool"));
        Run(_manager.AddFromGitHub("acme/other"));
        Run(_manager.SetEditable("com.acme.tool", true));
        Run(_manager.SetEditable("com.acme.other", true));

        PackageLock pulled = PackageLock.Load(_manager.LockPath);
        pulled.Packages["com.acme.tool"].Commit = _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("2.0.0"), ["Data/a.txt"] = "two" });
        pulled.Packages["com.acme.other"].Commit = _server.Commit("acme/other", "main", new() { ["package.json"] = """{ "name": "com.acme.other", "version": "2.0.0" }""", ["Data/a.txt"] = "two" });
        pulled.Save(_manager.LockPath);
        _manager.Reload();
        Assert.True(_manager.Find("com.acme.tool")!.OutOfSync);
        Assert.True(_manager.Find("com.acme.other")!.OutOfSync);
    }

    [Fact]
    public void AnEditSavedWhileAnUpdateIsPreparedStopsItAndIsKept()
    {
        _server.Commit("acme/tool", "v1.0.0", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Data/a.txt"] = "original" });
        _server.Commit("acme/tool", "v1.1.0", new() { ["package.json"] = ToolPackageJson("1.1.0"), ["Data/a.txt"] = "new" });
        Run(_manager.AddFromGitHub("acme/tool#v1.0.0"));
        Run(_manager.SetEditable("com.acme.tool", true));

        // Saved by the IDE as the new files get their .meta files: after any look at the old ones before placing them.
        string file = PackageFile("com.acme.tool", "Data/a.txt");
        _host.OnImport = _ =>
        {
            if (File.Exists(file) && File.ReadAllText(file) == "original") File.WriteAllText(file, "my edit");
        };
        PackageOperation refused = RunExpectingFailure(_manager.ChangeVersion("com.acme.tool", "v1.1.0"));
        _host.OnImport = null;

        Assert.Contains("changes of its own", refused.Error);
        Assert.Equal("my edit", File.ReadAllText(file));
        Assert.False(_manager.NeedsRecovery);
        Assert.Equal("1.0.0", _manager.Find("com.acme.tool")!.Version);
    }

    [Fact]
    public void AFolderCopiedInWhileANewPackageIsPreparedIsLeftAsItIs()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0"), ["Data/a.txt"] = "theirs" });
        string mine = Path.Combine(_manager.InstallRoot, "com.acme.tool");
        _host.OnImport = _ =>
        {
            if (Directory.Exists(mine)) return;
            Directory.CreateDirectory(mine);
            File.WriteAllText(Path.Combine(mine, "mine.txt"), "mine");
        };
        PackageOperation add = RunExpectingFailure(_manager.AddFromGitHub("acme/tool"));
        _host.OnImport = null;

        Assert.Contains("appeared", add.Error);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(mine, "mine.txt")));
        Assert.False(File.Exists(Path.Combine(mine, "Data", "a.txt")));
        Assert.False(_manager.NeedsRecovery);
    }

    [Fact]
    public void AFolderThatAppearsBeforeAGitHubPackageIsPlacedIsLeftAsItIs()
    {
        _server.Commit("other/core", "main", new() { ["package.json"] = """{ "name": "com.other.core", "version": "1.0.0" }""" });
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0", """, "dependencies": { "com.other.core": "other/core" }""") });

        // Copied in by hand while the user reads the dependency dialog.
        string mine = Path.Combine(_manager.InstallRoot, "com.acme.tool");
        _host.OnConfirm = () =>
        {
            Directory.CreateDirectory(mine);
            File.WriteAllText(Path.Combine(mine, "mine.txt"), "mine");
        };
        PackageOperation add = RunExpectingFailure(_manager.AddFromGitHub("acme/tool"));

        Assert.Contains("appeared", add.Error);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(mine, "mine.txt")));
        Assert.False(ProjectManifest.Load(_manager.ManifestPath).Dependencies.ContainsKey("com.acme.tool"));
        Assert.False(Directory.Exists(Path.Combine(_manager.InstallRoot, "com.other.core")));
    }

    [Fact]
    public void ARestoreSkipsAPackageTheManifestDroppedWhileItRan()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        _server.Commit("acme/other", "main", new() { ["package.json"] = """{ "name": "com.acme.other", "version": "1.0.0" }""" });
        Run(_manager.AddFromGitHub("acme/tool"));
        Run(_manager.AddFromGitHub("acme/other"));
        DeleteInstalledPackages();

        // As the first package lands, a pull drops the other one.
        string? dropped = null;
        _host.OnRefresh = () =>
        {
            if (dropped != null) return;
            ProjectManifest manifest = ProjectManifest.Load(_manager.ManifestPath);
            dropped = manifest.Dependencies.Keys.First(n => !Directory.Exists(Path.Combine(_manager.InstallRoot, n)));
            manifest.Dependencies.Remove(dropped);
            manifest.Save(_manager.ManifestPath);
        };
        Run(_manager.RestoreMissing());

        Assert.NotNull(dropped);
        Assert.False(Directory.Exists(Path.Combine(_manager.InstallRoot, dropped)));
        Assert.Single(Directory.GetDirectories(_manager.InstallRoot));
    }

    [Fact]
    public void ARestoreStopsWhenAStepCannotBeRolledBack()
    {
        _server.Commit("acme/tool", "main", new() { ["package.json"] = ToolPackageJson("1.0.0") });
        _server.Commit("acme/other", "main", new() { ["package.json"] = """{ "name": "com.acme.other", "version": "1.0.0" }""" });
        Run(_manager.AddFromGitHub("acme/tool"));
        Run(_manager.AddFromGitHub("acme/other"));
        DeleteInstalledPackages();
        int before = _host.Refreshes;

        // This computer's install records are open elsewhere: the first step can't write them, nor put them back.
        PackageOperation restore;
        using (new FileStream(Path.Combine(Project.LibraryPath, "PackageManager", "installed.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            restore = RunExpectingFailure(_manager.RestoreMissing());

        Assert.Contains("not tried", restore.Error);
        Assert.True(_manager.NeedsRecovery);
        Assert.True(_host.Refreshes > before);
        lock (_host.HeldAtRefresh) Assert.DoesNotContain(true, _host.HeldAtRefresh);
        Run(_manager.RetryRecovery());
    }

    // ---- Helpers ----

    private PackageManager Reopen()
    {
        var http = new HttpClient(_server);
        return PackageManager.Attach(Project, _host,
            new GitHubClient(http, token: null, FakePackageServer.ApiBase, FakePackageServer.CodeloadBase),
            new NuGetClient(http, FakePackageServer.NuGetIndex), restoreMissing: false, git: ApiOnly);
    }

    private void DeleteInstalledPackages()
    {
        DeletePackageFolders(_manager);
        _manager.Reload();
    }

    /// <summary>
    /// Deletes every package folder, in the project's Packages folder and in Assets/Packages, as a fresh clone has none
    /// of the restored ones. Their .meta files, which are committed, and manifest.json beside them stay.
    /// </summary>
    internal static void DeletePackageFolders(PackageManager manager)
    {
        foreach (string root in new[] { manager.InstallRoot, manager.AssetsInstallRoot })
        {
            if (!Directory.Exists(root)) continue;
            foreach (string folder in Directory.GetDirectories(root))
            {
                PackageFiles.SetReadOnly(folder, false);
                Directory.Delete(folder, true);
            }
        }
    }

    // Every file of the project the package manager may touch, by path, with its content.
    private Dictionary<string, string> ProjectFiles()
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string root in new[] { Project.AssetsPath, Project.PackagesPath })
        {
            if (!Directory.Exists(root)) continue;
            foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                files[Path.GetRelativePath(Project.RootPath, file)] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
            foreach (string folder in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
                files[Path.GetRelativePath(Project.RootPath, folder) + "/"] = "";
        }
        if (File.Exists(_manager.PropsPath))
            files["Directory.Build.props"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_manager.PropsPath)));
        return files;
    }
}

/// <summary>Records what the package manager tells the editor, instead of showing it.</summary>
internal sealed class TestPackageHost : IPackageHost
{
    public int Refreshes;
    public readonly List<PackageOperation> Finished = [];
    public bool ApproveDependencies = true;
    public readonly List<IReadOnlyList<string>> AskedAbout = [];

    public readonly List<bool> HeldAtRefresh = [];
    public Action? OnConfirm;
    public Action? OnRefresh;

    public Task<bool> ConfirmDependenciesAsync(string package, IReadOnlyList<string> dependencies, CancellationToken cancel)
    {
        lock (AskedAbout) AskedAbout.Add(dependencies);
        OnConfirm?.Invoke();
        return Task.FromResult(ApproveDependencies);
    }

    public void RefreshAssets(CancellationToken cancel)
    {
        lock (HeldAtRefresh) HeldAtRefresh.Add(AssetWriteGuard.HoldsFileChanges);
        Interlocked.Increment(ref Refreshes);
        OnRefresh?.Invoke();
    }

    /// <summary>Package folders (by name) with scripts open that have unsaved edits.</summary>
    public readonly HashSet<string> Unsaved = new(StringComparer.OrdinalIgnoreCase);

    public bool HasUnsavedEdits(string folder) => Unsaved.Contains(Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)));

    /// <summary>Package folders moved whole, into or out of Assets.</summary>
    public readonly List<(string From, string To)> Moved = [];

    public void PackageFolderMoved(string from, string to)
    {
        lock (Moved) Moved.Add((from, to));
    }

    public void OperationFinished(PackageOperation operation)
    {
        lock (Finished) Finished.Add(operation);
    }

    /// <summary>Told of each file as a package's new files get their .meta files, just before they are put in place.</summary>
    public Action<string>? OnImport;

    public Func<string, (string Importer, int Version)> ImporterLookup()
        => extension =>
        {
            OnImport?.Invoke(extension);
            string importer = EditorRegistries.GetImporterTypeName(extension);
            return (importer, EditorRegistries.CreateImporterByName(importer)?.Version ?? 1);
        };
}

/// <summary>
/// GitHub and NuGet, as far as the package manager sees them: commits on named refs served as GitHub-style zips,
/// tags, and a NuGet v3 feed with search, version lists and .nupkg downloads.
/// </summary>
internal sealed class FakePackageServer : HttpMessageHandler
{
    public const string ApiBase = "https://api.github.test";
    public const string CodeloadBase = "https://codeload.github.test";
    public const string NuGetIndex = "https://nuget.test/v3/index.json";

    private readonly Dictionary<string, Dictionary<string, string>> _refs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(string Repository, string Ref)> _tags = [];
    private readonly Dictionary<string, Dictionary<string, string>> _commits = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string[]> _nuget = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _unlisted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<(string Id, string Range)>> _nugetDependencies = new(StringComparer.OrdinalIgnoreCase);
    private int _counter;

    /// <summary>
    /// Puts a commit with <paramref name="files"/> on <paramref name="reference"/> and returns its id. The ref is a tag
    /// when <paramref name="tag"/> says so, or by default when it starts with "v".
    /// </summary>
    public string Commit(string repository, string reference, Dictionary<string, string> files, bool? tag = null)
    {
        string sha = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes($"{repository}:{reference}:{++_counter}")));
        lock (_commits)
        {
            if (!_refs.TryGetValue(repository, out Dictionary<string, string>? refs)) _refs[repository] = refs = new(StringComparer.Ordinal);
            refs[reference] = sha;
            _commits[sha] = files;
            if (tag ?? reference.StartsWith('v')) _tags.Add((repository.ToLowerInvariant(), reference));
        }
        return sha;
    }

    public void NuGet(string id, params string[] versions)
    {
        lock (_nuget) _nuget[id] = versions;
    }

    /// <summary>Hides a version from search, as an author unlisting it does; it can still be downloaded.</summary>
    public void Unlist(string id, string version)
    {
        lock (_nuget) _unlisted.Add($"{id}@{version}");
    }

    public void NuGetDependency(string id, string dependency, string range)
    {
        lock (_nuget)
        {
            if (!_nugetDependencies.TryGetValue(id, out List<(string, string)>? list)) _nugetDependencies[id] = list = [];
            list.Add((dependency, range));
        }
    }

    /// <summary>Called with each request's URL before it is answered, to change things while an operation runs.</summary>
    public Action<string>? OnRequest;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string url = request.RequestUri!.ToString();
        OnRequest?.Invoke(url);
        lock (_commits)
            return Task.FromResult(Route(url) ?? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{\"message\":\"Not Found\"}") });
    }

    private HttpResponseMessage? Route(string url)
    {
        Uri uri = new(url);
        string[] parts = uri.AbsolutePath.Trim('/').Split('/').Select(Uri.UnescapeDataString).ToArray();
        System.Collections.Specialized.NameValueCollection query = System.Web.HttpUtility.ParseQueryString(uri.Query);

        if (url.StartsWith(ApiBase, StringComparison.Ordinal) && parts is ["repos", var owner, var repo, "commits", .. var refParts])
        {
            string? sha = ResolveRef($"{owner}/{repo}", string.Join('/', refParts));
            return sha == null ? null : Text(sha);
        }
        if (url.StartsWith(ApiBase, StringComparison.Ordinal) && parts is ["repos", var o, var r, "tags"])
        {
            if (!_refs.TryGetValue($"{o}/{r}", out Dictionary<string, string>? refs)) return null;
            if (query["page"] is { } page && page != "1") return Json(Array.Empty<object>());
            string repository = $"{o}/{r}".ToLowerInvariant();
            var tags = refs.Where(kv => _tags.Contains((repository, kv.Key))).Select(kv => new { name = kv.Key, commit = new { sha = kv.Value } });
            return Json(tags);
        }
        if (url.StartsWith(CodeloadBase, StringComparison.Ordinal) && parts is [var zo, var zr, "zip", .. var zipRef])
        {
            string? sha = ResolveRef($"{zo}/{zr}", string.Join('/', zipRef));
            return sha == null ? null : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(GitHubZip(zr, sha)) };
        }

        if (url == NuGetIndex)
            return Json(new
            {
                version = "3.0.0",
                resources = new object[]
                {
                    new Dictionary<string, string> { ["@id"] = "https://nuget.test/v3/search", ["@type"] = "SearchQueryService/3.5.0" },
                    new Dictionary<string, string> { ["@id"] = "https://nuget.test/v3/flat/", ["@type"] = "PackageBaseAddress/3.0.0" },
                },
            });
        if (url.StartsWith("https://nuget.test/v3/search", StringComparison.Ordinal))
        {
            string q = query["q"] ?? "";
            bool pre = query["prerelease"] == "true";
            lock (_nuget)
            {
                // "packageid:X" asks for that one package, as nuget.org reads it.
                Func<string, bool> matches = q.StartsWith("packageid:", StringComparison.OrdinalIgnoreCase)
                    ? id => id.Equals(q["packageid:".Length..], StringComparison.OrdinalIgnoreCase)
                    : id => id.Contains(q, StringComparison.OrdinalIgnoreCase);
                return Json(new
                {
                    data = _nuget.Where(kv => matches(kv.Key)).Select(kv =>
                    {
                        string[] listed = [.. kv.Value.Where(v => !_unlisted.Contains($"{kv.Key}@{v}") && (pre || !v.Contains('-')))];
                        return new
                        {
                            id = kv.Key,
                            version = listed.Length > 0 ? listed[^1] : "",
                            description = "A fake package",
                            authors = new[] { "Fake" },
                            totalDownloads = 1234,
                            verified = true,
                            versions = listed.Select(v => new { version = v }),
                        };
                    }).Where(x => x.version.Length > 0),
                });
            }
        }
        if (url.StartsWith("https://nuget.test/v3/flat/", StringComparison.Ordinal) && parts.Length >= 4)
        {
            // v3/flat/{id}/index.json and v3/flat/{id}/{version}/{id}.{version}.nupkg, ids and versions lowercased.
            lock (_nuget)
            {
                KeyValuePair<string, string[]> package = _nuget.FirstOrDefault(kv => kv.Key.Equals(parts[2], StringComparison.OrdinalIgnoreCase));
                if (package.Key == null) return null;
                if (parts is [_, _, _, "index.json"]) return Json(new { versions = package.Value.Select(v => v.ToLowerInvariant()) });
                string? version = parts.Length == 5 ? package.Value.FirstOrDefault(v => v.Equals(parts[3], StringComparison.OrdinalIgnoreCase)) : null;
                if (version != null)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(NuPkg(package.Key, version, _nugetDependencies.GetValueOrDefault(package.Key) ?? [])) };
            }
        }
        return null;
    }

    private string? ResolveRef(string repository, string reference)
    {
        if (_commits.ContainsKey(reference)) return reference;
        if (!_refs.TryGetValue(repository, out Dictionary<string, string>? refs)) return null;
        if (reference == "HEAD") reference = "main";
        return refs.TryGetValue(reference, out string? sha) ? sha : null;
    }

    // As GitHub makes them: everything inside one "repo-sha/" folder, and the commit id in the archive comment.
    private byte[] GitHubZip(string repo, string sha)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.Comment = sha;
            foreach ((string path, string text) in _commits[sha])
            {
                using Stream entry = zip.CreateEntry($"{repo}-{sha[..7]}/{path}").Open();
                entry.Write(Encoding.UTF8.GetBytes(text));
            }
        }
        return stream.ToArray();
    }

    private static byte[] NuPkg(string id, string version, List<(string Id, string Range)> dependencies)
    {
        string group = string.Concat(dependencies.Select(d => $"""<dependency id="{d.Id}" version="{d.Range}" />"""));
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, $"{id}.nuspec", $"""
                <?xml version="1.0" encoding="utf-8"?>
                <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
                  <metadata>
                    <id>{id}</id><version>{version}</version><authors>Fake</authors><description>A fake package</description>
                    <dependencies><group targetFramework="net8.0">{group}</group></dependencies>
                  </metadata>
                </package>
                """);
            Add(zip, $"lib/net8.0/{id}.dll", "net8 assembly");
            Add(zip, $"lib/netstandard2.0/{id}.netstandard.dll", "netstandard assembly");
        }
        return stream.ToArray();
    }

    private static void Add(ZipArchive zip, string path, string text)
    {
        using Stream entry = zip.CreateEntry(path).Open();
        entry.Write(Encoding.UTF8.GetBytes(text));
    }

    private static HttpResponseMessage Text(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value)) };
}
