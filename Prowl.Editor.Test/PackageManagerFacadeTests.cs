// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

[Collection("Packages")]
public class PackageManagerFacadeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "prowl-pm-" + Guid.NewGuid().ToString("N"));
    private readonly FakePackageSource _source = new();
    private readonly TestPackageHost _host = new();
    private readonly PackageManager _manager;
    private readonly PackageLayout _layout;

    public PackageManagerFacadeTests()
    {
        PackageSources.Register(_source);
        _layout = new PackageLayout(Path.Combine(_root, "Packages"), Path.Combine(_root, "Assets"), Path.Combine(_root, "Library"));
        Directory.CreateDirectory(_layout.AssetsFolder);
        _manager = new PackageManager(_layout, _host, new PackageCache(Path.Combine(_root, "cache")));
        _manager.Start();
        Publish("com.a.lib", "2.0.0");
        Publish("com.a.app", "1.0.0", "\"com.a.lib\":{\"source\":\"fake:com.a.lib\",\"version\":\"2.0.0\"}");
    }

    public void Dispose()
    {
        _manager.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private void Publish(string name, string version, string deps = "")
        => _source.Publish(name, version, new()
        {
            ["package.json"] = $"{{\"name\":\"{name}\",\"version\":\"{version}\",\"dependencies\":{{{deps}}}}}",
            ["Runtime/Code.cs"] = "class Code {}",
        });

    private PackageOperation Run(PackageOperation op)
    {
        op.Completion.GetAwaiter().GetResult();
        Assert.True(op.State == PackageOperationState.Succeeded, $"{op.Title}: {op.State} {op.Error}");
        return op;
    }

    private string CodeFile(string name) => Path.Combine(_layout.FolderOf(name), "Runtime", "Code.cs");

    [Fact]
    public void AddInstallsDependenciesAndRemoveTakesThemAway()
    {
        PackageOperation add = Run(_manager.Add("fake:com.a.app", "1.0.0"));
        Assert.Equal("com.a.app", add.InstalledName);
        Assert.Equal(FolderState.Ok, _manager.Find("com.a.app")!.State);
        Assert.Equal(["com.a.app"], _manager.Find("com.a.lib")!.AddedFor);
        Assert.Contains(add.Notes, n => n.Contains("com.a.lib"));

        Run(_manager.Remove("com.a.app"));
        Assert.Empty(_manager.Packages);
        Assert.False(Directory.Exists(_layout.FolderOf("com.a.lib")));
    }

    [Fact]
    public void RestoreAfterAPulledVersionBumpInstallsTheNewVersionWithoutAsking()
    {
        _source.Publish("com.a.lib", "3.0.0", new()
        {
            ["package.json"] = "{\"name\":\"com.a.lib\",\"version\":\"3.0.0\"}",
            ["Runtime/Code.cs"] = "class Code { int three; }",
        });
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        string old = Path.Combine(_root, "old-lib");
        PackageFiles.CopyDirectory(_layout.FolderOf("com.a.lib"), old, includeMeta: true, CancellationToken.None);
        Run(_manager.ChangeVersion("com.a.lib", "3.0.0"));
        PackageFiles.DeleteDirectory(_layout.FolderOf("com.a.lib"));
        Directory.Move(old, _layout.FolderOf("com.a.lib"));
        _manager.Reload();

        Run(_manager.RestoreMissing());

        Assert.Equal("class Code { int three; }", File.ReadAllText(CodeFile("com.a.lib")));
        Assert.False(Directory.Exists(_layout.BackupFolder) && Directory.EnumerateDirectories(_layout.BackupFolder).Any());
    }

    [Fact]
    public void RestoreAcceptsAnArchiveWithOtherBytesButTheSameFiles()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        Directory.Delete(_layout.FolderOf("com.a.lib"), true);
        Directory.Delete(Path.Combine(_root, "cache"), true);
        _source.ArchiveComment = "fetched another way";
        _manager.Reload();

        Run(_manager.RestoreMissing());

        Assert.Equal(FolderState.Ok, _manager.Find("com.a.lib")!.State);
    }

    [Fact]
    public async Task RestoreRefusesAnArchiveWhoseFilesChanged()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        Directory.Delete(_layout.FolderOf("com.a.lib"), true);
        Directory.Delete(Path.Combine(_root, "cache"), true);
        _source.Publish("com.a.lib", "2.0.0", new()
        {
            ["package.json"] = "{\"name\":\"com.a.lib\",\"version\":\"2.0.0\"}",
            ["Runtime/Code.cs"] = "class Code { int changed; }",
        });
        _manager.Reload();

        PackageOperation op = _manager.RestoreMissing();
        await op.Completion;

        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Contains("changed upstream", op.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADependencyNamedLikeALocalPackageIsRefused(bool localCopy)
    {
        if (localCopy)
        {
            Run(_manager.Add("fake:com.a.lib", "2.0.0"));
            Run(_manager.MakeLocalCopy("com.a.lib"));
        }
        else Run(_manager.CreateLocal(new NewPackageOptions("com.a.lib", "Mine", WithAssemblies: false)));
        File.WriteAllText(Path.Combine(_layout.FolderOf("com.a.lib"), "Mine.cs"), "// mine");

        PackageOperation op = _manager.Add("fake:com.a.app", "1.0.0");
        await op.Completion;

        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Contains("com.a.lib", op.Error);
        Assert.Equal("// mine", File.ReadAllText(Path.Combine(_layout.FolderOf("com.a.lib"), "Mine.cs")));
    }

    [Fact]
    public void ARestoreQueuedBehindARemoveDoesNotBringThePackageBack()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        Directory.Delete(_layout.FolderOf("com.a.lib"), true);
        _manager.Reload();

        PackageOperation remove = _manager.Remove("com.a.lib");
        PackageOperation restore = _manager.RestoreMissing();
        Run(remove);
        Run(restore);
        _manager.Reload();

        Assert.Null(_manager.Find("com.a.lib"));
        Assert.False(Directory.Exists(_layout.FolderOf("com.a.lib")));
    }

    [Fact]
    public async Task RemovingAPackageWithAFileInUseLeavesItWhole()
    {
        if (!OperatingSystem.IsWindows()) return;
        Run(_manager.Add("fake:com.a.app", "1.0.0"));
        string held = Path.Combine(_layout.FolderOf("com.a.lib"), "package.json");

        PackageOperation op;
        using (File.Open(held, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            op = _manager.Remove("com.a.app");
            await op.Completion;
        }

        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.True(File.Exists(CodeFile("com.a.app")));
        Assert.True(File.Exists(CodeFile("com.a.lib")));
        Assert.True(PackageLock.Load(_layout.LockPath).Packages.ContainsKey("com.a.app"));
    }

    [Fact]
    public void AnAutomaticRestoreSkipsAPackageWithUnsavedEdits()
    {
        _source.Publish("com.a.lib", "3.0.0", new()
        {
            ["package.json"] = "{\"name\":\"com.a.lib\",\"version\":\"3.0.0\"}",
            ["Runtime/Code.cs"] = "class Code { int three; }",
        });
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        string old = Path.Combine(_root, "old-lib");
        PackageFiles.CopyDirectory(_layout.FolderOf("com.a.lib"), old, includeMeta: true, CancellationToken.None);
        Run(_manager.ChangeVersion("com.a.lib", "3.0.0"));
        PackageFiles.DeleteDirectory(_layout.FolderOf("com.a.lib"));
        Directory.Move(old, _layout.FolderOf("com.a.lib"));
        _manager.Reload();
        _host.UnsavedFolder = _layout.FolderOf("com.a.lib");

        Run(_manager.RestoreMissing(origin: OperationOrigin.OnOpen));

        Assert.Equal("class Code {}", File.ReadAllText(CodeFile("com.a.lib")));
    }

    [Fact]
    public async Task DiscardingChangesClearsTheModifiedStateAtOnce()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        File.WriteAllText(CodeFile("com.a.lib"), "class Code { int mine; }");
        await _manager.CheckAsync(TestContext.Current.CancellationToken);
        Assert.Equal(FolderState.Modified, _manager.Find("com.a.lib")!.State);

        Run(_manager.DiscardChanges("com.a.lib"));

        Assert.Equal(FolderState.Ok, _manager.Find("com.a.lib")!.State);
    }

    [Fact]
    public void PackagesKeptAsInstalledLeaveNoStagingBehind()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        Run(_manager.Add("fake:com.a.app", "1.0.0"));

        Assert.False(Directory.Exists(_layout.StagingFolder) && Directory.EnumerateDirectories(_layout.StagingFolder).Any());
    }

    [Fact]
    public void StartingWhileAnotherEditorInstallsLeavesItsStagingAlone()
    {
        string theirs = Path.Combine(_layout.StagingFolder, "theirs");
        Directory.CreateDirectory(theirs);
        using (PackageOperationLock.TryAcquire(_layout.OperationLockPath))
        using (var other = new PackageManager(_layout, new TestPackageHost(), new PackageCache(Path.Combine(_root, "cache"))))
            other.Start();

        Assert.True(Directory.Exists(theirs));
    }

    private void PublishLib3() => _source.Publish("com.a.lib", "3.0.0", new()
    {
        ["package.json"] = "{\"name\":\"com.a.lib\",\"version\":\"3.0.0\"}",
        ["Runtime/Code.cs"] = "class Code { int three; }",
    });

    [Fact]
    public async Task AManifestThatCannotBeSavedPutsTheOldPackageAndLockBack()
    {
        PublishLib3();
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        string lockText = File.ReadAllText(_layout.LockPath);
        // A folder where the save's temporary file goes fails it on every OS; read only would not on Linux.
        Directory.CreateDirectory(_layout.ManifestPath + ".tmp");
        PackageOperation op;
        try
        {
            op = _manager.ChangeVersion("com.a.lib", "3.0.0");
            await op.Completion;
        }
        finally { Directory.Delete(_layout.ManifestPath + ".tmp"); }

        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Equal(lockText, File.ReadAllText(_layout.LockPath));
        Assert.Equal("class Code {}", File.ReadAllText(CodeFile("com.a.lib")));
        Assert.False(Directory.Exists(Path.Combine(_layout.PackagesFolder, ".com.a.lib.old")));
    }

    [Fact]
    public void ALeftoverOldFolderIsBackedUpNotDeleted()
    {
        PublishLib3();
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        string old = Path.Combine(_layout.PackagesFolder, ".com.a.lib.old");
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "Mine.cs"), "// mine");

        Run(_manager.ChangeVersion("com.a.lib", "3.0.0"));

        Assert.Contains(Directory.EnumerateFiles(_layout.BackupFolder, "Mine.cs", SearchOption.AllDirectories), f => File.ReadAllText(f) == "// mine");
    }

    [Fact]
    public void StartingBacksUpOldFoldersLeftByACrash()
    {
        string old = Path.Combine(_layout.PackagesFolder, ".com.a.lib.old");
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "Mine.cs"), "// mine");

        using (var other = new PackageManager(_layout, new TestPackageHost(), new PackageCache(Path.Combine(_root, "cache"))))
            other.Start();

        Assert.False(Directory.Exists(old));
        Assert.Contains(Directory.EnumerateFiles(_layout.BackupFolder, "Mine.cs", SearchOption.AllDirectories), f => File.ReadAllText(f) == "// mine");
    }

    [Fact]
    public void RestoringAPackageThatRaisesAMissingDependencyKeepsTheRaise()
    {
        _source.CombinesToHighest = true;
        PublishLib3();
        Publish("com.a.app", "2.0.0", Dep("com.a.lib", "3.0.0"));
        Run(_manager.Add("fake:com.a.app", "1.0.0"));
        var manifest = ProjectManifest.Load(_layout.ManifestPath);
        manifest.Dependencies["com.a.app"] = manifest.Dependencies["com.a.app"] with { Version = "2.0.0" };
        manifest.Save(_layout.ManifestPath);
        Directory.Delete(_layout.FolderOf("com.a.lib"), true);
        _manager.Reload();

        Run(_manager.RestoreMissing());

        PackageLockEntry lib = PackageLock.Load(_layout.LockPath).Packages["com.a.lib"];
        Assert.Equal("3.0.0", lib.Version);
        Assert.Equal(["com.a.app"], lib.AddedFor);
    }

    [Fact]
    public async Task ChangingAVersionAnInstalledPackagePinsIsRefused()
    {
        PublishLib3();
        Run(_manager.Add("fake:com.a.app", "1.0.0"));

        PackageOperation op = _manager.ChangeVersion("com.a.lib", "3.0.0");
        await op.Completion;

        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Contains("com.a.app", op.Error);
    }

    [Fact]
    public void AddingAPackageBringsBackItsMissingDependency()
    {
        Publish("com.a.other", "1.0.0", Dep("com.a.lib", "2.0.0"));
        Run(_manager.Add("fake:com.a.app", "1.0.0"));
        Directory.Delete(_layout.FolderOf("com.a.lib"), true);
        _manager.Reload();

        Run(_manager.Add("fake:com.a.other", "1.0.0"));

        Assert.True(File.Exists(CodeFile("com.a.lib")));
        Assert.Equal(["com.a.app", "com.a.other"], PackageLock.Load(_layout.LockPath).Packages["com.a.lib"].AddedFor!.Order());
    }

    [Fact]
    public void AnUnlistedCopyOfTheSameDependencyIsReplaced()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        var lockFile = PackageLock.Load(_layout.LockPath);
        lockFile.Packages.Remove("com.a.lib");
        lockFile.Save(_layout.LockPath);
        var manifest = ProjectManifest.Load(_layout.ManifestPath);
        manifest.Dependencies.Remove("com.a.lib");
        manifest.Save(_layout.ManifestPath);
        _manager.Reload();

        Run(_manager.Add("fake:com.a.app", "1.0.0"));

        Assert.Equal(["com.a.app"], PackageLock.Load(_layout.LockPath).Packages["com.a.lib"].AddedFor);
    }

    [Fact]
    public async Task ChangedFilesAfterAPulledBumpAreOnlyTheUsersOwn()
    {
        PublishLib3();
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        string old = Path.Combine(_root, "old-lib");
        PackageFiles.CopyDirectory(_layout.FolderOf("com.a.lib"), old, includeMeta: true, CancellationToken.None);
        Run(_manager.ChangeVersion("com.a.lib", "3.0.0"));
        PackageFiles.DeleteDirectory(_layout.FolderOf("com.a.lib"));
        Directory.Move(old, _layout.FolderOf("com.a.lib"));
        File.WriteAllText(Path.Combine(_layout.FolderOf("com.a.lib"), "Mine.cs"), "// mine");

        Assert.Equal(["Mine.cs"], await _manager.ChangedFilesAsync("com.a.lib", CancellationToken.None));
    }

    [Fact]
    public void AnOperationRefusedBeforeItStartsIsStillReported()
    {
        string empty = Path.Combine(_root, "not-a-package");
        Directory.CreateDirectory(empty);

        PackageOperation op = _manager.AddFromDisk(empty);

        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Contains(op, _host.Finished);
        Assert.Contains(op, _manager.Operations);
    }

    [Fact]
    public void ASwitchedOffSourceDoesNotStopInstallsFromAnother()
    {
        var lockFile = PackageLock.Load(_layout.LockPath);
        lockFile.Packages["com.other.lib"] = new PackageLockEntry { Spec = "nuget:other.lib", Resolved = "1.0.0", Version = "1.0.0" };
        lockFile.Save(_layout.LockPath);
        PackageSources.Providers.Set(PackageSources.Providers.Enabled.Except(["nuget"], StringComparer.OrdinalIgnoreCase));
        try { Run(_manager.Add("fake:com.a.app", "1.0.0")); }
        finally { PackageSources.Providers.Set([.. PackageSources.Providers.Enabled, "nuget"]); }

        Assert.True(File.Exists(CodeFile("com.a.app")));
    }

    [Fact]
    public void RemovingAPackageKeepsADependencyALocalPackageStillNeeds()
    {
        Run(_manager.Add("fake:com.a.app", "1.0.0"));
        Run(_manager.CreateLocal(new NewPackageOptions("com.me.mine", "Mine", WithAssemblies: false)));
        File.WriteAllText(Path.Combine(_layout.FolderOf("com.me.mine"), "package.json"),
            "{\"name\":\"com.me.mine\",\"version\":\"0.1.0\",\"dependencies\":{" + Dep("com.a.lib", "2.0.0") + "}}");
        _manager.Reload();

        Run(_manager.Remove("com.a.app"));

        Assert.True(File.Exists(CodeFile("com.a.lib")));
        Assert.Equal(["com.me.mine"], PackageLock.Load(_layout.LockPath).Packages["com.a.lib"].AddedFor);
    }

    [Fact]
    public void ARestoredDependencyKeepsThePackagesThatNeedIt()
    {
        Run(_manager.Add("fake:com.a.app", "1.0.0"));
        var lockFile = PackageLock.Load(_layout.LockPath);
        lockFile.Packages["com.a.lib"].AddedFor = null;
        lockFile.Save(_layout.LockPath);
        Directory.Delete(_layout.FolderOf("com.a.lib"), true);
        _manager.Reload();

        Run(_manager.RestoreMissing());

        Assert.Equal(["com.a.app"], PackageLock.Load(_layout.LockPath).Packages["com.a.lib"].AddedFor);
    }

    [Fact]
    public void AMissingDependencyIsRestoredAtAVersionEveryDependentAccepts()
    {
        _source.CombinesToHighest = true;
        PublishLib3();
        Publish("com.a.other", "1.0.0", Dep("com.a.lib", "3.0.0"));
        Run(_manager.Add("fake:com.a.app", "1.0.0"));
        Run(_manager.Add("fake:com.a.other", "1.0.0"));
        var lockFile = PackageLock.Load(_layout.LockPath);
        lockFile.Packages.Remove("com.a.lib");
        lockFile.Save(_layout.LockPath);
        Directory.Delete(_layout.FolderOf("com.a.lib"), true);
        _manager.Reload();

        Run(_manager.RestoreMissing());

        Assert.Equal("3.0.0", PackageLock.Load(_layout.LockPath).Packages["com.a.lib"].Version);
    }

    [Fact]
    public void ALockEntryTheManifestLostIsNotPromotedToDirect()
    {
        _source.CombinesToHighest = true;
        Publish("com.a.lib", "1.0.0");
        Publish("com.a.old", "1.0.0", Dep("com.a.lib", "1.0.0"));
        Run(_manager.Add("fake:com.a.lib", "1.0.0"));
        var manifest = ProjectManifest.Load(_layout.ManifestPath);
        manifest.Dependencies.Remove("com.a.lib");
        manifest.Save(_layout.ManifestPath);
        _manager.Reload();

        Run(_manager.Add("fake:com.a.app", "1.0.0"));

        Assert.False(ProjectManifest.Load(_layout.ManifestPath).Dependencies.ContainsKey("com.a.lib"));
        Assert.Equal(["com.a.app"], PackageLock.Load(_layout.LockPath).Packages["com.a.lib"].AddedFor);
    }

    [Fact]
    public void ChangingAVersionKeepsTheManifestEntrysRange()
    {
        PublishLib3();
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        var manifest = ProjectManifest.Load(_layout.ManifestPath);
        manifest.Dependencies["com.a.lib"] = manifest.Dependencies["com.a.lib"] with { Range = "2.0.0|3.0.0" };
        manifest.Save(_layout.ManifestPath);

        Run(_manager.ChangeVersion("com.a.lib", "3.0.0"));

        PackageDependency listed = ProjectManifest.Load(_layout.ManifestPath).Dependencies["com.a.lib"];
        Assert.Equal("3.0.0", listed.Version);
        Assert.Equal("2.0.0|3.0.0", listed.Range);
    }

    [Fact]
    public void AVersionThatNoLongerNeedsADependencyTakesItAway()
    {
        Publish("com.a.app", "2.0.0");
        Run(_manager.Add("fake:com.a.app", "1.0.0"));

        Run(_manager.ChangeVersion("com.a.app", "2.0.0"));

        Assert.False(PackageLock.Load(_layout.LockPath).Packages.ContainsKey("com.a.lib"));
        Assert.False(Directory.Exists(_layout.FolderOf("com.a.lib")));
    }

    [Fact]
    public void MissingPackageRestoresFromTheCacheWithoutTheNetwork()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        Directory.Delete(_layout.FolderOf("com.a.lib"), true);
        _manager.Reload();
        Assert.Equal(FolderState.Missing, _manager.Find("com.a.lib")!.State);

        _source.Offline = true;
        Run(_manager.RestoreMissing());
        Assert.Equal(FolderState.Ok, _manager.Find("com.a.lib")!.State);
    }

    [Fact]
    public async Task EditedFileShowsAsModifiedAndDiscardPutsItBackWithABackup()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        File.WriteAllText(CodeFile("com.a.lib"), "edited");
        await _manager.CheckAsync(TestContext.Current.CancellationToken);
        Assert.Equal(FolderState.Modified, _manager.Find("com.a.lib")!.State);

        PackageOperation op = Run(_manager.DiscardChanges("com.a.lib"));
        Assert.Equal("class Code {}", File.ReadAllText(CodeFile("com.a.lib")));
        Assert.Contains(op.Notes, n => n.Contains("Kept the old files"));
    }

    [Fact]
    public void ManifestPinChangedByHandNeedsRestore()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        Publish("com.a.lib", "2.1.0");
        var manifest = ProjectManifest.Load(_layout.ManifestPath);
        manifest.Dependencies["com.a.lib"] = new PackageDependency("fake:com.a.lib", "2.1.0");
        manifest.Save(_layout.ManifestPath);
        _manager.Reload();
        Assert.Equal(FolderState.NeedsRestore, _manager.Find("com.a.lib")!.State);

        Run(_manager.RestoreMissing());
        Assert.Equal("2.1.0", _manager.Find("com.a.lib")!.Version);
    }

    [Fact]
    public void UnlistedAndLocalFoldersAreTold()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        var manifest = ProjectManifest.Load(_layout.ManifestPath);
        manifest.Dependencies.Remove("com.a.lib");
        manifest.Save(_layout.ManifestPath);
        Run(_manager.CreateLocal(new NewPackageOptions("com.me.mine", "Mine", WithAssemblies: false)));
        _manager.Reload();

        Assert.Equal(FolderState.Unlisted, _manager.Find("com.a.lib")!.State);
        Assert.Equal(FolderState.Local, _manager.Find("com.me.mine")!.State);
    }

    [Fact]
    public void CreatingALocalPackageDropsAStaleEditableEntry()
    {
        var manifest = ProjectManifest.Load(_layout.ManifestPath);
        manifest.Editable.Add("com.me.mine");
        manifest.Save(_layout.ManifestPath);

        Run(_manager.CreateLocal(new NewPackageOptions("com.me.mine", "Mine", WithAssemblies: false)));

        Assert.DoesNotContain("com.me.mine", ProjectManifest.Load(_layout.ManifestPath).Editable);
    }

    [Fact]
    public void MakeLocalCopyThenRevertGoesBackToTheSource()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        Run(_manager.MakeLocalCopy("com.a.lib"));
        InstalledPackage local = _manager.Find("com.a.lib")!;
        Assert.Equal(FolderState.Local, local.State);
        Assert.True(PackageManager.CanRevert(local));

        File.WriteAllText(CodeFile("com.a.lib"), "mine");
        Run(_manager.RevertToOrigin("com.a.lib"));
        Assert.Equal(FolderState.Ok, _manager.Find("com.a.lib")!.State);
        Assert.Equal("class Code {}", File.ReadAllText(CodeFile("com.a.lib")));
    }

    [Fact]
    public void UpgradedSharedDependencyKeepsEveryDependent()
    {
        _source.CombinesToHighest = true;
        Publish("com.a.lib", "1.0.0");
        Publish("com.a.old", "1.0.0", "\"com.a.lib\":{\"source\":\"fake:com.a.lib\",\"version\":\"1.0.0\"}");
        Run(_manager.Add("fake:com.a.old", "1.0.0"));
        Run(_manager.Add("fake:com.a.app", "1.0.0"));

        Assert.Equal(["com.a.app", "com.a.old"], _manager.Find("com.a.lib")!.AddedFor.Order());
        Run(_manager.Remove("com.a.app"));
        Assert.True(Directory.Exists(_layout.FolderOf("com.a.lib")));
        Assert.Equal(["com.a.old"], _manager.Find("com.a.lib")!.AddedFor);
    }

    private static string Dep(string name, string version) => $"\"{name}\":{{\"source\":\"fake:{name}\",\"version\":\"{version}\"}}";

    [Fact]
    public void ARepinnedDependencyDropsWhatItsOlderVersionNeeded()
    {
        _source.CombinesToHighest = true;
        Publish("com.a.y", "1.0.0");
        Publish("com.a.x", "1.0.0", Dep("com.a.y", "1.0.0"));
        Publish("com.a.x", "2.0.0");
        Publish("com.a.z", "1.0.0", Dep("com.a.x", "2.0.0"));
        Publish("com.a.top", "1.0.0", Dep("com.a.x", "1.0.0") + "," + Dep("com.a.z", "1.0.0"));

        Run(_manager.Add("fake:com.a.top", "1.0.0"));

        Assert.Equal("2.0.0", _manager.Find("com.a.x")!.Version);
        Assert.Null(_manager.Find("com.a.y"));
    }

    [Fact]
    public void ANewerInstalledVersionWinsWithoutItsOlderDependencies()
    {
        _source.CombinesToHighest = true;
        Publish("com.a.y", "1.0.0");
        Publish("com.a.x", "1.0.0", Dep("com.a.y", "1.0.0"));
        Publish("com.a.x", "2.0.0");
        Publish("com.a.z", "1.0.0", Dep("com.a.x", "2.0.0"));
        Publish("com.a.top", "1.0.0", Dep("com.a.x", "1.0.0"));
        Run(_manager.Add("fake:com.a.z", "1.0.0"));

        Run(_manager.Add("fake:com.a.top", "1.0.0"));

        Assert.Equal("2.0.0", _manager.Find("com.a.x")!.Version);
        Assert.Null(_manager.Find("com.a.y"));
    }

    [Fact]
    public void DirectPackageUpgradedByADependentStaysDirectAndInLine()
    {
        _source.CombinesToHighest = true;
        Publish("com.a.lib", "1.0.0");
        Run(_manager.Add("fake:com.a.lib", "1.0.0"));
        Run(_manager.Add("fake:com.a.app", "1.0.0"));

        InstalledPackage lib = _manager.Find("com.a.lib")!;
        Assert.Equal(FolderState.Ok, lib.State);
        Assert.Equal("2.0.0", lib.Version);
        Assert.Empty(lib.AddedFor);
        Assert.Equal("2.0.0", ProjectManifest.Load(_layout.ManifestPath).Dependencies["com.a.lib"].Version);
    }

    [Fact]
    public async Task AddFromDiskRefusesANameThatIsNotAPackageName()
    {
        string source = Path.Combine(_root, "incoming");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "package.json"), "{\"name\":\"../Escaped\",\"version\":\"1.0.0\"}");

        PackageOperation op = _manager.AddFromDisk(source);
        await op.Completion;

        Assert.NotEqual(PackageOperationState.Succeeded, op.State);
        Assert.False(Directory.Exists(Path.Combine(_root, "Escaped")));
    }

    [Fact]
    public void AddFromDiskOfAnInstalledCopyIsALocalPackage()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        string source = Path.Combine(_root, "incoming");
        PackageFiles.CopyDirectory(_layout.FolderOf("com.a.lib"), source, cancel: TestContext.Current.CancellationToken);
        Run(_manager.Remove("com.a.lib"));

        Run(_manager.AddFromDisk(source));

        InstalledPackage local = _manager.Find("com.a.lib")!;
        Assert.Equal(PackageSource.Local, local.Source);
        Assert.Equal(FolderState.Local, local.State);
        Assert.False(File.Exists(Path.Combine(_layout.FolderOf("com.a.lib"), ".gitignore")));
    }

    [Fact]
    public void RemovingAnInvalidNameLeavesFoldersOutsidePackagesAlone()
    {
        File.WriteAllText(Path.Combine(_layout.AssetsFolder, "keep.txt"), "mine");
        Directory.CreateDirectory(_layout.PackagesFolder);
        File.WriteAllText(_layout.ManifestPath, "{\"dependencies\":{\"../Assets\":{\"source\":\"fake:com.a.lib\",\"version\":\"2.0.0\"}}}");
        _manager.Reload();

        Run(_manager.Remove("../Assets"));

        Assert.True(File.Exists(Path.Combine(_layout.AssetsFolder, "keep.txt")));
        Assert.Empty(ProjectManifest.Load(_layout.ManifestPath).Dependencies);
    }

    [Fact]
    public async Task UpdateCheckIsReportedWhileItRuns()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        _source.ListGate = new TaskCompletionSource();

        Task check = _manager.CheckForUpdatesAsync(cancel: TestContext.Current.CancellationToken);
        Assert.True(_manager.IsCheckingForUpdates);

        _source.ListGate.SetResult();
        await check;
        Assert.False(_manager.IsCheckingForUpdates);
    }

    [Fact]
    public async Task UpdateBlockedByAFileInUseLeavesTheOldVersionWhole()
    {
        if (!OperatingSystem.IsWindows()) return;
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        Publish("com.a.lib", "2.1.0");
        string packageJson = Path.Combine(_layout.FolderOf("com.a.lib"), "package.json");

        using (new FileStream(CodeFile("com.a.lib"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            PackageOperation op = _manager.ChangeVersion("com.a.lib", "2.1.0");
            await op.Completion;
            Assert.Equal(PackageOperationState.Failed, op.State);
        }

        Assert.True(File.Exists(packageJson));
        Assert.Contains("2.0.0", File.ReadAllText(packageJson));
        _manager.Reload();
        Assert.Equal(FolderState.Ok, _manager.Find("com.a.lib")!.State);

        Run(_manager.ChangeVersion("com.a.lib", "2.1.0"));
        Assert.Equal("2.1.0", _manager.Find("com.a.lib")!.Version);
    }

    [Fact]
    public async Task DependencyFromAnotherSourceDoesNotReplaceTheInstalledOne()
    {
        Run(_manager.Add("fake:com.a.app", "1.0.0"));
        _source.Publish("com.b.fork", "2.0.0", new()
        {
            ["package.json"] = "{\"name\":\"com.a.lib\",\"version\":\"2.0.0\"}",
            ["Runtime/Code.cs"] = "class Fork {}",
        });
        Publish("com.a.other", "1.0.0", "\"com.a.lib\":{\"source\":\"fake:com.b.fork\",\"version\":\"2.0.0\"}");

        PackageOperation op = _manager.Add("fake:com.a.other", "1.0.0");
        await op.Completion;

        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Equal("fake:com.a.lib", _manager.Find("com.a.lib")!.Spec);
        Assert.Equal("class Code {}", File.ReadAllText(CodeFile("com.a.lib")));
    }

    [Fact]
    public async Task KeptInstalledVersionMustBeInsideTheNewDependentsRange()
    {
        _source.CombinesToHighest = true;
        Publish("com.a.lib", "1.0.0");
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        Publish("com.a.old", "1.0.0", "\"com.a.lib\":{\"source\":\"fake:com.a.lib\",\"version\":\"1.0.0\",\"range\":\"1.0.0\"}");

        PackageOperation op = _manager.Add("fake:com.a.old", "1.0.0");
        await op.Completion;

        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Null(_manager.Find("com.a.old"));
    }

    [Fact]
    public void DisposeCancelsTheRunningOperation()
    {
        _source.ResolveGate = new TaskCompletionSource();
        PackageOperation op = _manager.Add("fake:com.a.lib", "2.0.0");
        SpinWait.SpinUntil(() => op.State == PackageOperationState.Running, TimeSpan.FromSeconds(10));

        var clock = System.Diagnostics.Stopwatch.StartNew();
        _manager.Dispose();

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"Dispose waited {clock.Elapsed}.");
        Assert.Equal(PackageOperationState.Cancelled, op.State);
    }

    [Fact]
    public void UnknownSourceIsAnInvalidEntryNamingIt()
    {
        Directory.CreateDirectory(_layout.PackagesFolder);
        File.WriteAllText(_layout.ManifestPath, "{\"dependencies\":{\"com.x.y\":{\"source\":\"svn:thing\",\"version\":\"1\"}}}");
        _manager.Reload();
        InstalledPackage p = _manager.Find("com.x.y")!;
        Assert.Equal(FolderState.Invalid, p.State);
        Assert.Contains("svn", p.Problem);
    }

    [Fact]
    public async Task AChangeWaitsForEveryBuildToLetGoThenGoesAhead()
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;
        PackageOperation add;
        using (PackageOperationLock.Share(_layout.HoldLockPath, cancel))
        {
            PackageOperationLock second = PackageOperationLock.Share(_layout.HoldLockPath, cancel);
            add = _manager.Add("fake:com.a.lib", "2.0.0");
            Assert.True(SpinWait.SpinUntil(() => add.Status.StartsWith("Waiting", StringComparison.Ordinal), TimeSpan.FromSeconds(30)));
            second.Dispose();
            await Task.Delay(300, cancel);
            Assert.False(add.IsDone);
            Assert.False(Directory.Exists(_layout.FolderOf("com.a.lib")));
        }
        await add.Completion;
        Assert.Equal(PackageOperationState.Succeeded, add.State);
        Assert.True(File.Exists(CodeFile("com.a.lib")));
    }

    [Fact]
    public async Task AChangeThatWaitsTooLongSaysWhyAndChangesNothing()
    {
        TimeSpan patience = PackageOperationLock.s_patience;
        PackageOperationLock.s_patience = TimeSpan.FromMilliseconds(200);
        try
        {
            using (PackageOperationLock.Share(_layout.HoldLockPath, TestContext.Current.CancellationToken))
            {
                PackageOperation add = _manager.Add("fake:com.a.lib", "2.0.0");
                await add.Completion;
                Assert.Equal(PackageOperationState.Failed, add.State);
                Assert.Contains("build or script compile", add.Error);
            }
            Assert.False(Directory.Exists(_layout.FolderOf("com.a.lib")));
        }
        finally { PackageOperationLock.s_patience = patience; }
    }

    [Fact]
    public void ALockedPackageFromAnUnknownSourceDoesNotBlockOtherInstalls()
    {
        Directory.CreateDirectory(_layout.PackagesFolder);
        File.WriteAllText(_layout.LockPath, """{"version":1,"packages":{"com.z.other":{"spec":"svn:thing","resolved":"r1"}}}""");
        _manager.Reload();

        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
    }

    [Fact]
    public void SwitchedOffSourceThrowsIsInvalidAndSkippedByRestore()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        Directory.Delete(_layout.FolderOf("com.a.lib"), true);
        PackageSources.Providers.Set(PackageSources.Providers.Enabled.Except(["fake"], StringComparer.OrdinalIgnoreCase));
        try
        {
            var ex = Assert.Throws<PackageException>(() => PackageSources.For("fake:x"));
            Assert.Contains("switched off", ex.Message);

            _manager.Reload();
            Assert.Equal(FolderState.Invalid, _manager.Find("com.a.lib")!.State);
            Run(_manager.RestoreMissing());
            Assert.False(Directory.Exists(_layout.FolderOf("com.a.lib")));
        }
        finally { PackageSources.Providers.Set([.. PackageSources.Providers.Enabled, "fake"]); }
    }

    [Theory]
    [InlineData("<<<<<<< HEAD\n{}\n=======\n{}\n>>>>>>> theirs\n")]
    [InlineData("""{"dependencies":{"com.a.lib":"fake:com.a.lib"}}""")]
    [InlineData("""{"dependencies":{"com.a.lib":{"source":"fake:com.a.lib"},"com.a.lib":{"source":"fake:com.a.lib"}}}""")]
    [InlineData("""{"dependencies":[{"source":"fake:com.a.lib"}]}""")]
    public async Task AnUnreadableManifestRefusesChanges(string manifest)
    {
        Directory.CreateDirectory(_layout.PackagesFolder);
        File.WriteAllText(_layout.ManifestPath, manifest);
        _manager.Reload();

        PackageOperation op = _manager.Add("fake:com.a.lib", "2.0.0");
        await op.Completion;

        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Equal(_layout.ManifestPath, _manager.LoadErrorFile);
        Assert.False(Directory.Exists(_layout.FolderOf("com.a.lib")));
    }

    [Fact]
    public async Task ChangedFilesSeesAnEditToANonUtf8TextFile()
    {
        PackageSources.Register(new FolderSource());
        string folder = Path.Combine(_root, "Latin");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "package.json"), """{"name":"com.a.latin","version":"1.0.0"}""");
        File.WriteAllBytes(Path.Combine(folder, "readme.txt"), "caf"u8.ToArray().Append((byte)0xE9).ToArray());
        Run(_manager.Add("folder:" + folder));
        File.WriteAllBytes(Path.Combine(_layout.FolderOf("com.a.latin"), "readme.txt"), "caf"u8.ToArray().Append((byte)0xE8).ToArray());

        IReadOnlyList<string> changed = await _manager.ChangedFilesAsync("com.a.latin", TestContext.Current.CancellationToken);

        Assert.Equal(["readme.txt"], changed);
    }

    // After a pulled bump, the version installed here can no longer be fetched as it was: its edits are still asked
    // about, and never compared with what the source serves now.
    [Fact]
    public async Task EditsToAVersionThatCanNoLongerBeFetchedAreAskedAboutAndBackedUp()
    {
        _source.Publish("com.a.lib", "3.0.0", new()
        {
            ["package.json"] = "{\"name\":\"com.a.lib\",\"version\":\"3.0.0\"}",
            ["Runtime/Code.cs"] = "class Code { int three; }",
        });
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        string old = Path.Combine(_root, "old-lib");
        PackageFiles.CopyDirectory(_layout.FolderOf("com.a.lib"), old, includeMeta: true, CancellationToken.None);
        Run(_manager.ChangeVersion("com.a.lib", "3.0.0"));
        PackageFiles.DeleteDirectory(_layout.FolderOf("com.a.lib"));
        Directory.Move(old, _layout.FolderOf("com.a.lib"));
        File.WriteAllText(Path.Combine(_layout.FolderOf("com.a.lib"), "Mine.cs"), "class Mine {}");
        Directory.Delete(Path.Combine(_root, "cache"), true);
        Publish("com.a.lib", "2.0.0", "\"com.a.other\":{\"source\":\"fake:com.a.other\",\"version\":\"1.0.0\"}");
        _manager.Reload();

        using (_manager.ForProject())
            await Assert.ThrowsAsync<PackageVerificationException>(() => _manager.ChangedFilesAsync("com.a.lib", TestContext.Current.CancellationToken));
        _host.Choice = ChangedFilesChoice.Discard;
        Run(_manager.RestoreMissing());

        Assert.Equal("class Code { int three; }", File.ReadAllText(CodeFile("com.a.lib")));
        Assert.Contains(Directory.EnumerateFiles(_layout.BackupFolder, "Mine.cs", SearchOption.AllDirectories), _ => true);
    }

    [Fact]
    public void AddFromDiskLeavesOutAProjectKeptInsideThePackage()
    {
        string repo = _root + "-repo";
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(repo).FullName, "package.json"), """{"name":"com.a.repo","version":"1.0.0"}""");
        string project = Path.Combine(repo, "Samples", "Project");
        var layout = new PackageLayout(Path.Combine(project, "Packages"), Path.Combine(project, "Assets"), Path.Combine(project, "Library"));
        Directory.CreateDirectory(layout.AssetsFolder);
        try
        {
            using var manager = new PackageManager(layout, _host, new PackageCache(Path.Combine(repo, "cache")));
            manager.Start();

            Run(manager.AddFromDisk(repo));

            Assert.True(File.Exists(Path.Combine(layout.FolderOf("com.a.repo"), "package.json")));
            Assert.False(Directory.Exists(Path.Combine(layout.FolderOf("com.a.repo"), "Samples", "Project")));
        }
        finally { PackageFiles.DeleteDirectory(repo); }
    }

    [Fact]
    public void ANeededPackageIsNotRemovedAndTheTopOfItsChainIsNamed()
    {
        Publish("com.a.top", "1.0.0", "\"com.a.app\":{\"source\":\"fake:com.a.app\",\"version\":\"1.0.0\"}");
        Run(_manager.Add("fake:com.a.top", "1.0.0"));

        PackageOperation op = _manager.Remove("com.a.lib");

        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Contains("com.a.app", op.Error);
        Assert.Equal(["com.a.top"], _manager.TopLevelDependentsOf("com.a.lib").Select(p => p.Name));
        Assert.True(File.Exists(CodeFile("com.a.lib")));
    }

    [Fact]
    public void ADependencyGoneFromTheLockAndTheDiskIsRestoredForItsDependent()
    {
        Run(_manager.Add("fake:com.a.app", "1.0.0"));
        PackageFiles.DeleteDirectory(_layout.FolderOf("com.a.lib"));
        PackageLock lockFile = PackageLock.Load(_layout.LockPath);
        lockFile.Packages.Remove("com.a.lib");
        lockFile.Save(_layout.LockPath);
        _manager.Reload();
        Assert.Equal(FolderState.Missing, _manager.Find("com.a.lib")!.State);

        Run(_manager.RestoreMissing());

        Assert.Equal(FolderState.Ok, _manager.Find("com.a.lib")!.State);
        Assert.Equal(["com.a.app"], PackageLock.Load(_layout.LockPath).Packages["com.a.lib"].AddedFor!);
    }

    [Fact]
    public void ALockWithNullFieldsStillLoads()
    {
        Directory.CreateDirectory(_layout.PackagesFolder);
        File.WriteAllText(_layout.LockPath, "{\"version\":1,\"packages\":{\"com.a.lib\":{\"spec\":null,\"resolved\":null,\"addedFor\":[null,\"com.a.app\"]}}}");

        _manager.Reload();

        Assert.Null(_manager.LoadError);
        Assert.Equal(["com.a.app"], PackageLock.Load(_layout.LockPath).Packages["com.a.lib"].AddedFor!);
    }

    [Fact]
    public void ADependencyListedInOtherCaseInstallsUnderItsOwnName()
    {
        Publish("com.a.loud", "1.0.0", "\"COM.A.LIB\":{\"source\":\"fake:com.a.lib\",\"version\":\"2.0.0\"}");

        Run(_manager.Add("fake:com.a.loud", "1.0.0"));

        Assert.True(File.Exists(CodeFile("com.a.lib")));
        Assert.Equal(FolderState.Ok, _manager.Find("com.a.lib")!.State);
        Assert.Equal("com.a.lib", PackageLock.Load(_layout.LockPath).Packages.Keys.Single(k => k != "com.a.loud"));
    }

    [Fact]
    public async Task AMissingPackageCannotBeMadeALocalCopy()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        PackageFiles.DeleteDirectory(_layout.FolderOf("com.a.lib"));
        _manager.Reload();

        PackageOperation op = _manager.MakeLocalCopy("com.a.lib");
        await op.Completion;

        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Equal(FolderState.Missing, _manager.Find("com.a.lib")!.State);
    }

    [Fact]
    public void ALocalPackagesDependencyIsRestoredAndGoesWithIt()
    {
        string local = _layout.FolderOf("com.a.mine");
        Directory.CreateDirectory(local);
        File.WriteAllText(Path.Combine(local, "package.json"), "{\"name\":\"com.a.mine\",\"dependencies\":{\"com.a.lib\":{\"source\":\"fake:com.a.lib\",\"version\":\"2.0.0\"}}}");
        _manager.Reload();
        Assert.Equal(FolderState.Missing, _manager.Find("com.a.lib")!.State);

        Run(_manager.RestoreMissing());
        Assert.Equal(FolderState.Ok, _manager.Find("com.a.lib")!.State);

        Run(_manager.Remove("com.a.mine"));
        Assert.Null(_manager.Find("com.a.lib"));
    }

    [Fact]
    public void DependenciesThatOnlyNeedEachOtherAreUnlisted()
    {
        Directory.CreateDirectory(_layout.PackagesFolder);
        File.WriteAllText(_layout.LockPath, """
            {"version":1,"packages":{
              "com.x.a":{"spec":"fake:com.x.a","resolved":"a@1","addedFor":["com.x.b"]},
              "com.x.b":{"spec":"fake:com.x.b","resolved":"b@1","addedFor":["com.x.a"]}}}
            """);

        _manager.Reload();

        Assert.All(_manager.Packages, p => Assert.Equal(FolderState.Unlisted, p.State));
        Assert.Null(_manager.RestoreOnOpen());
    }

    // What a commit cut short by a crash leaves: its journal, the old folder set aside, and a new one moved in.
    private void Crash(bool committed)
    {
        var installer = new PackageInstaller(_layout, new PackageCache(Path.Combine(_root, "cache")), _ => ("DefaultImporter", 1));
        var journal = new PackageInstaller.Journal { Aside = [new("com.a.lib", Keep: true)], Placed = ["com.a.lib"], Files = { ["packages-lock.json"] = File.ReadAllText(_layout.LockPath) } };
        installer.Begin(journal, []);
        installer.MoveAside("com.a.lib");
        Directory.CreateDirectory(_layout.FolderOf("com.a.lib"));
        File.WriteAllText(Path.Combine(_layout.FolderOf("com.a.lib"), "New.cs"), "class New {}");
        File.WriteAllText(_layout.LockPath, "{}");
        if (committed) installer.MarkCommitted(journal);

    }

    [Fact]
    public void StartingUndoesACommitACrashCutShort()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        string lockText = File.ReadAllText(_layout.LockPath);
        Crash(committed: false);

        using var other = new PackageManager(_layout, new TestPackageHost(), new PackageCache(Path.Combine(_root, "cache")));
        other.Start();

        Assert.Equal(lockText, File.ReadAllText(_layout.LockPath));
        Assert.Equal(FolderState.Ok, other.Find("com.a.lib")!.State);
        Assert.False(File.Exists(_layout.JournalPath));
    }

    [Fact]
    public async Task AJournalThatCannotBeUndoneYetStopsChangesUntilItIs()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        string lockText = File.ReadAllText(_layout.LockPath);
        Crash(committed: false);
        Directory.CreateDirectory(_layout.LockPath + ".tmp");
        PackageOperation op;
        try
        {
            op = _manager.Remove("com.a.lib");
            await op.Completion;
        }
        finally { Directory.Delete(_layout.LockPath + ".tmp"); }
        Assert.Equal(PackageOperationState.Failed, op.State);

        using var other = new PackageManager(_layout, new TestPackageHost(), new PackageCache(Path.Combine(_root, "cache")));
        other.Start();

        Assert.Equal(lockText, File.ReadAllText(_layout.LockPath));
        Assert.Equal(FolderState.Ok, other.Find("com.a.lib")!.State);
    }

    [Fact]
    public void StartingFinishesACommitACrashCutShortOnceItsFilesWereWritten()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        File.WriteAllText(CodeFile("com.a.lib"), "class Edited {}");
        Crash(committed: true);

        using var other = new PackageManager(_layout, new TestPackageHost(), new PackageCache(Path.Combine(_root, "cache")));
        other.Start();

        Assert.Equal("{}", File.ReadAllText(_layout.LockPath));
        Assert.True(File.Exists(Path.Combine(_layout.FolderOf("com.a.lib"), "New.cs")));
        Assert.Contains(Directory.EnumerateFiles(_layout.BackupFolder, "Code.cs", SearchOption.AllDirectories), f => File.ReadAllText(f) == "class Edited {}");
        Assert.Empty(Directory.EnumerateDirectories(_layout.PackagesFolder, ".*"));
        Assert.False(File.Exists(_layout.JournalPath));
    }

    [Fact]
    public void AnInstalledPackageStaysUsableWithItsSourceSwitchedOff()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        PackageSources.Providers.Set(PackageSources.Providers.Enabled.Except(["fake"], StringComparer.OrdinalIgnoreCase));
        try
        {
            _manager.Reload();
            Assert.Equal(FolderState.Ok, _manager.Find("com.a.lib")!.State);
        }
        finally { PackageSources.Providers.Set([.. PackageSources.Providers.Enabled, "fake"]); }
    }

    [Fact]
    public async Task ARenamedFileCountsAsAChange()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        await _manager.CheckAsync(TestContext.Current.CancellationToken);

        File.Move(CodeFile("com.a.lib"), Path.Combine(_layout.FolderOf("com.a.lib"), "Runtime", "Renamed.cs"));
        await _manager.CheckAsync(TestContext.Current.CancellationToken);

        Assert.True(_manager.StatusOf("com.a.lib").Modified);
    }

    private static string Ranged(string name, string version) => $"\"{name}\":{{\"source\":\"fake:{name}\",\"version\":\"{version}\",\"range\":\"{version}\"}}";

    private void PublishDroppingChain() => PublishXWithDroppedY();

    private void PublishXWithDroppedY()
    {
        Publish("com.a.y", "1.0.0");
        Publish("com.a.x", "1.0.0", Dep("com.a.y", "1.0.0"));
        Publish("com.a.x", "2.0.0");
    }

    private ProjectManifest EditManifest(Action<ProjectManifest> edit)
    {
        var manifest = ProjectManifest.Load(_layout.ManifestPath);
        edit(manifest);
        manifest.Save(_layout.ManifestPath);
        _manager.Reload();
        return manifest;
    }

    [Fact]
    public async Task ACancelDuringTheImportStillDropsWhatTheNewVersionNoLongerNeeds()
    {
        PublishXWithDroppedY();
        Run(_manager.Add("fake:com.a.x", "1.0.0"));
        PackageOperation? op = null;
        _host.Reconciling = _ => op?.Cancel();
        _source.ResolveGate = new TaskCompletionSource();

        op = _manager.ChangeVersion("com.a.x", "2.0.0");
        _source.ResolveGate.SetResult();
        await op.Completion;

        Assert.Equal(PackageOperationState.Succeeded, op.State);
        Assert.False(PackageLock.Load(_layout.LockPath).Packages.ContainsKey("com.a.y"));
    }

    [Fact]
    public void AnExactPinnedDependencyMovesWithItsOnlyDependent()
    {
        PublishLib3();
        Publish("com.a.app", "2.0.0", Dep("com.a.lib", "3.0.0"));
        Run(_manager.Add("fake:com.a.app", "1.0.0"));

        Run(_manager.ChangeVersion("com.a.app", "2.0.0"));

        Assert.Equal("3.0.0", _manager.Find("com.a.lib")!.Version);
    }

    [Fact]
    public async Task ANewDependentDoesNotMoveAManifestPin()
    {
        PublishLib3();
        Publish("com.a.other", "1.0.0", Dep("com.a.lib", "3.0.0"));
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));

        PackageOperation op = _manager.Add("fake:com.a.other", "1.0.0");
        await op.Completion;

        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Equal("2.0.0", ProjectManifest.Load(_layout.ManifestPath).Dependencies["com.a.lib"].Version);
    }

    [Fact]
    public async Task AMissingDependentStillHoldsItsDependencysPin()
    {
        PublishLib3();
        Publish("com.a.other", "1.0.0", Dep("com.a.lib", "3.0.0"));
        Run(_manager.Add("fake:com.a.app", "1.0.0"));
        PackageFiles.DeleteDirectory(_layout.FolderOf("com.a.app"));
        _manager.Reload();

        PackageOperation op = _manager.Add("fake:com.a.other", "1.0.0");
        await op.Completion;

        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Equal("2.0.0", PackageLock.Load(_layout.LockPath).Packages["com.a.lib"].Version);
    }

    [Fact]
    public void ChangingAVersionIgnoresTheRangesOfPackagesTheChangeDrops()
    {
        _source.CombinesToHighest = true;
        Publish("com.a.d", "1.0.0");
        Publish("com.a.d", "2.0.0");
        Publish("com.a.e", "1.0.0", Ranged("com.a.d", "1.0.0"));
        Publish("com.a.x", "1.0.0", Dep("com.a.e", "1.0.0") + "," + Ranged("com.a.d", "1.0.0"));
        Publish("com.a.x", "2.0.0", Ranged("com.a.d", "2.0.0"));
        Run(_manager.Add("fake:com.a.x", "1.0.0"));

        Run(_manager.ChangeVersion("com.a.x", "2.0.0"));

        Assert.Equal("2.0.0", _manager.Find("com.a.d")!.Version);
        Assert.Null(_manager.Find("com.a.e"));
    }

    [Fact]
    public void AddingAgainWhenTheManifestKeepsAnotherSpellingIsAllowed()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        EditManifest(m => m.Dependencies["com.a.lib"] = new PackageDependency("fake:COM.A.LIB", "2.0.0"));

        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
    }

    [Fact]
    public void AManifestAddressTheSourceRefusesIsAnInvalidEntry()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        _source.RefusedAddress = "secret";

        EditManifest(m => m.Dependencies["com.a.lib"] = new PackageDependency("fake:com.a.lib?secret", "2.0.0"));

        InstalledPackage lib = _manager.Find("com.a.lib")!;
        Assert.Equal(FolderState.Invalid, lib.State);
        Assert.Contains("refused", lib.Problem);
    }

    [Fact]
    public async Task AFailedDropAfterAGoodInstallIsAWarning()
    {
        if (!OperatingSystem.IsWindows()) return;
        PublishXWithDroppedY();
        Run(_manager.Add("fake:com.a.x", "1.0.0"));

        PackageOperation op;
        using (File.Open(CodeFile("com.a.y"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            op = _manager.ChangeVersion("com.a.x", "2.0.0");
            await op.Completion;
        }

        Assert.Equal(PackageOperationState.Succeeded, op.State);
        Assert.NotEmpty(op.Warnings);
        Assert.Equal("2.0.0", _manager.Find("com.a.x")!.Version);
    }

    [Fact]
    public void ADependencyHandedToALocalPackageIsNotUnlisted()
    {
        Run(_manager.CreateLocal(new NewPackageOptions("com.me.mine", "Mine", WithAssemblies: false)));
        File.WriteAllText(Path.Combine(_layout.FolderOf("com.me.mine"), "package.json"),
            $"{{\"name\":\"com.me.mine\",\"version\":\"0.1.0\",\"dependencies\":{{{Dep("com.a.lib", "2.0.0")}}}}}");
        Run(_manager.Add("fake:com.a.app", "1.0.0"));

        Run(_manager.Remove("com.a.app"));
        _manager.Reload();

        Assert.Equal(["com.me.mine"], PackageLock.Load(_layout.LockPath).Packages["com.a.lib"].AddedFor!);
        Assert.Equal(FolderState.Ok, _manager.Find("com.a.lib")!.State);
    }

    [Fact]
    public void ALockEntryTheManifestLostIsAdoptedAtTheSamePin()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        EditManifest(m => m.Dependencies.Remove("com.a.lib"));

        Run(_manager.Add("fake:com.a.app", "1.0.0"));

        Assert.Equal(["com.a.app"], PackageLock.Load(_layout.LockPath).Packages["com.a.lib"].AddedFor ?? []);
    }

    [Fact]
    public void ARestoreThatResolvesAgainDropsWhatTheOldVersionNeeded()
    {
        PublishXWithDroppedY();
        Run(_manager.Add("fake:com.a.x", "1.0.0"));
        EditManifest(m => m.Dependencies["com.a.x"] = m.Dependencies["com.a.x"] with { Version = "2.0.0" });

        Run(_manager.RestoreMissing());

        Assert.Equal("2.0.0", _manager.Find("com.a.x")!.Version);
        Assert.False(PackageLock.Load(_layout.LockPath).Packages.ContainsKey("com.a.y"));
    }

    [Fact]
    public async Task AnEditIsFoundWhenTheLockHashDiffersFromTheMarker()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        PackageLock lockFile = PackageLock.Load(_layout.LockPath);
        lockFile.Packages["com.a.lib"].ContentHash = "other";
        lockFile.Save(_layout.LockPath);
        _manager.Reload();
        File.WriteAllText(CodeFile("com.a.lib"), "edited");

        await _manager.CheckAsync(TestContext.Current.CancellationToken);

        Assert.Equal(FolderState.Modified, _manager.Find("com.a.lib")!.State);
    }

    [Fact]
    public void AManifestRangeThatRefusesTheNewVersionIsReplaced()
    {
        PublishLib3();
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        EditManifest(m => m.Dependencies["com.a.lib"] = new PackageDependency("fake:com.a.lib", "2.0.0", "2.0.0"));

        Run(_manager.ChangeVersion("com.a.lib", "3.0.0"));

        PackageDependency lib = ProjectManifest.Load(_layout.ManifestPath).Dependencies["com.a.lib"];
        Assert.Equal("3.0.0", lib.Version);
        Assert.Null(lib.Range);
    }

    [Fact]
    public void AMissingDependencyIsOnlyReconciledWithinOneSource()
    {
        _source.CombinesToHighest = true;
        Publish("com.a.zz", "1.0.0", Dep("com.a.lib", "2.0.0"));
        Run(_manager.Add("fake:com.a.app", "1.0.0"));
        Run(_manager.Add("fake:com.a.zz", "1.0.0"));
        File.WriteAllText(Path.Combine(_layout.FolderOf("com.a.zz"), "package.json"),
            "{\"name\":\"com.a.zz\",\"version\":\"1.0.0\",\"dependencies\":{\"com.a.lib\":{\"source\":\"fake:com.b.fork\",\"version\":\"3.0.0\"}}}");
        PackageFiles.DeleteDirectory(_layout.FolderOf("com.a.lib"));
        PackageLock lockFile = PackageLock.Load(_layout.LockPath);
        lockFile.Packages.Remove("com.a.lib");
        lockFile.Save(_layout.LockPath);

        _manager.Reload();

        InstalledPackage lib = _manager.Find("com.a.lib")!;
        Assert.Equal("fake:com.a.lib", lib.Spec);
        Assert.Equal("2.0.0", lib.Pin);
    }

    [Fact]
    public async Task AnUpdateCheckThatFailsForOnePackageStillChecksTheOthers()
    {
        Run(_manager.Add("fake:com.a.app", "1.0.0"));
        _source.ListFailure = spec => spec.Contains("com.a.app", StringComparison.Ordinal) ? new InvalidOperationException("bad registration") : null;

        await _manager.CheckForUpdatesAsync(cancel: TestContext.Current.CancellationToken);

        Assert.NotNull(_manager.StatusOf("com.a.app").UpdateCheckError);
        Assert.NotEmpty(_manager.StatusOf("com.a.lib").AvailableVersions);
    }

    [Fact]
    public void AFailedDropKeepsTheReleaseAndWarnsOfABrokenRange()
    {
        if (!OperatingSystem.IsWindows()) return;
        _source.CombinesToHighest = true;
        Publish("com.a.z", "1.0.0");
        Publish("com.a.z", "2.0.0");
        Publish("com.a.y", "1.0.0", "\"com.a.z\":{\"source\":\"fake:com.a.z\",\"version\":\"1.0.0\",\"range\":\"1.0.0\"}");
        Publish("com.a.x", "1.0.0", Dep("com.a.y", "1.0.0") + "," + Dep("com.a.z", "1.0.0"));
        Publish("com.a.x", "2.0.0", Dep("com.a.z", "2.0.0"));
        Run(_manager.Add("fake:com.a.x", "1.0.0"));

        PackageOperation op;
        using (File.Open(CodeFile("com.a.y"), FileMode.Open, FileAccess.Read, FileShare.None))
            op = Run(_manager.ChangeVersion("com.a.x", "2.0.0"));

        Assert.Empty(PackageLock.Load(_layout.LockPath).Packages["com.a.y"].AddedFor ?? []);
        Assert.Contains(op.Warnings, w => w.Contains("com.a.y") && w.Contains("com.a.z"));
    }

    [Fact]
    public void AnAutomaticRestoreLeavesAPackageNoLongerNeededInstalled()
    {
        PublishDroppingChain();
        Run(_manager.Add("fake:com.a.x", "1.0.0"));
        var manifest = ProjectManifest.Load(_layout.ManifestPath);
        manifest.Dependencies["com.a.x"] = manifest.Dependencies["com.a.x"] with { Version = "2.0.0" };
        manifest.Save(_layout.ManifestPath);
        _manager.Reload();

        Run(_manager.RestoreMissing(origin: OperationOrigin.OnOpen));

        Assert.Equal("2.0.0", _manager.Find("com.a.x")!.Version);
        Assert.True(File.Exists(CodeFile("com.a.y")));
        Assert.Empty(PackageLock.Load(_layout.LockPath).Packages["com.a.y"].AddedFor ?? []);
    }

    [Fact]
    public async Task ClosingWhileARemovedPackageImportsCancelsTheOperation()
    {
        PublishDroppingChain();
        Run(_manager.Add("fake:com.a.x", "1.0.0"));
        _host.OnReconcile = (path, cancel) =>
        {
            if (path != "Packages:/com.a.y") return;
            Task.Run(_manager.Dispose);
            cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
            throw new TaskCanceledException();
        };

        PackageOperation op = _manager.ChangeVersion("com.a.x", "2.0.0");
        await op.Completion;

        Assert.Equal(PackageOperationState.Cancelled, op.State);
    }

    [Fact]
    public async Task AScanOverlappingADiscardDoesNotMarkThePackageModified()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        File.WriteAllText(CodeFile("com.a.lib"), "class Code { int mine; }");
        bool first = true;
        _manager.ContentHasher = (folder, cancel) =>
        {
            string hash = PackageFiles.ContentHash(folder, cancel);
            if (first)
            {
                first = false;
                Run(_manager.DiscardChanges("com.a.lib"));
            }
            return hash;
        };

        await _manager.CheckAsync(TestContext.Current.CancellationToken);

        Assert.Equal(FolderState.Ok, _manager.Find("com.a.lib")!.State);
    }

    [Fact]
    public async Task ChangingAVersionOutsideALocalPackagesRangeIsRefused()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        string mine = Path.Combine(_layout.PackagesFolder, "com.a.mine");
        Directory.CreateDirectory(mine);
        File.WriteAllText(Path.Combine(mine, "package.json"),
            "{\"name\":\"com.a.mine\",\"version\":\"1.0.0\",\"dependencies\":{\"com.a.lib\":{\"source\":\"fake:com.a.lib\",\"version\":\"2.0.0\",\"range\":\"2.0.0\"}}}");
        _manager.Reload();
        Publish("com.a.lib", "3.0.0");

        PackageOperation op = _manager.ChangeVersion("com.a.lib", "3.0.0");
        await op.Completion;

        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Equal("2.0.0", _manager.Find("com.a.lib")!.Version);
    }

    [Fact]
    public async Task AnUnexpectedUpdateCheckErrorIsLogged()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        _source.ListGate = new TaskCompletionSource();
        _source.ListGate.SetException(new InvalidOperationException("boom"));
        var logged = new List<string>();
        void Capture(Prowl.Runtime.LogEvent e) { if (e.Severity == Prowl.Runtime.LogSeverity.Exception) lock (logged) logged.Add(e.Message); }
        Prowl.Runtime.Debug.OnLog += Capture;
        try { await _manager.CheckForUpdatesAsync(cancel: TestContext.Current.CancellationToken); }
        finally { Prowl.Runtime.Debug.OnLog -= Capture; }

        Assert.NotNull(_manager.StatusOf("com.a.lib").UpdateCheckError);
        lock (logged) Assert.Contains(logged, m => m.Contains("com.a.lib"));
    }

    [Fact]
    public void AStoredZipAddressWithASecretSaysHowToFixIt()
    {
        PackageSources.EnsureDefaults();
        Directory.CreateDirectory(_layout.PackagesFolder);
        File.WriteAllText(_layout.ManifestPath, "{\"dependencies\":{\"com.x.y\":{\"source\":\"zip:https://example.test/y.zip?apikey=1\"}}}");
        _manager.Reload();

        InstalledPackage p = _manager.Find("com.x.y")!;
        Assert.Equal(FolderState.Invalid, p.State);
        Assert.Contains("carries a password or token", p.Problem);
        Assert.Contains("Add it again from an address without one", p.Problem);
    }

    [Fact]
    public void ACheckTellsWhenTheCompileInputsChange()
    {
        Directory.CreateDirectory(_layout.PackagesFolder);
        string tool = """{ "dependencies": {}, "editorOnly": ["com.acme.tool"] }""";
        File.WriteAllText(_layout.ManifestPath, """{ "dependencies": {}, "editorOnly": [] }""");
        _manager.Check();

        File.WriteAllText(_layout.ManifestPath, tool);
        Assert.True(_manager.Check().CompileInputs);
        File.WriteAllText(_layout.ManifestPath, "{ broken");
        Assert.True(_manager.Check().CompileInputs);
        File.WriteAllText(_layout.ManifestPath, tool);
        Assert.True(_manager.Check().CompileInputs);
        Assert.False(_manager.Check().CompileInputs);
    }

    [Fact]
    public void AReloadThatThrewIsTriedAgain()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        _manager.Check();
        var manifest = ProjectManifest.Load(_layout.ManifestPath);
        manifest.Dependencies["com.a.lib"] = manifest.Dependencies["com.a.lib"] with { Version = "2.0.0-changed" };
        manifest.Save(_layout.ManifestPath);

        _source.Broken = true;
        try { Assert.Throws<InvalidOperationException>(() => _manager.Check()); }
        finally { _source.Broken = false; }
        _manager.Check();

        Assert.Equal(FolderState.NeedsRestore, _manager.Find("com.a.lib")!.State);
    }

    [Fact]
    public void ARemovedLocalPackageDoesNotComeBackWhenItsFilesWereNotBackedUp()
    {
        Run(_manager.CreateLocal(new NewPackageOptions("com.me.mine", "Mine", WithAssemblies: false)));
        Directory.CreateDirectory(_layout.LibraryFolder);
        File.WriteAllText(_layout.BackupFolder, "in the way");
        try { Run(_manager.Remove("com.me.mine")); }
        finally { File.Delete(_layout.BackupFolder); }

        using var other = new PackageManager(_layout, new TestPackageHost(), new PackageCache(Path.Combine(_root, "cache")));
        other.Start();

        Assert.Null(other.Find("com.me.mine"));
        Assert.False(Directory.Exists(_layout.FolderOf("com.me.mine")));
        Assert.NotEmpty(Directory.EnumerateFiles(_layout.BackupFolder, "package.json", SearchOption.AllDirectories));
    }

    [Fact]
    public void AManifestThatWasInUseIsReadAgainOnTheNextCheck()
    {
        if (!OperatingSystem.IsWindows()) return;
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        _manager.Check();
        File.SetLastWriteTimeUtc(_layout.ManifestPath, DateTime.UtcNow.AddMinutes(1));

        using (File.Open(_layout.ManifestPath, FileMode.Open, FileAccess.Read, FileShare.None))
            _manager.Check();
        Assert.Equal(PackageBlock.Unreadable, _manager.Block);
        _manager.Check();

        Assert.Equal(PackageBlock.None, _manager.Block);
        Assert.Equal(FolderState.Ok, _manager.Find("com.a.lib")!.State);
    }

    [Fact]
    public void ALockEntryWhoseFolderIsGoneCanStillBeRemoved()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        var manifest = ProjectManifest.Load(_layout.ManifestPath);
        manifest.Dependencies.Remove("com.a.lib");
        manifest.Save(_layout.ManifestPath);
        PackageLock lockFile = PackageLock.Load(_layout.LockPath);
        lockFile.Packages["com.a.lib"].AddedFor = [];
        lockFile.Save(_layout.LockPath);
        PackageFiles.DeleteDirectory(_layout.FolderOf("com.a.lib"));
        _manager.Reload();

        Assert.Equal(FolderState.Unlisted, _manager.Find("com.a.lib")?.State);
        Run(_manager.Remove("com.a.lib"));

        Assert.False(PackageLock.Load(_layout.LockPath).Packages.ContainsKey("com.a.lib"));
    }

    [Fact]
    public void AnOrphanedFolderDoesNotStopAnInstall()
    {
        Publish("com.a.ranged", "1.0.0", "\"com.a.lib\":{\"source\":\"fake:com.a.lib\",\"version\":\"2.0.0\",\"range\":\"2.0.0\"}");
        PublishLib3();
        Run(_manager.Add("fake:com.a.ranged", "1.0.0"));
        var manifest = ProjectManifest.Load(_layout.ManifestPath);
        manifest.Dependencies.Remove("com.a.ranged");
        manifest.Save(_layout.ManifestPath);
        new PackageLock().Save(_layout.LockPath);
        PackageFiles.DeleteDirectory(_layout.FolderOf("com.a.lib"));
        _manager.Reload();
        Assert.Equal(FolderState.Unlisted, _manager.Find("com.a.ranged")!.State);

        Run(_manager.Add("fake:com.a.lib", "3.0.0"));

        Assert.Equal("3.0.0", PackageLock.Load(_layout.LockPath).Packages["com.a.lib"].Version);
    }

    [Fact]
    public async Task ALockEntryNamingAPathOutOfPackagesIsNotRead()
    {
        Publish("com.a.app", "2.0.0", Dep("com.a.lib", "2.0.0"));
        Run(_manager.Add("fake:com.a.app", "1.0.0"));
        string outside = Directory.CreateDirectory(Path.Combine(_root, "evil")).FullName;
        File.WriteAllText(Path.Combine(outside, "package.json"),
            "{\"name\":\"com.a.evil\",\"version\":\"1.0.0\",\"dependencies\":{\"com.a.lib\":{\"source\":\"fake:com.a.lib\",\"version\":\"2.0.0\",\"range\":\"9.9.9\"}}}");

        PackageOperation op = await RepinAppAutomaticallyAsync("../evil", "fake:com.a.evil");

        Assert.DoesNotContain(op.Warnings, w => w.Contains("evil"));
    }

    [Fact]
    public async Task ARangeOnASwitchedOffSourceIsSkippedWhenWarning()
    {
        PackageSources.EnsureDefaults();
        Publish("com.a.app", "2.0.0", Dep("com.a.lib", "2.0.0"));
        Run(_manager.Add("fake:com.a.app", "1.0.0"));
        string left = Directory.CreateDirectory(_layout.FolderOf("com.a.left")).FullName;
        File.WriteAllText(Path.Combine(left, "package.json"),
            "{\"name\":\"com.a.left\",\"version\":\"1.0.0\",\"dependencies\":{\"com.x.dep\":{\"source\":\"nuget:com.x.dep\",\"version\":\"1.0.0\",\"range\":\"[2.0.0]\"}}}");
        PackageLock lockFile = PackageLock.Load(_layout.LockPath);
        lockFile.Packages["com.x.dep"] = new PackageLockEntry { Spec = "nuget:com.x.dep", Resolved = "1.0.0", AddedFor = ["com.a.left"] };
        lockFile.Save(_layout.LockPath);

        PackageSources.Providers.Set(PackageSources.Providers.Enabled.Except(["nuget"], StringComparer.OrdinalIgnoreCase));
        PackageOperation op;
        try { op = await RepinAppAutomaticallyAsync("com.a.left", "fake:com.a.left"); }
        finally { PackageSources.Providers.Set([.. PackageSources.Providers.Enabled, "nuget"]); }

        Assert.DoesNotContain(op.Warnings, w => w.Contains("could not be removed"));
    }

    // Moves com.a.app to 2.0.0 by an automatic restore, which leaves leftover, held only by com.a.app, installed.
    private async Task<PackageOperation> RepinAppAutomaticallyAsync(string leftover, string spec)
    {
        PackageLock lockFile = PackageLock.Load(_layout.LockPath);
        lockFile.Packages[leftover] = new PackageLockEntry { Spec = spec, Resolved = "x@1", AddedFor = ["com.a.app"] };
        lockFile.Save(_layout.LockPath);
        var manifest = ProjectManifest.Load(_layout.ManifestPath);
        manifest.Dependencies["com.a.app"] = manifest.Dependencies["com.a.app"] with { Version = "2.0.0" };
        manifest.Save(_layout.ManifestPath);
        _manager.Reload();

        PackageOperation op = _manager.RestoreMissing("com.a.app", OperationOrigin.OnOpen);
        await op.Completion;
        Assert.True(op.State == PackageOperationState.Succeeded, op.Error);
        Assert.Equal("2.0.0", PackageLock.Load(_layout.LockPath).Packages["com.a.app"].Version);
        return op;
    }

    [Fact]
    public void ACacheIndexThatCannotBeDeletedDoesNotFailTheInstall()
    {
        if (!OperatingSystem.IsWindows()) return;
        PublishLib3();
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        string index = Path.Combine(_root, "cache", "index", "stale.idx");
        File.WriteAllText(index, "not a hash");
        File.SetAttributes(index, FileAttributes.ReadOnly);
        try { Run(_manager.ChangeVersion("com.a.lib", "3.0.0")); }
        finally { File.SetAttributes(index, FileAttributes.Normal); }

        Assert.Equal("3.0.0", PackageLock.Load(_layout.LockPath).Packages["com.a.lib"].Version);
    }

    [Fact]
    public void ADependencyPulledIntoALocalPackageIsSeen()
    {
        Run(_manager.CreateLocal(new NewPackageOptions("com.me.local", "Local")));
        _manager.Check();
        File.WriteAllText(Path.Combine(_layout.FolderOf("com.me.local"), "package.json"),
            """{"name":"com.me.local","version":"0.1.0","dependencies":{"com.a.lib":{"source":"fake:com.a.lib","version":"2.0.0"}}}""");

        _manager.Check();

        Assert.Equal(FolderState.Missing, _manager.Find("com.a.lib")?.State);
    }

    [Fact]
    public void AnEmptyLockReadsAsNone()
    {
        Directory.CreateDirectory(_layout.PackagesFolder);
        File.WriteAllText(_layout.LockPath, "");
        _manager.Reload();

        Assert.Null(_manager.LoadError);
    }

    [Fact]
    public void AnEmptiedPackageFolderIsRestored()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        foreach (string file in Directory.GetFiles(_layout.FolderOf("com.a.lib"), "*", SearchOption.AllDirectories)) File.Delete(file);
        _manager.Reload();

        Run(_manager.RestoreMissing());

        Assert.Equal(FolderState.Ok, _manager.Find("com.a.lib")!.State);
    }

    // Files made by another converter hash differently, so only an archive hash could check them.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALockEntryWithNothingToCheckAgainstIsNotRestored(bool otherConverter)
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        PackageLock lockFile = PackageLock.Load(_layout.LockPath);
        PackageLockEntry entry = lockFile.Packages["com.a.lib"];
        entry.ArchiveHash = null;
        if (otherConverter) entry.Converter = 0;
        else entry.ContentHash = null;
        lockFile.Save(_layout.LockPath);
        Directory.Delete(_layout.FolderOf("com.a.lib"), true);
        _manager.Reload();

        PackageOperation op = _manager.RestoreMissing();
        await op.Completion;

        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Contains("can't be checked", op.Error);
        Assert.Equal(1, _source.FetchCount);
    }

    // A pulled lock moved app on to a version needing lib 3; the folders on disk are still the old app and lib 2. What
    // the lock says app needs counts until app is restored, not what its stale package.json says.
    [Fact]
    public void APackageBehindAPulledLockNeedsWhatTheLockSays()
    {
        _source.CombinesToHighest = true;
        Publish("com.a.lib", "3.0.0");
        Publish("com.a.app", "2.0.0", "\"com.a.lib\":{\"source\":\"fake:com.a.lib\",\"version\":\"3.0.0\"}");
        Run(_manager.Add("fake:com.a.app", "1.0.0"));
        string old = Path.Combine(_root, "old");
        PackageFiles.CopyDirectory(_layout.PackagesFolder, old, includeMeta: true, CancellationToken.None);
        Run(_manager.ChangeVersion("com.a.app", "2.0.0"));
        foreach (string name in new[] { "com.a.app", "com.a.lib" })
        {
            if (Directory.Exists(_layout.FolderOf(name))) PackageFiles.DeleteDirectory(_layout.FolderOf(name));
            Directory.Move(Path.Combine(old, name), _layout.FolderOf(name));
        }
        _manager.Reload();

        Assert.Equal(FolderState.NeedsRestore, _manager.Find("com.a.app")!.State);
        Assert.Equal(FolderState.NeedsRestore, _manager.Find("com.a.lib")!.State);
        Assert.Equal(["com.a.app"], _manager.Find("com.a.lib")!.AddedFor);

        Run(_manager.RestoreMissing());

        Assert.Equal("3.0.0", _manager.Find("com.a.lib")!.Version);
        Assert.Equal(FolderState.Ok, _manager.Find("com.a.app")!.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADependencyOfAMissingPackageCannotBeRemoved(bool direct)
    {
        Run(_manager.Add("fake:com.a.app", "1.0.0"));
        if (direct) Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        PackageFiles.DeleteDirectory(_layout.FolderOf("com.a.app"));
        _manager.Reload();

        PackageOperation remove = _manager.Remove("com.a.lib");

        Assert.Equal(PackageOperationState.Failed, remove.State);
        Assert.True(Directory.Exists(_layout.FolderOf("com.a.lib")));
    }

    // A folder installed from a source that the lock lost, while a package still needs it: it is restored into the lock.
    [Fact]
    public void ANeededFolderTheLockLostIsRestored()
    {
        Run(_manager.Add("fake:com.a.app", "1.0.0"));
        PackageLock lockFile = PackageLock.Load(_layout.LockPath);
        lockFile.Packages.Remove("com.a.lib");
        lockFile.Save(_layout.LockPath);
        _manager.Reload();
        Assert.Equal(FolderState.NeedsRestore, _manager.Find("com.a.lib")!.State);

        Run(_manager.RestoreMissing());

        Assert.Equal(FolderState.Ok, _manager.Find("com.a.lib")!.State);
        Assert.Equal(["com.a.app"], PackageLock.Load(_layout.LockPath).Packages["com.a.lib"].AddedFor);
    }

    // A package an automatic restore left installed still compiles, so what it needs stays when its old dependent goes.
    [Fact]
    public void ALeftoverKeepsWhatItNeeds()
    {
        Publish("com.a.leaf", "1.0.0");
        Publish("com.a.mid", "1.0.0", "\"com.a.leaf\":{\"source\":\"fake:com.a.leaf\",\"version\":\"1.0.0\"}");
        Publish("com.a.top", "1.0.0", "\"com.a.mid\":{\"source\":\"fake:com.a.mid\",\"version\":\"1.0.0\"}");
        Publish("com.a.top", "2.0.0");
        Run(_manager.Add("fake:com.a.top", "1.0.0"));
        File.WriteAllText(_layout.ManifestPath, File.ReadAllText(_layout.ManifestPath).Replace("\"1.0.0\"", "\"2.0.0\""));
        _manager.Reload();
        Run(_manager.RestoreMissing(origin: OperationOrigin.OnOpen));
        Assert.Equal(FolderState.Unlisted, _manager.Find("com.a.mid")!.State);

        Run(_manager.Remove("com.a.top"));

        Assert.True(Directory.Exists(_layout.FolderOf("com.a.leaf")));
    }

    [Fact]
    public void ALocalFolderNotNamedAsAPackageStillGetsItsDependencies()
    {
        string folder = Path.Combine(_layout.PackagesFolder, "MyTools");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "package.json"),
            """{"name":"com.me.tools","version":"1.0.0","dependencies":{"com.a.lib":{"source":"fake:com.a.lib","version":"2.0.0"}}}""");
        _manager.Reload();

        Assert.Equal(FolderState.Missing, _manager.Find("com.a.lib")?.State);
    }
}
