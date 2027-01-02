// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Core.Tasks;
using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

[Collection("Packages")]
public class PackageManagerFacadeTests : IDisposable
{
    private readonly FakePackageSource _source = new();
    private readonly PackageTestBed _bed;
    private readonly PackageManager _manager;
    private readonly PackageLayout _layout;
    private readonly TestPackageHost _host;
    private readonly string _root;

    public PackageManagerFacadeTests()
    {
        PackageSources.Register(_source);
        _bed = new PackageTestBed();
        (_manager, _layout, _host, _root) = (_bed.Manager, _bed.Layout, _bed.Host, _bed.Root);
        Publish("com.a.lib", "2.0.0");
        Publish("com.a.app", "1.0.0", Dep("com.a.lib", "2.0.0"));
    }

    public void Dispose() => _bed.Dispose();

    private void Publish(string name, string version, string deps = "")
        => _source.Publish(name, version, new()
        {
            ["package.json"] = $"{{\"name\":\"{name}\",\"version\":\"{version}\",\"dependencies\":{{{deps}}}}}",
            ["Runtime/Code.cs"] = "class Code {}",
        });

    private void PublishLib3() => _source.Publish("com.a.lib", "3.0.0", new()
    {
        ["package.json"] = "{\"name\":\"com.a.lib\",\"version\":\"3.0.0\"}",
        ["Runtime/Code.cs"] = "class Code { int three; }",
    });

    // x 1.0.0 needs y; x 2.0.0 needs nothing.
    private void PublishXWithDroppedY()
    {
        Publish("com.a.y", "1.0.0");
        Publish("com.a.x", "1.0.0", Dep("com.a.y", "1.0.0"));
        Publish("com.a.x", "2.0.0");
    }

    private static string Dep(string name, string version) => $"\"{name}\":{{\"source\":\"fake:{name}\",\"version\":\"{version}\"}}";
    private static string Ranged(string name, string version) => $"\"{name}\":{{\"source\":\"fake:{name}\",\"version\":\"{version}\",\"range\":\"{version}\"}}";

    private static PackageOperation Run(PackageOperation op) => PackageTestBed.Run(op);
    private static Task<PackageOperation> Fails(PackageOperation op) => PackageTestBed.RunFailingAsync(op);
    private static void OnlyOnWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to change a file in use.");

    private string CodeFile(string name) => Path.Combine(_layout.FolderOf(name), "Runtime", "Code.cs");
    private string Lib => _layout.FolderOf("com.a.lib");
    private FolderState StateOf(string name) => _manager.Find(name)!.State;
    private PackageLockEntry Locked(string name) => PackageLock.Load(_layout.LockPath).Packages[name];

    private void EditManifest(Action<ProjectManifest> edit)
    {
        var manifest = ProjectManifest.Load(_layout.ManifestPath);
        edit(manifest);
        manifest.Save(_layout.ManifestPath);
        _manager.Reload();
    }

    private void EditLock(Action<PackageLock> edit)
    {
        var lockFile = PackageLock.Load(_layout.LockPath);
        edit(lockFile);
        lockFile.Save(_layout.LockPath);
        _manager.Reload();
    }

    private PackageManager StartAnother()
    {
        var other = new PackageManager(_layout, new TestPackageHost(), new PackageCache(Path.Combine(_root, "cache")));
        other.Start();
        return other;
    }

    private static IDisposable SwitchOff(string scheme)
    {
        PackageSources.Providers.Set(PackageSources.Providers.Enabled.Except([scheme], StringComparer.OrdinalIgnoreCase));
        return new Undo(() => PackageSources.Providers.Set([.. PackageSources.Providers.Enabled, scheme]));
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    // Lock and manifest moved on to lib 3.0.0 while the folder is still 2.0.0, as after pulling a teammate's bump.
    private void PullLibBump()
    {
        PublishLib3();
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        string old = Path.Combine(_root, "old-lib");
        PackageFiles.CopyDirectory(Lib, old, includeMeta: true, CancellationToken.None);
        Run(_manager.ChangeVersion("com.a.lib", "3.0.0"));
        PackageFiles.DeleteDirectory(Lib);
        Directory.Move(old, Lib);
    }

    [Fact]
    public void AddInstallsDependenciesAndRemoveTakesThemAway()
    {
        PackageOperation add = Run(_manager.Add("fake:com.a.app", "1.0.0"));
        Assert.Equal("com.a.app", add.InstalledName);
        Assert.Equal(FolderState.Ok, StateOf("com.a.app"));
        Assert.Equal(["com.a.app"], _manager.Find("com.a.lib")!.AddedFor);
        Assert.Contains(add.Notes, n => n.Contains("com.a.lib"));

        Run(_manager.Remove("com.a.app"));
        Assert.Empty(_manager.Packages);
        Assert.False(Directory.Exists(Lib));
    }

    [Fact]
    public void ExtrasPulledInThroughEachOtherGetOneNoteNamingWhatAskedForThem()
    {
        Publish("com.b.base", "1.0.0");
        Publish("com.b.mid", "1.0.0", Dep("com.b.base", "1.0.0"));
        Publish("com.b.top", "1.0.0", Dep("com.b.mid", "1.0.0") + "," + Dep("com.b.base", "1.0.0"));
        Publish("com.b.app", "1.0.0", Dep("com.b.top", "1.0.0"));

        PackageOperation add = Run(_manager.Add("fake:com.b.app", "1.0.0"));

        Assert.Equal(["Also installed 3 packages, which com.b.app needs: com.b.base, com.b.mid, com.b.top."], add.Notes);
    }

    [Fact]
    public void RestoreAfterAPulledVersionBumpInstallsTheNewVersionWithoutAsking()
    {
        PullLibBump();
        _manager.Reload();

        Run(_manager.RestoreMissing());

        Assert.Equal("class Code { int three; }", File.ReadAllText(CodeFile("com.a.lib")));
        Assert.False(Directory.Exists(_layout.BackupFolder) && Directory.EnumerateDirectories(_layout.BackupFolder).Any());
    }

    [Fact]
    public void AnAutomaticRestoreSkipsAPackageWithUnsavedEdits()
    {
        PullLibBump();
        _manager.Reload();
        _host.UnsavedFolder = Lib;

        Run(_manager.RestoreMissing(origin: OperationOrigin.OnOpen));

        Assert.Equal("class Code {}", File.ReadAllText(CodeFile("com.a.lib")));
    }

    [Fact]
    public async Task ChangedFilesAfterAPulledBumpAreOnlyTheUsersOwn()
    {
        PullLibBump();
        File.WriteAllText(Path.Combine(Lib, "Mine.cs"), "// mine");

        Assert.Equal(["Mine.cs"], await _manager.ChangedFilesAsync("com.a.lib", CancellationToken.None));
    }

    // After a pulled bump, the version installed here can no longer be fetched as it was: its edits are still asked
    // about, and never compared with what the source serves now.
    [Fact]
    public async Task EditsToAVersionThatCanNoLongerBeFetchedAreAskedAboutAndBackedUp()
    {
        PullLibBump();
        File.WriteAllText(Path.Combine(Lib, "Mine.cs"), "class Mine {}");
        Directory.Delete(Path.Combine(_root, "cache"), true);
        Publish("com.a.lib", "2.0.0", Dep("com.a.other", "1.0.0"));
        _manager.Reload();

        using (_manager.ForProject())
            await Assert.ThrowsAsync<PackageVerificationException>(() => _manager.ChangedFilesAsync("com.a.lib", TestContext.Current.CancellationToken));
        _host.Choice = ChangedFilesChoice.Discard;
        Run(_manager.RestoreMissing());

        Assert.Equal("class Code { int three; }", File.ReadAllText(CodeFile("com.a.lib")));
        Assert.Contains(Directory.EnumerateFiles(_layout.BackupFolder, "Mine.cs", SearchOption.AllDirectories), _ => true);
    }

    [Fact]
    public void RestoreAcceptsAnArchiveWithOtherBytesButTheSameFiles()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        Directory.Delete(Lib, true);
        Directory.Delete(Path.Combine(_root, "cache"), true);
        _source.ArchiveComment = "fetched another way";
        _manager.Reload();

        Run(_manager.RestoreMissing());

        Assert.Equal(FolderState.Ok, StateOf("com.a.lib"));
    }

    [Fact]
    public async Task RestoreRefusesAnArchiveWhoseFilesChanged()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        Directory.Delete(Lib, true);
        Directory.Delete(Path.Combine(_root, "cache"), true);
        _source.Publish("com.a.lib", "2.0.0", new() { ["package.json"] = "{\"name\":\"com.a.lib\",\"version\":\"2.0.0\"}", ["Runtime/Code.cs"] = "class Code { int changed; }" });
        _manager.Reload();

        PackageOperation op = await Fails(_manager.RestoreMissing());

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
        File.WriteAllText(Path.Combine(Lib, "Mine.cs"), "// mine");

        PackageOperation op = await Fails(_manager.Add("fake:com.a.app", "1.0.0"));

        Assert.Contains("com.a.lib", op.Error);
        Assert.Equal("// mine", File.ReadAllText(Path.Combine(Lib, "Mine.cs")));
    }

    [Fact]
    public void ARestoreQueuedBehindARemoveDoesNotBringThePackageBack()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        Directory.Delete(Lib, true);
        _manager.Reload();

        PackageOperation remove = _manager.Remove("com.a.lib");
        PackageOperation restore = _manager.RestoreMissing();
        Run(remove);
        Run(restore);
        _manager.Reload();

        Assert.Null(_manager.Find("com.a.lib"));
        Assert.False(Directory.Exists(Lib));
    }

    [Fact]
    public async Task RemovingAPackageWithAFileInUseLeavesItWhole()
    {
        OnlyOnWindows();
        Run(_manager.Add("fake:com.a.app", "1.0.0"));

        PackageOperation op;
        using (File.Open(Path.Combine(Lib, "package.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            op = await Fails(_manager.Remove("com.a.app"));

        Assert.True(File.Exists(CodeFile("com.a.app")));
        Assert.True(File.Exists(CodeFile("com.a.lib")));
        Assert.True(PackageLock.Load(_layout.LockPath).Packages.ContainsKey("com.a.app"));
    }

    [Fact]
    public async Task EditedFileShowsAsModifiedAndDiscardPutsItBackWithABackup()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        File.WriteAllText(CodeFile("com.a.lib"), "edited");
        await _manager.CheckAsync(TestContext.Current.CancellationToken);
        Assert.Equal(FolderState.Modified, StateOf("com.a.lib"));

        PackageOperation op = Run(_manager.DiscardChanges("com.a.lib"));

        Assert.Equal(FolderState.Ok, StateOf("com.a.lib"));
        Assert.Equal("class Code {}", File.ReadAllText(CodeFile("com.a.lib")));
        Assert.Contains(op.Notes, n => n.Contains("Kept the old files"));
    }

    [Fact]
    public void StartingWhileAnotherEditorInstallsLeavesItsStagingAlone()
    {
        string theirs = Path.Combine(_layout.StagingFolder, "theirs");
        Directory.CreateDirectory(theirs);
        using (PackageOperationLock.TryAcquire(_layout.OperationLockPath))
        using (StartAnother()) { }

        Assert.True(Directory.Exists(theirs));
    }

    [Fact]
    public async Task AManifestThatCannotBeSavedPutsTheOldPackageAndLockBack()
    {
        PublishLib3();
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        string lockText = File.ReadAllText(_layout.LockPath);
        // A folder where the save's temporary file goes fails it on every OS; read only would not on Linux.
        Directory.CreateDirectory(_layout.ManifestPath + ".tmp");

        await Fails(_manager.ChangeVersion("com.a.lib", "3.0.0"));
        Directory.Delete(_layout.ManifestPath + ".tmp");

        Assert.Equal(lockText, File.ReadAllText(_layout.LockPath));
        Assert.Equal("class Code {}", File.ReadAllText(CodeFile("com.a.lib")));
        Assert.False(Directory.Exists(Path.Combine(_layout.PackagesFolder, ".com.a.lib.old")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOldFolderLeftBehindIsBackedUpNotDeleted(bool onStart)
    {
        PublishLib3();
        if (!onStart) Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        string old = Path.Combine(_layout.PackagesFolder, ".com.a.lib.old");
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "Mine.cs"), "// mine");

        if (onStart) StartAnother().Dispose();
        else Run(_manager.ChangeVersion("com.a.lib", "3.0.0"));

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
        Directory.Delete(Lib, true);
        EditManifest(m => m.Dependencies["com.a.app"] = m.Dependencies["com.a.app"] with { Version = "2.0.0" });

        Run(_manager.RestoreMissing());

        Assert.Equal("3.0.0", Locked("com.a.lib").Version);
        Assert.Equal(["com.a.app"], Locked("com.a.lib").AddedFor);
    }

    [Fact]
    public async Task ChangingAVersionAnInstalledPackagePinsIsRefused()
    {
        PublishLib3();
        Run(_manager.Add("fake:com.a.app", "1.0.0"));

        PackageOperation op = await Fails(_manager.ChangeVersion("com.a.lib", "3.0.0"));

        Assert.Contains("com.a.app", op.Error);
    }

    [Fact]
    public void AddingAPackageBringsBackItsMissingDependency()
    {
        Publish("com.a.other", "1.0.0", Dep("com.a.lib", "2.0.0"));
        Run(_manager.Add("fake:com.a.app", "1.0.0"));
        Directory.Delete(Lib, true);
        _manager.Reload();

        Run(_manager.Add("fake:com.a.other", "1.0.0"));

        Assert.True(File.Exists(CodeFile("com.a.lib")));
        Assert.Equal(["com.a.app", "com.a.other"], Locked("com.a.lib").AddedFor!.Order());
    }

    // lib installed directly, then the manifest (and maybe the lock) lost it: a dependent adopts it, the manifest stays without it.
    [Theory]
    [InlineData("2.0.0", false)]
    [InlineData("1.0.0", false)]
    [InlineData("2.0.0", true)]
    public void ADirectPackageTheManifestLostIsAdoptedByADependent(string installed, bool lockToo)
    {
        _source.CombinesToHighest = true;
        Publish("com.a.lib", "1.0.0");
        Run(_manager.Add("fake:com.a.lib", installed));
        if (lockToo) EditLock(l => l.Packages.Remove("com.a.lib"));
        EditManifest(m => m.Dependencies.Remove("com.a.lib"));

        Run(_manager.Add("fake:com.a.app", "1.0.0"));

        Assert.False(ProjectManifest.Load(_layout.ManifestPath).Dependencies.ContainsKey("com.a.lib"));
        Assert.Equal(["com.a.app"], Locked("com.a.lib").AddedFor ?? []);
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
        EditLock(l => l.Packages["com.other.lib"] = new PackageLockEntry { Spec = "nuget:other.lib", Resolved = "1.0.0", Version = "1.0.0" });
        using (SwitchOff("nuget")) Run(_manager.Add("fake:com.a.app", "1.0.0"));

        Assert.True(File.Exists(CodeFile("com.a.app")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASwitchedOffSourceKeepsItsPackageButCannotRestoreIt(bool missing)
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        if (missing) Directory.Delete(Lib, true);
        using (SwitchOff("fake"))
        {
            Assert.Contains("switched off", Assert.Throws<PackageException>(() => PackageSources.For("fake:x")).Message);
            _manager.Reload();
            Assert.Equal(missing ? FolderState.Invalid : FolderState.Ok, StateOf("com.a.lib"));
            Run(_manager.RestoreMissing());
            Assert.Equal(!missing, Directory.Exists(Lib));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemovingAPackageKeepsADependencyALocalPackageStillNeeds(bool localFirst)
    {
        if (!localFirst) Run(_manager.Add("fake:com.a.app", "1.0.0"));
        Run(_manager.CreateLocal(new NewPackageOptions("com.me.mine", "Mine", WithAssemblies: false)));
        File.WriteAllText(Path.Combine(_layout.FolderOf("com.me.mine"), "package.json"),
            "{\"name\":\"com.me.mine\",\"version\":\"0.1.0\",\"dependencies\":{" + Dep("com.a.lib", "2.0.0") + "}}");
        if (localFirst) Run(_manager.Add("fake:com.a.app", "1.0.0"));
        else _manager.Reload();

        Run(_manager.Remove("com.a.app"));
        _manager.Reload();

        Assert.True(File.Exists(CodeFile("com.a.lib")));
        Assert.Equal(["com.me.mine"], Locked("com.a.lib").AddedFor);
        Assert.Equal(FolderState.Ok, StateOf("com.a.lib"));
    }

    // The lock lost lib's entry, or whom it was added for, with or without its folder: a restore puts both back.
    [Theory]
    [InlineData(true, true, FolderState.Missing)]
    [InlineData(false, true, FolderState.NeedsRestore)]
    [InlineData(true, false, FolderState.Missing)]
    public void ADependencyTheLockLostIsRestoredForItsDependent(bool deleteFolder, bool dropEntry, FolderState before)
    {
        Run(_manager.Add("fake:com.a.app", "1.0.0"));
        if (deleteFolder) PackageFiles.DeleteDirectory(Lib);
        EditLock(l => { if (dropEntry) l.Packages.Remove("com.a.lib"); else l.Packages["com.a.lib"].AddedFor = null; });
        Assert.Equal(before, StateOf("com.a.lib"));

        Run(_manager.RestoreMissing());

        Assert.Equal(FolderState.Ok, StateOf("com.a.lib"));
        Assert.Equal(["com.a.app"], Locked("com.a.lib").AddedFor);
    }

    [Fact]
    public void AMissingDependencyIsRestoredAtAVersionEveryDependentAccepts()
    {
        _source.CombinesToHighest = true;
        PublishLib3();
        Publish("com.a.other", "1.0.0", Dep("com.a.lib", "3.0.0"));
        Run(_manager.Add("fake:com.a.app", "1.0.0"));
        Run(_manager.Add("fake:com.a.other", "1.0.0"));
        Directory.Delete(Lib, true);
        EditLock(l => l.Packages.Remove("com.a.lib"));

        Run(_manager.RestoreMissing());

        Assert.Equal("3.0.0", Locked("com.a.lib").Version);
    }

    [Theory]
    [InlineData("2.0.0|3.0.0", "2.0.0|3.0.0")]
    [InlineData("2.0.0", null)]
    public void ChangingAVersionKeepsTheManifestRangeOnlyIfItAcceptsTheNewOne(string range, string? kept)
    {
        PublishLib3();
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        EditManifest(m => m.Dependencies["com.a.lib"] = m.Dependencies["com.a.lib"] with { Range = range });

        Run(_manager.ChangeVersion("com.a.lib", "3.0.0"));

        PackageDependency listed = ProjectManifest.Load(_layout.ManifestPath).Dependencies["com.a.lib"];
        Assert.Equal("3.0.0", listed.Version);
        Assert.Equal(kept, listed.Range);
    }

    [Fact]
    public void AVersionThatNoLongerNeedsADependencyTakesItAway()
    {
        Publish("com.a.app", "2.0.0");
        Run(_manager.Add("fake:com.a.app", "1.0.0"));

        Run(_manager.ChangeVersion("com.a.app", "2.0.0"));

        Assert.False(PackageLock.Load(_layout.LockPath).Packages.ContainsKey("com.a.lib"));
        Assert.False(Directory.Exists(Lib));
    }

    [Fact]
    public async Task OfflineMissingPackagesComeFromTheCacheAndUncachedOnesStayMissing()
    {
        Publish("com.a.two", "1.0.0");
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        Run(_manager.Add("fake:com.a.two", "1.0.0"));
        string evicted = Locked("com.a.two").ArchiveHash!.Replace("sha256:", "");
        foreach (string f in Directory.GetFiles(Path.Combine(_root, "cache", "archives"), evicted + "*")) File.Delete(f);
        Directory.Delete(Lib, true);
        Directory.Delete(_layout.FolderOf("com.a.two"), true);
        _manager.Reload();

        _source.Offline = true;
        await Fails(_manager.RestoreMissing());

        Assert.Equal(FolderState.Ok, StateOf("com.a.lib"));
        Assert.Equal(FolderState.Missing, StateOf("com.a.two"));
    }

    [Fact]
    public void ManifestPinChangedByHandNeedsRestore()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        Publish("com.a.lib", "2.1.0");
        EditManifest(m => m.Dependencies["com.a.lib"] = new PackageDependency("fake:com.a.lib", "2.1.0"));
        Assert.Equal(FolderState.NeedsRestore, StateOf("com.a.lib"));

        Run(_manager.RestoreMissing());
        Assert.Equal("2.1.0", _manager.Find("com.a.lib")!.Version);
    }

    [Fact]
    public void UnlistedAndLocalFoldersAreTold()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        Run(_manager.CreateLocal(new NewPackageOptions("com.me.mine", "Mine", WithAssemblies: false)));
        EditManifest(m => m.Dependencies.Remove("com.a.lib"));

        Assert.Equal(FolderState.Unlisted, StateOf("com.a.lib"));
        Assert.Equal(FolderState.Local, StateOf("com.me.mine"));
    }

    [Fact]
    public void CreatingALocalPackageDropsAStaleEditableEntry()
    {
        EditManifest(m => m.Editable.Add("com.me.mine"));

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
        Assert.Equal(FolderState.Ok, StateOf("com.a.lib"));
        Assert.Equal("class Code {}", File.ReadAllText(CodeFile("com.a.lib")));
    }

    [Fact]
    public void UpgradedSharedDependencyKeepsEveryDependent()
    {
        _source.CombinesToHighest = true;
        Publish("com.a.lib", "1.0.0");
        Publish("com.a.old", "1.0.0", Dep("com.a.lib", "1.0.0"));
        Run(_manager.Add("fake:com.a.old", "1.0.0"));
        Run(_manager.Add("fake:com.a.app", "1.0.0"));

        Assert.Equal(["com.a.app", "com.a.old"], _manager.Find("com.a.lib")!.AddedFor.Order());
        Run(_manager.Remove("com.a.app"));
        Assert.True(Directory.Exists(Lib));
        Assert.Equal(["com.a.old"], _manager.Find("com.a.lib")!.AddedFor);
    }

    // z needs x 2.0.0, so x moves on from 1.0.0 and y, which only x 1.0.0 needed, goes, whichever came first.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARepinnedDependencyDropsWhatItsOlderVersionNeeded(bool zFirst)
    {
        _source.CombinesToHighest = true;
        PublishXWithDroppedY();
        Publish("com.a.z", "1.0.0", Dep("com.a.x", "2.0.0"));
        Publish("com.a.top", "1.0.0", Dep("com.a.x", "1.0.0") + (zFirst ? "" : "," + Dep("com.a.z", "1.0.0")));
        if (zFirst) Run(_manager.Add("fake:com.a.z", "1.0.0"));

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
        PackageFiles.CopyDirectory(Lib, source, cancel: TestContext.Current.CancellationToken);
        Run(_manager.Remove("com.a.lib"));

        Run(_manager.AddFromDisk(source));

        InstalledPackage local = _manager.Find("com.a.lib")!;
        Assert.Equal(PackageSource.Local, local.Source);
        Assert.Equal(FolderState.Local, local.State);
        Assert.False(File.Exists(Path.Combine(Lib, ".gitignore")));
    }

    [Fact]
    public void AddFromDiskLeavesOutAProjectKeptInsideThePackage()
    {
        using var repo = new TempFolder();
        File.WriteAllText(repo["package.json"], """{"name":"com.a.repo","version":"1.0.0"}""");
        string project = Path.Combine(repo, "Samples", "Project");
        var layout = new PackageLayout(Path.Combine(project, "Packages"), Path.Combine(project, "Assets"), Path.Combine(project, "Library"));
        Directory.CreateDirectory(layout.AssetsFolder);
        using var manager = new PackageManager(layout, _host, new PackageCache(repo["cache"]));
        manager.Start();

        Run(manager.AddFromDisk(repo));

        Assert.True(File.Exists(Path.Combine(layout.FolderOf("com.a.repo"), "package.json")));
        Assert.False(Directory.Exists(Path.Combine(layout.FolderOf("com.a.repo"), "Samples", "Project")));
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
    public async Task UpdateBlockedByAFileInUseLeavesTheOldVersionWhole()
    {
        OnlyOnWindows();
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        Publish("com.a.lib", "2.1.0");
        string packageJson = Path.Combine(Lib, "package.json");

        using (new FileStream(CodeFile("com.a.lib"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await Fails(_manager.ChangeVersion("com.a.lib", "2.1.0"));

        Assert.True(File.Exists(packageJson));
        Assert.Contains("2.0.0", File.ReadAllText(packageJson));
        _manager.Reload();
        Assert.Equal(FolderState.Ok, StateOf("com.a.lib"));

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

        await Fails(_manager.Add("fake:com.a.other", "1.0.0"));

        Assert.Equal("fake:com.a.lib", _manager.Find("com.a.lib")!.Spec);
        Assert.Equal("class Code {}", File.ReadAllText(CodeFile("com.a.lib")));
    }

    [Fact]
    public async Task KeptInstalledVersionMustBeInsideTheNewDependentsRange()
    {
        _source.CombinesToHighest = true;
        Publish("com.a.lib", "1.0.0");
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        Publish("com.a.old", "1.0.0", Ranged("com.a.lib", "1.0.0"));

        await Fails(_manager.Add("fake:com.a.old", "1.0.0"));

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

    /// <summary>Checks that the status bar lists an operation while it runs, and not once it is done.</summary>
    [Fact]
    public async Task AnOperationIsABackgroundTaskUntilItIsDone()
    {
        _source.ResolveGate = new TaskCompletionSource();
        PackageOperation op = _manager.Add("fake:com.a.lib", "2.0.0");
        var tasks = new List<IBackgroundTask>();
        BackgroundTasks.CopyTo(tasks);
        Assert.Contains(op, tasks);

        _source.ResolveGate.SetResult();
        await op.Completion.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        BackgroundTasks.CopyTo(tasks);
        Assert.DoesNotContain(op, tasks);
    }

    [Theory]
    [InlineData("svn:thing", "svn")]
    [InlineData("fake:com.a.lib?secret", "refused")]
    [InlineData("zip:https://example.test/y.zip?apikey=1", "Add it again from an address without one")]
    public void AManifestEntryNoSourceTakesIsInvalidAndSaysWhy(string spec, string problem)
    {
        PackageSources.EnsureDefaults();
        _source.RefusedAddress = "secret";
        Directory.CreateDirectory(_layout.PackagesFolder);
        File.WriteAllText(_layout.ManifestPath, "{\"dependencies\":{\"com.x.y\":{\"source\":\"" + spec + "\",\"version\":\"1\"}}}");
        _manager.Reload();

        InstalledPackage p = _manager.Find("com.x.y")!;
        Assert.Equal(FolderState.Invalid, p.State);
        Assert.Contains(problem, p.Problem);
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
            Assert.False(Directory.Exists(Lib));
        }
        Run(add);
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
                Assert.Contains("build or script compile", (await Fails(_manager.Add("fake:com.a.lib", "2.0.0"))).Error);
            Assert.False(Directory.Exists(Lib));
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

        await Fails(_manager.Add("fake:com.a.lib", "2.0.0"));

        Assert.Equal(_layout.ManifestPath, _manager.LoadErrorFile);
        Assert.False(Directory.Exists(Lib));
    }

    [Theory]
    [InlineData("")]
    [InlineData("""{"version":1,"packages":{"com.a.lib":{"spec":null,"resolved":null,"addedFor":[null,"com.a.app"]}}}""")]
    public void AnEmptyLockOrOneWithNullsStillLoads(string text)
    {
        Directory.CreateDirectory(_layout.PackagesFolder);
        File.WriteAllText(_layout.LockPath, text);

        _manager.Reload();

        Assert.Null(_manager.LoadError);
        Assert.All(PackageLock.Load(_layout.LockPath).Packages.Values, p => Assert.Equal(["com.a.app"], p.AddedFor!));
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

    [Fact]
    public void ANeededPackageIsNotRemovedAndTheTopOfItsChainIsNamed()
    {
        Publish("com.a.top", "1.0.0", Dep("com.a.app", "1.0.0"));
        Run(_manager.Add("fake:com.a.top", "1.0.0"));

        PackageOperation op = _manager.Remove("com.a.lib");

        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Contains("com.a.app", op.Error);
        Assert.Equal(["com.a.top"], _manager.TopLevelDependentsOf("com.a.lib").Select(p => p.Name));
        Assert.True(File.Exists(CodeFile("com.a.lib")));
    }

    [Fact]
    public void ADependencyListedInOtherCaseInstallsUnderItsOwnName()
    {
        Publish("com.a.loud", "1.0.0", "\"COM.A.LIB\":{\"source\":\"fake:com.a.lib\",\"version\":\"2.0.0\"}");

        Run(_manager.Add("fake:com.a.loud", "1.0.0"));

        Assert.True(File.Exists(CodeFile("com.a.lib")));
        Assert.Equal(FolderState.Ok, StateOf("com.a.lib"));
        Assert.Equal("com.a.lib", PackageLock.Load(_layout.LockPath).Packages.Keys.Single(k => k != "com.a.loud"));
    }

    [Fact]
    public async Task AMissingPackageCannotBeMadeALocalCopy()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        PackageFiles.DeleteDirectory(Lib);
        _manager.Reload();

        await Fails(_manager.MakeLocalCopy("com.a.lib"));

        Assert.Equal(FolderState.Missing, StateOf("com.a.lib"));
    }

    [Fact]
    public void ALocalPackagesDependencyIsRestoredAndGoesWithIt()
    {
        string local = Directory.CreateDirectory(_layout.FolderOf("com.a.mine")).FullName;
        File.WriteAllText(Path.Combine(local, "package.json"), "{\"name\":\"com.a.mine\",\"dependencies\":{" + Dep("com.a.lib", "2.0.0") + "}}");
        _manager.Reload();
        Assert.Equal(FolderState.Missing, StateOf("com.a.lib"));

        Run(_manager.RestoreMissing());
        Assert.Equal(FolderState.Ok, StateOf("com.a.lib"));

        Run(_manager.Remove("com.a.mine"));
        Assert.Null(_manager.Find("com.a.lib"));
    }

    [Fact]
    public void ALocalFolderNotNamedAsAPackageStillGetsItsDependencies()
    {
        string folder = Directory.CreateDirectory(Path.Combine(_layout.PackagesFolder, "MyTools")).FullName;
        File.WriteAllText(Path.Combine(folder, "package.json"), "{\"name\":\"com.me.tools\",\"dependencies\":{" + Dep("com.a.lib", "2.0.0") + "}}");
        _manager.Reload();

        Assert.Equal(FolderState.Missing, _manager.Find("com.a.lib")?.State);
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
        Run(_manager.RestoreOnOpen()!);
        Assert.Empty(_manager.Packages);
    }

    // What a commit cut short by a crash leaves: its journal, the old folder set aside, and a new one moved in.
    private void Crash(bool committed)
    {
        var installer = new PackageInstaller(_layout, new PackageCache(Path.Combine(_root, "cache")), TestPackageHost.ImporterFor);
        var journal = new PackageInstaller.Journal { Aside = [new("com.a.lib", Keep: true)], Placed = ["com.a.lib"], Files = { ["packages-lock.json"] = File.ReadAllText(_layout.LockPath) } };
        installer.Begin(journal, []);
        installer.MoveAside("com.a.lib");
        Directory.CreateDirectory(Lib);
        File.WriteAllText(Path.Combine(Lib, "New.cs"), "class New {}");
        File.WriteAllText(_layout.LockPath, "{}");
        if (committed) installer.MarkCommitted(journal);
    }

    [Fact]
    public void StartingUndoesACommitACrashCutShort()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        string lockText = File.ReadAllText(_layout.LockPath);
        Crash(committed: false);

        using PackageManager other = StartAnother();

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
        await Fails(_manager.Remove("com.a.lib"));
        Directory.Delete(_layout.LockPath + ".tmp");

        using PackageManager other = StartAnother();

        Assert.Equal(lockText, File.ReadAllText(_layout.LockPath));
        Assert.Equal(FolderState.Ok, other.Find("com.a.lib")!.State);
    }

    [Fact]
    public void StartingFinishesACommitACrashCutShortOnceItsFilesWereWritten()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        File.WriteAllText(CodeFile("com.a.lib"), "class Edited {}");
        Crash(committed: true);

        using PackageManager other = StartAnother();

        Assert.Equal("{}", File.ReadAllText(_layout.LockPath));
        Assert.True(File.Exists(Path.Combine(Lib, "New.cs")));
        Assert.Contains(Directory.EnumerateFiles(_layout.BackupFolder, "Code.cs", SearchOption.AllDirectories), f => File.ReadAllText(f) == "class Edited {}");
        Assert.Empty(Directory.EnumerateDirectories(_layout.PackagesFolder, ".*"));
        Assert.False(File.Exists(_layout.JournalPath));
    }

    [Fact]
    public async Task ARenamedFileCountsAsAChange()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        await _manager.CheckAsync(TestContext.Current.CancellationToken);

        File.Move(CodeFile("com.a.lib"), Path.Combine(Lib, "Runtime", "Renamed.cs"));
        await _manager.CheckAsync(TestContext.Current.CancellationToken);

        Assert.True(_manager.StatusOf("com.a.lib").Modified);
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

        Run(op);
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

    // lib 2.0.0 is pinned by the manifest, or by an installed dependent whose folder is missing: a new dependent can't move it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewDependentDoesNotMoveAPin(bool heldByMissingDependent)
    {
        PublishLib3();
        Publish("com.a.other", "1.0.0", Dep("com.a.lib", "3.0.0"));
        if (heldByMissingDependent)
        {
            Run(_manager.Add("fake:com.a.app", "1.0.0"));
            PackageFiles.DeleteDirectory(_layout.FolderOf("com.a.app"));
            _manager.Reload();
        }
        else Run(_manager.Add("fake:com.a.lib", "2.0.0"));

        await Fails(_manager.Add("fake:com.a.other", "1.0.0"));

        Assert.Equal("2.0.0", Locked("com.a.lib").Version);
        if (!heldByMissingDependent) Assert.Equal("2.0.0", ProjectManifest.Load(_layout.ManifestPath).Dependencies["com.a.lib"].Version);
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
    public async Task AFailedDropAfterAGoodInstallIsAWarning()
    {
        OnlyOnWindows();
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
    public void AFailedDropKeepsTheReleaseAndWarnsOfABrokenRange()
    {
        OnlyOnWindows();
        _source.CombinesToHighest = true;
        Publish("com.a.z", "1.0.0");
        Publish("com.a.z", "2.0.0");
        Publish("com.a.y", "1.0.0", Ranged("com.a.z", "1.0.0"));
        Publish("com.a.x", "1.0.0", Dep("com.a.y", "1.0.0") + "," + Dep("com.a.z", "1.0.0"));
        Publish("com.a.x", "2.0.0", Dep("com.a.z", "2.0.0"));
        Run(_manager.Add("fake:com.a.x", "1.0.0"));

        PackageOperation op;
        using (File.Open(CodeFile("com.a.y"), FileMode.Open, FileAccess.Read, FileShare.None))
            op = Run(_manager.ChangeVersion("com.a.x", "2.0.0"));

        Assert.Empty(Locked("com.a.y").AddedFor ?? []);
        Assert.Contains(op.Warnings, w => w.Contains("com.a.y") && w.Contains("com.a.z"));
    }

    // A restore by hand drops what the old version needed; an automatic one leaves it installed but no longer needed.
    [Theory]
    [InlineData(OperationOrigin.User)]
    [InlineData(OperationOrigin.OnOpen)]
    public void ARestoreThatResolvesAgainLeavesWhatTheOldVersionNeeded(OperationOrigin origin)
    {
        PublishXWithDroppedY();
        Run(_manager.Add("fake:com.a.x", "1.0.0"));
        EditManifest(m => m.Dependencies["com.a.x"] = m.Dependencies["com.a.x"] with { Version = "2.0.0" });

        Run(_manager.RestoreMissing(origin: origin));

        Assert.Equal("2.0.0", _manager.Find("com.a.x")!.Version);
        bool automatic = origin == OperationOrigin.OnOpen;
        Assert.Equal(automatic, File.Exists(CodeFile("com.a.y")));
        if (automatic) Assert.Empty(Locked("com.a.y").AddedFor ?? []);
        else Assert.False(PackageLock.Load(_layout.LockPath).Packages.ContainsKey("com.a.y"));
    }

    [Fact]
    public async Task AnEditIsFoundWhenTheLockHashDiffersFromTheMarker()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        EditLock(l => l.Packages["com.a.lib"].ContentHash = "other");
        File.WriteAllText(CodeFile("com.a.lib"), "edited");

        await _manager.CheckAsync(TestContext.Current.CancellationToken);

        Assert.Equal(FolderState.Modified, StateOf("com.a.lib"));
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
        PackageFiles.DeleteDirectory(Lib);

        EditLock(l => l.Packages.Remove("com.a.lib"));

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
    public async Task ClosingWhileARemovedPackageImportsCancelsTheOperation()
    {
        PublishXWithDroppedY();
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

        Assert.Equal(FolderState.Ok, StateOf("com.a.lib"));
    }

    [Fact]
    public async Task ChangingAVersionOutsideALocalPackagesRangeIsRefused()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        string mine = Directory.CreateDirectory(Path.Combine(_layout.PackagesFolder, "com.a.mine")).FullName;
        File.WriteAllText(Path.Combine(mine, "package.json"), "{\"name\":\"com.a.mine\",\"version\":\"1.0.0\",\"dependencies\":{" + Ranged("com.a.lib", "2.0.0") + "}}");
        _manager.Reload();
        Publish("com.a.lib", "3.0.0");

        await Fails(_manager.ChangeVersion("com.a.lib", "3.0.0"));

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

        Assert.Equal(FolderState.NeedsRestore, StateOf("com.a.lib"));
    }

    [Fact]
    public void ARemovedLocalPackageDoesNotComeBackWhenItsFilesWereNotBackedUp()
    {
        Run(_manager.CreateLocal(new NewPackageOptions("com.me.mine", "Mine", WithAssemblies: false)));
        Directory.CreateDirectory(_layout.LibraryFolder);
        File.WriteAllText(_layout.BackupFolder, "in the way");
        try { Run(_manager.Remove("com.me.mine")); }
        finally { File.Delete(_layout.BackupFolder); }

        using PackageManager other = StartAnother();

        Assert.Null(other.Find("com.me.mine"));
        Assert.False(Directory.Exists(_layout.FolderOf("com.me.mine")));
        Assert.NotEmpty(Directory.EnumerateFiles(_layout.BackupFolder, "package.json", SearchOption.AllDirectories));
    }

    [Fact]
    public void AManifestThatWasInUseIsReadAgainOnTheNextCheck()
    {
        OnlyOnWindows();
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        _manager.Check();
        File.SetLastWriteTimeUtc(_layout.ManifestPath, DateTime.UtcNow.AddMinutes(1));

        using (File.Open(_layout.ManifestPath, FileMode.Open, FileAccess.Read, FileShare.None))
            _manager.Check();
        Assert.Equal(PackageBlock.Unreadable, _manager.Block);
        _manager.Check();

        Assert.Equal(PackageBlock.None, _manager.Block);
        Assert.Equal(FolderState.Ok, StateOf("com.a.lib"));
    }

    [Fact]
    public void ALockEntryWhoseFolderIsGoneCanStillBeRemoved()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        PackageFiles.DeleteDirectory(Lib);
        EditManifest(m => m.Dependencies.Remove("com.a.lib"));
        EditLock(l => l.Packages["com.a.lib"].AddedFor = []);

        Assert.Equal(FolderState.Unlisted, _manager.Find("com.a.lib")?.State);
        Run(_manager.Remove("com.a.lib"));

        Assert.False(PackageLock.Load(_layout.LockPath).Packages.ContainsKey("com.a.lib"));
    }

    [Fact]
    public void AnOrphanedFolderDoesNotStopAnInstall()
    {
        Publish("com.a.ranged", "1.0.0", Ranged("com.a.lib", "2.0.0"));
        PublishLib3();
        Run(_manager.Add("fake:com.a.ranged", "1.0.0"));
        new PackageLock().Save(_layout.LockPath);
        PackageFiles.DeleteDirectory(Lib);
        EditManifest(m => m.Dependencies.Remove("com.a.ranged"));
        Assert.Equal(FolderState.Unlisted, StateOf("com.a.ranged"));

        Run(_manager.Add("fake:com.a.lib", "3.0.0"));

        Assert.Equal("3.0.0", Locked("com.a.lib").Version);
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
        EditLock(l => l.Packages["com.x.dep"] = new PackageLockEntry { Spec = "nuget:com.x.dep", Resolved = "1.0.0", AddedFor = ["com.a.left"] });

        PackageOperation op;
        using (SwitchOff("nuget")) op = await RepinAppAutomaticallyAsync("com.a.left", "fake:com.a.left");

        Assert.DoesNotContain(op.Warnings, w => w.Contains("could not be removed"));
    }

    // Moves com.a.app to 2.0.0 by an automatic restore, which leaves leftover, held only by com.a.app, installed.
    private async Task<PackageOperation> RepinAppAutomaticallyAsync(string leftover, string spec)
    {
        EditLock(l => l.Packages[leftover] = new PackageLockEntry { Spec = spec, Resolved = "x@1", AddedFor = ["com.a.app"] });
        EditManifest(m => m.Dependencies["com.a.app"] = m.Dependencies["com.a.app"] with { Version = "2.0.0" });

        PackageOperation op = _manager.RestoreMissing("com.a.app", OperationOrigin.OnOpen);
        await op.Completion;
        Assert.True(op.State == PackageOperationState.Succeeded, op.Error);
        Assert.Equal("2.0.0", Locked("com.a.app").Version);
        return op;
    }

    [Fact]
    public void ACacheIndexThatCannotBeDeletedDoesNotFailTheInstall()
    {
        OnlyOnWindows();
        PublishLib3();
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        string index = Path.Combine(_root, "cache", "index", "stale.idx");
        File.WriteAllText(index, "not a hash");
        File.SetAttributes(index, FileAttributes.ReadOnly);
        try { Run(_manager.ChangeVersion("com.a.lib", "3.0.0")); }
        finally { File.SetAttributes(index, FileAttributes.Normal); }

        Assert.Equal("3.0.0", Locked("com.a.lib").Version);
    }

    [Fact]
    public void AnEmptiedPackageFolderIsRestored()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        foreach (string file in Directory.GetFiles(Lib, "*", SearchOption.AllDirectories)) File.Delete(file);
        _manager.Reload();

        Run(_manager.RestoreMissing());

        Assert.Equal(FolderState.Ok, StateOf("com.a.lib"));
    }

    // Files made by another converter hash differently, so only an archive hash could check them.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALockEntryWithNothingToCheckAgainstIsNotRestored(bool otherConverter)
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        Directory.Delete(Lib, true);
        EditLock(l =>
        {
            PackageLockEntry entry = l.Packages["com.a.lib"];
            entry.ArchiveHash = null;
            if (otherConverter) entry.Converter = 0;
            else entry.ContentHash = null;
        });

        PackageOperation op = await Fails(_manager.RestoreMissing());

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
        Publish("com.a.app", "2.0.0", Dep("com.a.lib", "3.0.0"));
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

        Assert.Equal(FolderState.NeedsRestore, StateOf("com.a.app"));
        Assert.Equal(FolderState.NeedsRestore, StateOf("com.a.lib"));
        Assert.Equal(["com.a.app"], _manager.Find("com.a.lib")!.AddedFor);

        Run(_manager.RestoreMissing());

        Assert.Equal("3.0.0", _manager.Find("com.a.lib")!.Version);
        Assert.Equal(FolderState.Ok, StateOf("com.a.app"));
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
        Assert.True(Directory.Exists(Lib));
    }

    // A package an automatic restore left installed still compiles, so what it needs stays when its old dependent goes.
    [Fact]
    public void ALeftoverKeepsWhatItNeeds()
    {
        Publish("com.a.leaf", "1.0.0");
        Publish("com.a.mid", "1.0.0", Dep("com.a.leaf", "1.0.0"));
        Publish("com.a.top", "1.0.0", Dep("com.a.mid", "1.0.0"));
        Publish("com.a.top", "2.0.0");
        Run(_manager.Add("fake:com.a.top", "1.0.0"));
        File.WriteAllText(_layout.ManifestPath, File.ReadAllText(_layout.ManifestPath).Replace("\"1.0.0\"", "\"2.0.0\""));
        _manager.Reload();
        Run(_manager.RestoreMissing(origin: OperationOrigin.OnOpen));
        Assert.Equal(FolderState.Unlisted, StateOf("com.a.mid"));

        Run(_manager.Remove("com.a.top"));

        Assert.True(Directory.Exists(_layout.FolderOf("com.a.leaf")));
    }

    [Fact]
    public void RemoveOrphans_RemovesDependenciesNothingListedNeeds()
    {
        Publish("com.a.leaf", "1.0.0");
        Publish("com.a.mid", "1.0.0", Dep("com.a.leaf", "1.0.0"));
        Publish("com.a.top", "1.0.0", Dep("com.a.mid", "1.0.0"));
        Publish("com.a.top", "2.0.0");
        Run(_manager.Add("fake:com.a.top", "1.0.0"));
        File.WriteAllText(_layout.ManifestPath, File.ReadAllText(_layout.ManifestPath).Replace("\"1.0.0\"", "\"2.0.0\""));
        _manager.Reload();
        Run(_manager.RestoreMissing(origin: OperationOrigin.OnOpen));

        Run(_manager.RemoveOrphans(OperationOrigin.OnOpen)!);

        Assert.False(Directory.Exists(_layout.FolderOf("com.a.mid")));
        Assert.False(Directory.Exists(_layout.FolderOf("com.a.leaf")));
        Assert.True(Directory.Exists(_layout.FolderOf("com.a.top")));
    }
}
