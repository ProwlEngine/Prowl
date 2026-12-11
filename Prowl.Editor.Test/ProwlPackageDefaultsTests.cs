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
public class ProwlPackageDefaultsTests : EditorTestHarness
{
    private readonly TempFolder _temp = new();
    private readonly PackageRepo _repo = new(RepoRoot());
    private readonly BundleIndex _bundle;

    public ProwlPackageDefaultsTests()
    {
        EditorRegistries.Initialize();
        EditorRegistries.OnProjectOpened();
        _bundle = Bundler.Bundle(_repo, _temp["bundle"], requireReleased: false);
        BundledPackages.Use(BundledPackages.Load(_temp["bundle"]));
    }

    private static string RepoRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "Prowl.slnx"))) folder = folder.Parent!;
        return folder.FullName;
    }

    public override void Dispose()
    {
        PackageManager.Detach();
        PackageSources.Register(new ProwlSource());
        BundledPackages.Use(null);
        _temp.Dispose();
        base.Dispose();
    }

    private (Project, PackageManager) NewProject(HttpStub network)
    {
        Project project = Project.Create(_temp["projects"], "Defaults");
        PackageManager manager = PackageManager.Attach(project, new TestPackageHost(), _temp["cache"]);
        PackageSources.Register(new ProwlSource(network));
        return (project, manager);
    }

    [Fact]
    public void NewProject_RestoresDefaultsOffline_AndCompilesAgainstThem()
    {
        var offline = HttpStub.ByUrl(_ => null);
        (Project project, PackageManager manager) = NewProject(offline);

        PackageTestBed.Run(manager.RestoreMissing());

        Assert.Empty(offline.Asked);
        Assert.All(_bundle.Packages, p => Assert.True(File.Exists(Path.Combine(project.PackagesPath, p.Name, "package.json")), p.Name));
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

    [Fact]
    public async Task ReleasedUpdate_KeepsTheRange_AndRemovalSticks()
    {
        RepoPackage ocean = _repo.Packages().Single(p => p.Info.Name == "prowl.ocean");
        byte[] release = Packer.Pack(ocean, "4.0.0.1").Archive;
        string index = IndexJson.Write(new ReleaseIndex
        {
            Packages = new() { ["prowl.ocean"] = [new ReleaseEntry { Version = "4.0.0.1", ArchiveHash = Packer.Hash(release) }] },
        });
        (Project project, PackageManager manager) = NewProject(HttpStub.ByUrl(url =>
            url.EndsWith("index.json") ? HttpStub.Json(index) : url.EndsWith("prowl.ocean-4.0.0.1.zip") ? HttpStub.Bytes(release) : null));
        PackageTestBed.Run(manager.RestoreMissing());

        await manager.CheckForUpdatesAsync(cancel: TestContext.Current.CancellationToken);
        Assert.True(manager.StatusOf("prowl.ocean").UpdateAvailable);
        PackageTestBed.Run(manager.Update("prowl.ocean", "4.0.0.1"));

        string manifestPath = Path.Combine(project.PackagesPath, "manifest.json");
        PackageDependency entry = ProjectManifest.Load(manifestPath).Dependencies["prowl.ocean"];
        Assert.Null(entry.Version);
        Assert.StartsWith("^4.0.0", entry.Range);
        Assert.Equal("4.0.0.1", manager.Find("prowl.ocean")!.Version);

        PackageTestBed.Run(manager.Remove("prowl.ocean"));
        BundledPackages.Current!.OfferDefaults(project);
        Assert.DoesNotContain("prowl.ocean", ProjectManifest.Load(manifestPath).Dependencies.Keys);
        Assert.Contains("prowl.ocean", ProjectManifest.Load(manifestPath).RemovedDefaults);
    }

    [Fact]
    [Trait("Category", "Build")]
    public async Task PlayerBuild_RunsASceneSavedBeforeOceanWasAPackage()
    {
        (Project project, PackageManager manager) = NewProject(HttpStub.ByUrl(_ => null));
        project.SetActive();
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
}
