// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

[Collection("Packages")]
public class PackageInstallerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "prowl-install-" + Guid.NewGuid().ToString("N"));
    private readonly FakePackageSource _source = new();
    private readonly PackageLayout _layout;
    private readonly PackageInstaller _installer;

    public PackageInstallerTests()
    {
        PackageSources.Register(_source);
        _layout = new PackageLayout(Path.Combine(_root, "Packages"), Path.Combine(_root, "Assets"), Path.Combine(_root, "Library"));
        Directory.CreateDirectory(_layout.AssetsFolder);
        _installer = new PackageInstaller(_layout, new PackageCache(Path.Combine(_root, "cache")), TestPackageHost.ImporterFor);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private void Publish(string name, string version, Dictionary<string, string>? extra = null)
    {
        var files = new Dictionary<string, string>
        {
            ["package.json"] = $"{{\"name\":\"{name}\",\"version\":\"{version}\"}}",
            ["Runtime/Thing.cs"] = "class Thing {}",
        };
        foreach (var kv in extra ?? []) files[kv.Key] = kv.Value;
        _source.Publish(name, version, files);
    }

    private async Task<IReadOnlyList<PlannedPackage>> Plan(string name, string version)
        => await new PackageResolver(_installer).ResolveAsync(
            new Dictionary<string, PackageDependency> { [name] = new("fake:" + name, version) }, default);

    private void Commit(IReadOnlyList<PlannedPackage> plan, PackageLayout? layout = null, PackageInstaller? installer = null)
    {
        using var manager = new PackageManager(layout ?? _layout, new TestPackageHost(), new PackageCache(Path.Combine(_root, "cache")));
        var tx = new PackageTransaction(manager, installer ?? _installer);
        tx.Install(plan, listed: true, TestContext.Current.CancellationToken);
        tx.Commit();
    }

    [Fact]
    public async Task InstallWritesFolderMarkerLockAndGuids()
    {
        Publish("com.a.tool", "1.0.0", new() { ["Runtime/Icon.png"] = "png" });
        Commit(await Plan("com.a.tool", "1.0.0"));

        string folder = _layout.FolderOf("com.a.tool");
        Assert.True(File.Exists(Path.Combine(folder, "Runtime", "Icon.png.meta")));
        Assert.False(File.Exists(Path.Combine(folder, "package.json.meta")));
        Assert.False(File.Exists(Path.Combine(folder, "Runtime.meta")));
        Assert.False(File.Exists(Path.Combine(folder, "Runtime", "Thing.cs.meta")));
        Assert.True(File.Exists(Path.Combine(folder, FolderLock.FileName)));
        Assert.Equal("1.0.0", PackageLock.Load(_layout.LockPath).Packages["com.a.tool"].Pin);
        Assert.Contains("com.a.tool", ProjectManifest.Load(_layout.ManifestPath).Dependencies.Keys);
        Assert.Empty(Directory.GetDirectories(_layout.StagingFolder));
    }

    [Fact]
    public async Task GuidSharedWithProjectAssetStopsTheInstallAndWritesNothing()
    {
        Guid shared = Guid.NewGuid();
        string assetMeta = Path.Combine(_layout.AssetsFolder, "Copy.txt.meta");
        MetaFile.Write(assetMeta, new MetaFileData { Guid = shared, ImporterType = "DefaultImporter", ImporterVersion = 1 });
        Publish("com.a.tool", "1.0.0", new() { ["Runtime/Thing.txt.meta"] = File.ReadAllText(assetMeta) });

        var ex = Assert.Throws<PackageException>(() => Commit(Plan("com.a.tool", "1.0.0").Result));
        Assert.Contains("same GUID", ex.Message);
        Assert.False(Directory.Exists(_layout.FolderOf("com.a.tool")));
        Assert.False(File.Exists(_layout.LockPath));
    }

    [Fact]
    public async Task AStagedPackageOnAnotherDriveIsPlacedEvenIfItsStagingCannotBeDeleted()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Needs a second fixed drive, as Windows has.");
        string tempDrive = Path.GetPathRoot(_root)!;
        DriveInfo? other = DriveInfo.GetDrives().FirstOrDefault(d => d.IsReady && d.DriveType == DriveType.Fixed
            && !d.RootDirectory.FullName.Equals(tempDrive, StringComparison.OrdinalIgnoreCase));
        Assert.SkipWhen(other == null, "There is no second fixed drive.");
        string library = Path.Combine(other!.RootDirectory.FullName, "prowl-install-" + Guid.NewGuid().ToString("N"));
        try
        {
            var layout = new PackageLayout(_layout.PackagesFolder, _layout.AssetsFolder, library);
            var installer = new PackageInstaller(layout, new PackageCache(Path.Combine(library, "cache")), TestPackageHost.ImporterFor);
            Publish("com.a.tool", "1.0.0");
            IReadOnlyList<PlannedPackage> plan = await new PackageResolver(installer).ResolveAsync(
                new Dictionary<string, PackageDependency> { ["com.a.tool"] = new("fake:com.a.tool", "1.0.0") }, TestContext.Current.CancellationToken);

            using (File.Open(Path.Combine(plan[0].Staged.Folder, "package.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
                Commit(plan, layout, installer);

            Assert.True(File.Exists(Path.Combine(layout.FolderOf("com.a.tool"), "package.json")));
            Assert.True(PackageLock.Load(layout.LockPath).Packages.ContainsKey("com.a.tool"));
        }
        finally { if (Directory.Exists(library)) PackageFiles.DeleteDirectory(library); }
    }
}
