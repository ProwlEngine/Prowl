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
    public void EditedFileShowsAsModifiedAndDiscardPutsItBackWithABackup()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        File.WriteAllText(CodeFile("com.a.lib"), "edited");
        _manager.RefreshModifiedAsync().GetAwaiter().GetResult();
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
    public void SwitchedOffSourceThrowsIsInvalidAndSkippedByRestore()
    {
        Run(_manager.Add("fake:com.a.lib", "2.0.0"));
        Directory.Delete(_layout.FolderOf("com.a.lib"), true);
        PackageSources.Providers.Enabled.Remove("fake");
        try
        {
            var ex = Assert.Throws<PackageException>(() => PackageSources.For("fake:x"));
            Assert.Contains("switched off", ex.Message);

            _manager.Reload();
            Assert.Equal(FolderState.Invalid, _manager.Find("com.a.lib")!.State);
            Run(_manager.RestoreMissing());
            Assert.False(Directory.Exists(_layout.FolderOf("com.a.lib")));
        }
        finally { PackageSources.Providers.Enabled.Add("fake"); }
    }
}
