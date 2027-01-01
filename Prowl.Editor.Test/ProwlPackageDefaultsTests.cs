// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Diagnostics;
using System.Reflection;

using Prowl.Editor.Build;
using Prowl.Editor.Packages;
using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Scripting;
using Prowl.Editor.Projects.Settings;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>The repository's own default packages, bundled as an editor carries them and used by a new project.</summary>
[Trait("Category", "Packages")]
public class ProwlPackageDefaultsTests : EditorTestHarness, IClassFixture<ProwlPackageDefaultsTests.SharedBundle>
{
    /// <summary>A copy of the repository's packages and the bundle made from it. Every test reads them, so none may write to them.</summary>
    public sealed class SharedBundle : IDisposable
    {
        private readonly TempFolder _temp = new();
        internal PackageLibraries? Libraries { get; } = PackageLibraries.Load(new PackageRepo(RepoPaths.Root));
        internal PackageRepo Repo { get; }
        internal string Folder => _temp["bundle"];

        public SharedBundle()
        {
            Repo = CopyRepo(_temp["repo"], RepoPaths.Root);
            Bundler.Bundle(Repo, Folder, requireReleased: false, Libraries);
        }

        public void Dispose() => _temp.Dispose();
    }

    private readonly TempFolder _temp = new();
    private readonly SharedBundle _shared;
    private readonly PackageRepo _repo;
    private readonly BundleIndex _bundle;
    private readonly PackageLibraries? _libraries;

    public ProwlPackageDefaultsTests(SharedBundle shared)
    {
        EditorRegistries.Initialize();
        EditorRegistries.OnProjectOpened();
        _shared = shared;
        _repo = shared.Repo;
        _libraries = shared.Libraries;
        BundledPackages.Use(BundledPackages.Load(shared.Folder));
        _bundle = BundledPackages.Current!.Index;
    }

    // Outside git no package counts as released, whatever tags this checkout has.
    private static PackageRepo CopyRepo(string root, string from)
    {
        PackageFiles.CopyDirectory(Path.Combine(from, "Packages"), Path.Combine(root, "Packages"), cancel: TestContext.Current.CancellationToken);
        File.Copy(Path.Combine(from, "Directory.Build.props"), Path.Combine(root, "Directory.Build.props"));
        return new PackageRepo(root);
    }

    public override void Dispose()
    {
        PackageManager.Detach();
        PackageSources.Register(new ProwlSource());
        PackageSources.Register(new NuGetSource());
        BundledPackages.Use(null);
        _temp.Dispose();
        base.Dispose();
    }

    // With only, the project lists just that one of the defaults, as installing all of them takes seconds.
    private (Project, PackageManager) NewProject(HttpStub network, string? only = null)
    {
        Project project = Project.Create(_temp["projects"], "Defaults");
        if (only != null)
        {
            string manifestPath = Path.Combine(project.PackagesPath, "manifest.json");
            ProjectManifest manifest = ProjectManifest.Load(manifestPath);
            foreach (string name in manifest.Dependencies.Keys.Where(n => n != only).ToList()) manifest.Dependencies.Remove(name);
            Assert.Single(manifest.Dependencies);
            manifest.Save(manifestPath);
        }
        PackageManager manager = PackageManager.Attach(project, new TestPackageHost(), _temp["cache"]);
        PackageSources.Register(new ProwlSource(network));
        PackageSources.Register(new NuGetSource(new NuGetClient(handler: network)));
        return (project, manager);
    }

    [Fact]
    public void NewProject_RestoresDefaultsOffline_AndCompilesAgainstThem()
    {
        var offline = HttpStub.ByUrl(_ => null);
        (Project project, PackageManager manager) = NewProject(offline);

        PackageTestBed.Run(manager.RestoreMissing());

        Assert.Empty(offline.Asked);
        Assert.All(_bundle.Packages.Where(p => p.NewProjects), p => Assert.True(File.Exists(Path.Combine(project.PackagesPath, p.Name, "package.json")), p.Name));
        File.WriteAllText(Path.Combine(project.AssetsPath, "Sail.cs"),
            "public class Sail : Prowl.Runtime.Component { public Prowl.Runtime.Rendering.Ocean Sea; }");
        ScriptCompiler.CompileResult result = ScriptCompiler.CompileAll(project);
        Assert.True(result.Success, result.Errors);
        Assert.True(EditorOnlyPackages.Read(project).Contains("prowl.input-editor"));
    }

    [Theory]
    [InlineData("4.0.0", "4.0.0.2")]
    [InlineData("4.1.0", "4.1.0")]
    public void Hotfix_CountsOnlyForItsOwnEngine(string engine, string expected)
        => Assert.Equal(expected, PackageInfo.Parse("""{ "name": "prowl.x", "hotfix": "4.0.0.2" }""", engine).Version);

    [Theory]
    [InlineData("4.1.3", true)]
    [InlineData("4.2.0-preview.1", false)]
    public void UndeclaredEngine_IsThePackagesOwnMinorVersion(string engine, bool supported)
        => Assert.Equal(supported, SemRange.Allows(PackageInfo.Parse("""{ "name": "prowl.x" }""", "4.1.0-preview.1").Engine, engine));

    [Fact]
    public void DeclaredEngine_CanLeaveOutAVersion()
    {
        string range = PackageInfo.Parse("""{ "name": "prowl.x", "prowl": { "engine": ">=4.0.0 <4.2.0 !=4.1.0" } }""", "4.1.1").Engine;
        Assert.False(SemRange.Allows(range, "4.1.0"));
        Assert.True(SemRange.Allows(range, "4.1.1"));
    }

    [Fact]
    public void SourceEditor_UsesItsOwnPackages_AndLeavesTheLock()
    {
        (Project project, PackageManager manager) = NewProject(HttpStub.ByUrl(_ => null), only: "prowl.ocean");
        PackageTestBed.Run(manager.RestoreMissing());
        string lockPath = Path.Combine(project.PackagesPath, "packages-lock.json");
        string locked = File.ReadAllText(lockPath);
        string ocean = Path.Combine(project.PackagesPath, "prowl.ocean", "Edited.cs");

        // As the repository's package looks to the editor rebuilt after an edit.
        PackageRepo repo = CopyRepo(_temp["repo"], _repo.Root);
        File.WriteAllText(Path.Combine(repo.PackagesPath, "prowl.ocean", "Edited.cs"), "// edited");
        Bundler.Bundle(repo, _temp["bundle2"], requireReleased: false, _libraries);
        BundledPackages.Use(BundledPackages.Load(_temp["bundle2"]));
        PackageManager.Detach();
        // An empty cache, as on a machine that never had the locked build.
        manager = PackageManager.Attach(project, new TestPackageHost(), _temp["cache2"]);
        PackageTestBed.Run(manager.RestoreOnOpen()!);

        Assert.True(File.Exists(ocean));
        Assert.Equal(FolderState.Ok, manager.Find("prowl.ocean")!.State);
        Assert.Equal(locked, File.ReadAllText(lockPath));
    }

    // Stand-ins for the compiled dlls, so a rebuilt editor can be told from the one before it.
    private string UseBundle(string name, string dlls)
    {
        string assemblies = _temp["dlls-" + name];
        Directory.CreateDirectory(assemblies);
        foreach (string asmdef in Directory.EnumerateFiles(_repo.PackagesPath, "*.asmdef", SearchOption.AllDirectories))
            File.WriteAllText(Path.Combine(assemblies, AssemblyDefinition.ReadFromFile(asmdef).Name + ".dll"), dlls);
        Bundler.Bundle(_repo, _temp[name], requireReleased: false, _libraries, assemblies);
        BundledPackages.Use(BundledPackages.Load(_temp[name]));
        return name;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RebuiltEditor_ReplacesTheDllsInPlace_UnlessThePackageWasEdited(bool edited)
    {
        UseBundle("first", "one");
        (Project project, PackageManager manager) = NewProject(HttpStub.ByUrl(_ => null), only: "prowl.ocean");
        PackageTestBed.Run(manager.RestoreMissing());
        string dll = Path.Combine(project.PackagesPath, "prowl.ocean", "Runtime", "Prowl.Ocean.dll");
        Assert.Equal("one", File.ReadAllText(dll));
        if (edited) File.WriteAllText(Path.Combine(project.PackagesPath, "prowl.ocean", "Runtime", "Mine.cs"), "// mine");

        UseBundle("second", "two");
        PackageManager.Detach();
        manager = PackageManager.Attach(project, new TestPackageHost(), _temp["cache2"]);
        PackageTestBed.Run(manager.RefreshBuilds()!);
        manager.Check();

        Assert.Equal(edited ? "one" : "two", File.ReadAllText(dll));
        Assert.Equal(edited ? FolderState.Modified : FolderState.Ok, manager.Find("prowl.ocean")!.State);
        Assert.Null(manager.RefreshBuilds());
    }

    [Fact]
    public void ReleasedEditor_ReplacesASourceBuild()
    {
        (Project project, PackageManager manager) = NewProject(HttpStub.ByUrl(_ => null));
        PackageTestBed.Run(manager.RestoreMissing());

        string bundle = _temp["bundle"];
        PackageFiles.CopyDirectory(_shared.Folder, bundle, cancel: TestContext.Current.CancellationToken);
        BundleIndex released = BundledPackages.Load(bundle)!.Index;
        released.FromSource = false;
        foreach (BundleEntry entry in released.Packages)
        {
            RepoPackage package = _repo.Packages().Single(p => p.Info.Name == entry.Name);
            entry.Version = package.Info.Version;
            File.WriteAllBytes(Path.Combine(bundle, entry.Archive), Packer.Pack(package, libraries: _libraries).Archive);
        }
        File.WriteAllText(Path.Combine(bundle, BundleIndex.FileName), IndexJson.Write(released));
        BundledPackages.Use(BundledPackages.Load(bundle));
        PackageManager.Detach();
        manager = PackageManager.Attach(project, new TestPackageHost(), _temp["cache"]);
        PackageTestBed.Run(manager.RestoreOnOpen()!);

        Assert.All(manager.Packages.Where(p => p.SourceScheme == "prowl"), p => Assert.Equal((FolderState.Ok, _bundle.Engine), (p.State, p.Resolved)));
    }

    [Fact]
    public async Task VersionThatMustBeDownloaded_SaysWhenThereIsNoConnection()
    {
        var source = new ProwlSource(new HttpStub((_, _) => throw new HttpRequestException("no route")));
        PackageException error = await Assert.ThrowsAsync<PackageException>(() => source.FetchAsync(
            new ResolvedPackage("prowl", "prowl:prowl.ocean", "4.0.0", "4.0.0"), Stream.Null, null, TestContext.Current.CancellationToken));
        Assert.Contains("there is no connection", error.Message);
        Assert.Contains(_bundle.Find("prowl.ocean")!.Version, error.Message);
    }

    [Fact]
    public async Task ReleasedUpdate_KeepsTheRange_AndRemovalSticks()
    {
        RepoPackage ocean = _repo.Packages().Single(p => p.Info.Name == "prowl.ocean");
        string hotfix = _bundle.Engine + ".1";
        byte[] release = Packer.Pack(ocean, hotfix).Archive;
        string index = IndexJson.Write(new ReleaseIndex
        {
            Packages = new() { ["prowl.ocean"] = [new ReleaseEntry { Version = hotfix, ArchiveHash = Packer.Hash(release) }] },
        });
        (Project project, PackageManager manager) = NewProject(HttpStub.ByUrl(url =>
            url.EndsWith("index.json", StringComparison.Ordinal) ? HttpStub.Json(index) : url.EndsWith($"prowl.ocean-{hotfix}.zip", StringComparison.Ordinal) ? HttpStub.Bytes(release) : null), only: "prowl.ocean");
        PackageTestBed.Run(manager.RestoreMissing());

        await manager.CheckForUpdatesAsync(cancel: TestContext.Current.CancellationToken);
        Assert.True(manager.StatusOf("prowl.ocean").UpdateAvailable);
        PackageTestBed.Run(manager.Update("prowl.ocean", hotfix));
        Assert.False(manager.StatusOf("prowl.ocean").UpdateAvailable);

        string manifestPath = Path.Combine(project.PackagesPath, "manifest.json");
        PackageDependency entry = ProjectManifest.Load(manifestPath).Dependencies["prowl.ocean"];
        Assert.Null(entry.Version);
        Assert.Equal("^" + _bundle.Engine, entry.Range);
        Assert.Equal(hotfix, manager.Find("prowl.ocean")!.Version);

        PackageTestBed.Run(manager.Remove("prowl.ocean"));
        BundledPackages.Current!.OfferDefaults(project);
        Assert.DoesNotContain("prowl.ocean", ProjectManifest.Load(manifestPath).Dependencies.Keys);
        Assert.Contains("prowl.ocean", ProjectManifest.Load(manifestPath).RemovedDefaults);
    }

    [Fact]
    public async Task Catalog_ListsInstalledAndAvailableDefaults_Offline()
    {
        var offline = HttpStub.ByUrl(_ => null);
        (Project project, PackageManager manager) = NewProject(offline, only: "prowl.ocean");
        PackageTestBed.Run(manager.RestoreMissing());

        IReadOnlyList<CatalogEntry> all = await manager.SearchAsync("prowl", "", false, 0, int.MaxValue, TestContext.Current.CancellationToken);
        Assert.Equal(_bundle.Packages.Select(p => "prowl:" + p.Name).Order(), all.Select(e => e.Spec).Order());
        CatalogEntry xr = Assert.Single(await manager.SearchAsync("prowl", "OpenXR", false, 0, int.MaxValue, TestContext.Current.CancellationToken));
        Assert.Equal(("prowl:prowl.xr", "XR"), (xr.Spec, xr.Title));

        PackageTestBed.Run(manager.Add(xr.Spec));
        PackageDependency added = ProjectManifest.Load(Path.Combine(project.PackagesPath, "manifest.json")).Dependencies["prowl.xr"];
        Assert.Equal((null, BundledPackages.RangeFrom(xr.LatestVersion)), (added.Version, added.Range));
        Assert.Empty(offline.Asked);
    }

    // prowl.a needs prowl.b, and each version of either works only with the other of its own minor version.
    private BundledPackages Pair(string version, string? engine = null)
    {
        string root = _temp["pair-" + version];
        var index = new BundleIndex { Engine = version };
        foreach (string name in (string[])["prowl.a", "prowl.b"])
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            string needs = name == "prowl.a" ? "\"prowl.b\": { \"source\": \"prowl:\" }" : "";
            string json = $"{{ \"name\": \"{name}\", \"dependencies\": {{ {needs} }}, \"prowl\": {{ \"kind\": \"runtime\" }} }}";
            File.WriteAllText(Path.Combine(folder, "package.json"), json);
            PackageInfo info = PackageInfo.Parse(json, version);
            if (engine != null) info = info with { Engine = engine };
            File.WriteAllBytes(Path.Combine(root, name + ".zip"), Packer.Pack(new RepoPackage(folder, name, info)).Archive);
            index.Packages.Add(new BundleEntry { Name = name, Version = version, Engine = info.Engine, Archive = name + ".zip" });
        }
        File.WriteAllText(Path.Combine(root, BundleIndex.FileName), IndexJson.Write(index));
        return BundledPackages.Load(root)!;
    }

    [Theory]
    [InlineData("prowl.a", true)]
    [InlineData("prowl.b", true)]
    [InlineData("prowl.a", false)]
    public void PackagesThatNeedEachOther_UpdateTogether(string updated, bool bothListed)
    {
        BundledPackages.Use(Pair("4.0.0", engine: ">=1.0.0"));
        (Project project, PackageManager manager) = NewProject(HttpStub.ByUrl(_ => null));
        if (!bothListed) PackageTestBed.Run(manager.Remove("prowl.b"));
        if (!bothListed) PackageTestBed.Run(manager.RestoreMissing());
        PackageTestBed.Run(manager.RestoreMissing());

        BundledPackages.Use(Pair(_bundle.Engine));
        manager.Reload();
        PackageTestBed.Run(manager.Update(updated, _bundle.Engine));

        Assert.All(manager.Packages, p => Assert.Equal((FolderState.Ok, _bundle.Engine, null), (p.State, p.Resolved, p.Pin)));
        Assert.Equal(2, manager.Packages.Count);
        var listed = ProjectManifest.Load(Path.Combine(project.PackagesPath, "manifest.json")).Dependencies;
        Assert.Equal(bothListed, listed.ContainsKey("prowl.b"));
    }

    [Fact]
    public void StayingOnAVersion_KeepsTheRange_AndItsFiles()
    {
        BundledPackages.Use(Pair(_bundle.Engine));
        (Project project, PackageManager manager) = NewProject(HttpStub.ByUrl(_ => null));
        PackageTestBed.Run(manager.RestoreMissing());
        string edited = Path.Combine(project.PackagesPath, "prowl.a", "mine.txt");
        File.WriteAllText(edited, "kept");
        (string?, string?, string?, bool) State()
        {
            PackageDependency listed = ProjectManifest.Load(Path.Combine(project.PackagesPath, "manifest.json")).Dependencies["prowl.a"];
            InstalledPackage package = manager.Find("prowl.a")!;
            return (listed.Version, listed.Range, package.Pin, package.State is FolderState.Ok or FolderState.Modified && File.Exists(edited));
        }

        PackageTestBed.Run(manager.SetPinned("prowl.a", true));
        Assert.Equal((_bundle.Engine, "^" + _bundle.Engine, _bundle.Engine, true), State());
        PackageTestBed.Run(manager.SetPinned("prowl.a", false));
        Assert.Equal((null, "^" + _bundle.Engine, null, true), State());
    }

    [Fact]
    public void NoLongerStayingOnAnOldEnginesVersion_MovesToThisEngines()
    {
        BundledPackages.Use(Pair("4.0.0", engine: ">=1.0.0"));
        (Project project, PackageManager manager) = NewProject(HttpStub.ByUrl(_ => null));
        PackageTestBed.Run(manager.RestoreMissing());
        PackageTestBed.Run(manager.SetPinned("prowl.b", true));
        string json = Path.Combine(project.PackagesPath, "prowl.b", "package.json");
        File.WriteAllText(json, File.ReadAllText(json).Replace(">=1.0.0", "=4.0.0"));
        BundledPackages.Use(Pair(_bundle.Engine));
        manager.Reload();

        PackageTestBed.Run(manager.SetPinned("prowl.b", false));

        Assert.All(manager.Packages, p => Assert.Equal((FolderState.Ok, _bundle.Engine, null), (p.State, p.Resolved, p.Pin)));
    }

    [Fact]
    [Trait("Category", "Build")]
    public async Task PlayerBuild_RunsASceneSavedBeforeOceanWasAPackage()
    {
        (Project project, PackageManager manager) = NewProject(HttpStub.ByUrl(_ => null), only: "prowl.ocean");
        project.SetActive(addToRecent: false);
        PackageTestBed.Run(manager.RestoreMissing());
        File.WriteAllText(Path.Combine(project.AssetsPath, "Report.cs"), """
            public class Report : Prowl.Runtime.Component
            {
                public override void Start()
                {
                    foreach (var c in GameObject.GetComponents<Prowl.Runtime.Component>())
                        System.Console.WriteLine("PROWL_HAS|" + c.GetType().FullName);
                }
            }
            """);
        ScriptCompiler.CompileResult compile = ScriptCompiler.CompileAll(project);
        Assert.True(compile.Success, compile.Errors);

        Assets.Dispose();
        Assets.Dispose();
        var assets = new EditorAssetBackend(project);
        assets.Initialize();
        var scene = new Scene(SceneMode.Edit);
        var sea = new GameObject("Sea");
        sea.AddComponent<Prowl.Runtime.Rendering.Ocean>();
        sea.AddComponent(Assembly.Load(File.ReadAllBytes(project.GameAssemblyPath)).GetType("Report")!);
        scene.Add(sea);

        string text = scene.ActiveSection.CaptureTree().WriteToString();
        Assert.Contains("Ocean, Prowl.Ocean", text);
        File.WriteAllText(Path.Combine(project.AssetsPath, "Main.scene"), text.Replace("Ocean, Prowl.Ocean", "Ocean, Prowl.Runtime"));
        Guid sceneGuid = assets.ImportFile("Main.scene");

        BuildSettings build = EditorRegistries.GetSettings<BuildSettings>();
        build.Scenes.Clear();
        build.Scenes.Add(new SceneBuildEntry { Path = "Main.scene", SceneGuid = sceneGuid, Enabled = true });
        build.OutputDirectory = _temp["build"];
        DesktopBuildProfile profile = build.GetOrCreateProfile<DesktopBuildProfile>();
        string previousTarget = profile.SelectedTargetId;
        profile.SelectTarget(TargetRegistry.Shared.Get(OperatingSystem.IsWindows() ? BuiltInTargets.WindowsX64.Id
            : OperatingSystem.IsMacOS() ? BuiltInTargets.MacOSArm64.Id : BuiltInTargets.LinuxX64.Id));

        var pipeline = new DesktopBuildPipeline();
        BuildResult result = await pipeline.BuildAsync(project.RootPath, build, _temp["build"], cancellation: TestContext.Current.CancellationToken);
        string executable = pipeline.GetExecutablePath(result.OutputPath, build);
        profile.SelectedTargetId = previousTarget;
        Assert.True(result.Success, result.Errors);

        using Process player = Process.Start(new ProcessStartInfo(executable, "--headless --frames 10 --fps 0")
        {
            RedirectStandardOutput = true,
            WorkingDirectory = result.OutputPath,
        })!;
        string output = await player.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        await player.WaitForExitAsync(TestContext.Current.CancellationToken);

        Assert.True(player.ExitCode == 0, output);
        Assert.Contains("PROWL_HAS|Prowl.Runtime.Rendering.Ocean", output);
    }

    [Fact]
    public void OfferDefaults_AddsOnlyWhatTheProjectWasNeverOffered()
    {
        (Project project, _) = NewProject(HttpStub.ByUrl(_ => null));
        string manifestPath = Path.Combine(project.PackagesPath, "manifest.json");
        ProjectManifest manifest = ProjectManifest.Load(manifestPath);
        // As a project made before Ocean became a package, which had also dropped the input editor by hand.
        manifest.OfferedDefaults.Remove("prowl.ocean");
        manifest.Dependencies.Clear();
        manifest.Save(manifestPath);

        BundledPackages.Current!.OfferDefaults(project);

        Assert.Equal(["prowl.ocean"], ProjectManifest.Load(manifestPath).Dependencies.Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OfferDefaults_AddsXROnlyToAProjectThatUsesIt(bool usesXR)
    {
        (Project project, _) = NewProject(HttpStub.ByUrl(_ => null));
        string manifestPath = Path.Combine(project.PackagesPath, "manifest.json");
        ProjectManifest manifest = ProjectManifest.Load(manifestPath);
        manifest.OfferedDefaults.Remove("prowl.xr");
        manifest.Dependencies.Clear();
        manifest.Save(manifestPath);
        if (usesXR)
            File.WriteAllText(Path.Combine(project.AssetsPath, "Head.cs"), "using Prowl.Runtime; public class Head { void Reset() => XR.Recenter(); }");

        BundledPackages.Current!.OfferDefaults(project);

        Assert.Equal(usesXR, ProjectManifest.Load(manifestPath).Dependencies.ContainsKey("prowl.xr"));
    }
}
