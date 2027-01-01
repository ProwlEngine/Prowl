// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Diagnostics;
using System.Reflection;

using Microsoft.CodeAnalysis.CSharp;

using Prowl.Echo;
using Prowl.Editor.Build;
using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Scripting;
using Prowl.Editor.Projects.Settings;
using Prowl.OrigamiUI;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>
/// Base class for headless editor tests. Each test gets a fresh throwaway project on disk with a live
/// <see cref="EditorAssetBackend"/>, and everything is torn down (including the temp directory) when
/// the test finishes.
///
/// This deliberately avoids the editor GUI/graphics layer: never instantiate EditorApplication and
/// never import graphics-bound assets (textures/shaders/models), since <c>Graphics.GL</c> is unguarded.
/// Tests in this assembly run without parallelization (see TestAssemblyConfig) because the editor uses
/// global static state.
/// </summary>
public abstract class EditorTestHarness : IDisposable
{
    private readonly string _root;
    private readonly bool _prevIsEditor;
    private readonly bool _prevIsPlaying;

    /// <summary>The throwaway project for this test.</summary>
    protected Project Project { get; }

    /// <summary>The live asset database for the project.</summary>
    protected EditorAssetBackend Assets { get; private set; }

    // English text, as the editor shows it, so messages read the same in tests.
    static EditorTestHarness() => Prowl.Rosetta.Loc.Configure(cfg => cfg
        .SetFallbackLocale("en")
        .AddProvider(new Prowl.Rosetta.EmbeddedResourceProvider(typeof(Prowl.Editor.Core.EditorApplication).Assembly, "Prowl.Editor.Resources.Locale"))
        .SetLocale("en")
        .OnMissingKey(Prowl.Rosetta.MissingKeyBehavior.ReturnKey));

    protected EditorTestHarness()
    {
        _prevIsEditor = Application.IsEditor;
        _prevIsPlaying = Application.IsPlaying;
        Application.IsEditor = true;
        Application.IsPlaying = false;

        _root = Path.Combine(Path.GetTempPath(), "ProwlEditorTest", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);

        Project = Project.Create(_root, "TestProject");
        Project.SetActive(addToRecent: false); // don't pollute the user's recent-projects list

        // Every GUID in a test is new, but the registry of asset objects outlives any one project.
        AssetDatabase.ClearForTests();

        Assets = new EditorAssetBackend(Project);
        Assets.Initialize(); // registers itself as AssetDatabase.Backend

        // After the database, since a new world loads its default sky.
        BindEditWorld(Scene.CreateScene("Untitled", SceneMode.Edit));
        Core.Undo.ClearAll();
    }

    /// <summary>Binds <paramref name="world"/> as the editor's edit world and as Main, running, as the editor does at startup.</summary>
    protected static void BindEditWorld(Scene world)
    {
        Scene? previous = GUI.SceneView.EditorSceneManager.EditWorldOrNull;
        world.Activate();
        GUI.SceneView.EditorSceneManager.EditWorld = world;
        Scene.Main = world;
        if (previous.IsValid() && !ReferenceEquals(previous, world)) previous!.Dispose();
    }

    /// <summary>Opens <paramref name="scene"/> in place of the open scenes, and runs the load.</summary>
    protected static GUI.SceneView.OpenScene Open(SceneAsset scene)
    {
        GUI.SceneView.OpenScene open = GUI.SceneView.EditorSceneManager.Open(scene, force: true);
        Scene.ProcessPendingLoad();
        return open;
    }

    /// <summary>Opens <paramref name="scene"/> beside the open scenes, and runs the load.</summary>
    protected static GUI.SceneView.OpenScene Additive(SceneAsset scene, bool load = true)
    {
        GUI.SceneView.OpenScene open = GUI.SceneView.EditorSceneManager.OpenAdditive(scene, load);
        Scene.ProcessPendingLoad();
        return open;
    }

    /// <summary>The asset with this GUID, loaded.</summary>
    protected static T? Load<T>(Guid guid) where T : Asset => AssetDatabase.Load<T>(guid);

    /// <summary>Absolute path to a path relative to the project's Assets folder.</summary>
    protected string AssetAbsolutePath(string relativePath) => Path.Combine(Project.AssetsPath, relativePath);

    /// <summary>
    /// Creates a .prefab asset the way the editor does and returns its GUID. Goes through the
    /// production path, so what a test builds on is what a user would have: the source becomes an
    /// instance of the asset, identifiers are stabilised, and anything nested is flattened.
    /// <para/>
    /// Use <see cref="WritePrefabFileRaw"/> instead when a test needs an asset the creation path
    /// would never produce.
    /// </summary>
    protected Guid CreatePrefabAsset(GameObject source, string relativePath = "Prefab.prefab")
    {
        if (source.Scene is null)
        {
            var scene = new Scene(SceneMode.Edit);
            scene.Add(source);
            BindEditWorld(scene);
        }

        if (!Prefabs.PrefabUtility.SaveAsPrefabAssetAndConnect(source, relativePath, overwrite: true))
            throw new InvalidOperationException($"Failed to create prefab '{relativePath}'.");

        Assets.Refresh();
        AssetEntry entry = EditorAssetBackend.Instance!.GetEntry(relativePath)
            ?? throw new InvalidOperationException($"Prefab '{relativePath}' was written but not imported.");
        return entry.Guid;
    }

    /// <summary>
    /// Writes a prefab file directly, bypassing the creation path. For tests that need an asset in a
    /// shape the editor would not write, such as one authored before a rule was enforced.
    /// </summary>
    protected Guid WritePrefabFileRaw(GameObject source, string relativePath)
    {
        EchoObject echo = Serializer.Serialize(typeof(object), source);

        string abs = AssetAbsolutePath(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
        File.WriteAllText(abs, echo.WriteToString());

        return Assets.ImportFile(relativePath);
    }

    /// <summary>
    /// Change a prefab's contents the way the editor does: take what the asset currently holds, edit
    /// it, and write it back with its object identities intact. Writing a freshly built tree instead
    /// would be a different set of objects, and overrides pointing at the old ones would not carry.
    /// </summary>
    protected void EditPrefabSource(Guid guid, string relativePath, Action<GameObject> edit)
    {
        GameObject source = GameObject.InstantiateDetached(GetPrefab(guid)!)!;

        // Stripped and pinned before the edit, the way prefab editing mode hands the tree over: what
        // is being edited is the prefab, not an instance of it, and the two are not subject to the
        // same rules.
        Prefabs.PrefabUtility.StripInstanceDataForEditing(source, guid);
        Prefabs.PrefabUtility.StabilizeSourceIdentifiers(source);

        edit(source);

        File.WriteAllText(AssetAbsolutePath(relativePath),
            Serializer.Serialize(typeof(object), source).WriteToString());
        Assets.Reimport(guid);
    }

    /// <summary>Resolve a prefab asset by GUID.</summary>
    protected PrefabAsset? GetPrefab(Guid guid) => AssetDatabase.Load<PrefabAsset>(guid);

    /// <summary>Persist a Scene as a .scene file, the way the editor saves one, and return its GUID.</summary>
    protected Guid CreateSceneAsset(Scene scene, string relativePath = "Scene.scene")
    {
        string abs = AssetAbsolutePath(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
        File.WriteAllText(abs, scene.ActiveSection.CaptureTree().WriteToString());
        return Assets.ImportFile(relativePath);
    }

    /// <summary>
    /// Disposes the current asset database and opens a fresh one over the same project, simulating
    /// closing and re-opening the editor (re-scan, reading .meta files and the metadata cache).
    /// </summary>
    protected EditorAssetBackend ReopenDatabase()
    {
        Assets.Dispose();
        Assets = new EditorAssetBackend(Project);
        Assets.Initialize();
        return Assets;
    }

    // ================================================================
    //  Shared helpers for script/plugin/asmdef/build tests
    // ================================================================

    /// <summary>Write a file (usually a .cs script) relative to the project's Assets folder.</summary>
    protected void WriteScript(string relativePath, string content)
    {
        string abs = Path.Combine(Project.AssetsPath, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
        File.WriteAllText(abs, content);
    }

    /// <summary>
    /// Write a script, compile, assert success, and load the fresh game assembly from bytes. Each call yields a
    /// distinct <see cref="Assembly"/>, so overwriting the same file and calling again gives the "v2".
    /// </summary>
    protected Assembly CompileGameAssembly(string relativePath, string code)
    {
        WriteScript(relativePath, code);
        return CompileGameAssembly();
    }

    /// <summary>Compile whatever scripts are on disk, assert success, and load the fresh game assembly.</summary>
    protected Assembly CompileGameAssembly()
    {
        ScriptCompiler.CompileResult result = ScriptCompiler.CompileAll(Project);
        Assert.True(result.Success, $"Compilation failed: {result.Errors}");
        byte[] bytes = File.ReadAllBytes(Project.GameAssemblyPath);
        return Assembly.Load(bytes);
    }

    /// <summary>
    /// Forgets the scripts a test loaded into the editor, so a later test's first load doesn't look like a hot reload.
    /// </summary>
    protected static void ForgetLoadedScripts()
    {
        const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;
        Type manager = typeof(ScriptAssemblyManager);
        ((System.Collections.IList)manager.GetField("s_scriptAssemblies", Flags)!.GetValue(null)!).Clear();
        var context = (System.Runtime.Loader.AssemblyLoadContext?)manager.GetField("s_scriptContext", Flags)!.GetValue(null);
        manager.GetField("s_scriptContext", Flags)!.SetValue(null, null);
        context?.Unload();
        ((System.Collections.IDictionary)manager.GetField("s_loadedPlugins", Flags)!.GetValue(null)!).Clear();
        foreach (string name in new[] { "s_pluginContext", "s_retiredPluginContext" })
        {
            ((System.Runtime.Loader.AssemblyLoadContext?)manager.GetField(name, Flags)!.GetValue(null))?.Unload();
            manager.GetField(name, Flags)!.SetValue(null, null);
        }
    }

    /// <summary>Enters play mode with a deterministic time source until the returned scope is disposed.</summary>
    protected static PlayModeScope EnterPlayMode() => new();

    /// <summary>Advances full frames: FixedUpdate then Update.</summary>
    protected static void Tick(Scene scene, int steps = 1)
    {
        for (int i = 0; i < steps; i++)
        {
            scene.Clock.Advance(Time.FixedDeltaTime);
            scene.FixedUpdate();
            scene.Update();
        }
    }

    /// <summary>Runs Scene.Update the given number of frames (no physics step).</summary>
    protected static void UpdateScene(Scene scene, int frames = 1)
    {
        for (int i = 0; i < frames; i++)
        {
            scene.Clock.Advance(Time.FixedDeltaTime);
            scene.Update();
        }
    }

    protected sealed class PlayModeScope : IDisposable
    {
        private readonly bool _wasPlaying;
        private readonly bool _wasEditor;

        internal PlayModeScope()
        {
            _wasPlaying = Application.IsPlaying;
            _wasEditor = Application.IsEditor;
            Application.IsPlaying = true;
            Application.IsEditor = false;
        }

        public void Dispose()
        {
            Application.IsPlaying = _wasPlaying;
            Application.IsEditor = _wasEditor;
        }
    }

    /// <summary>Write an assembly definition (.asmdef) into a folder under Assets.</summary>
    protected void WriteAssemblyDefinition(string relativeFolder, AssemblyDefinition def)
    {
        string dir = Path.Combine(Project.AssetsPath, relativeFolder);
        Directory.CreateDirectory(dir);
        def.WriteToFile(Path.Combine(dir, def.Name + AssemblyDefinitionDatabase.Extension));
    }

    /// <summary>Copy a file into the project's Assets folder (creating parent folders).</summary>
    protected void CopyIntoAssets(string sourceFile, string relativeDest)
    {
        string abs = Path.Combine(Project.AssetsPath, relativeDest);
        Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
        File.Copy(sourceFile, abs, true);
    }

    /// <summary>Author a scene containing a single empty GameObject and save it as Main.scene.</summary>
    protected Guid AuthorEmptyScene(string relativePath = "Main.scene")
    {
        var scene = new Scene(SceneMode.Edit);
        scene.Add(new GameObject("Root"));
        Guid guid = CreateSceneAsset(scene, relativePath);
        Assert.NotEqual(Guid.Empty, guid);
        return guid;
    }

    /// <summary>Author a scene whose root has the named component from the compiled game assembly.</summary>
    protected Guid AuthorSceneWithComponent(string componentTypeName, string relativePath = "Main.scene")
    {
        var gameAsm = Assembly.Load(File.ReadAllBytes(Project.GameAssemblyPath));
        Type type = gameAsm.GetType(componentTypeName)
            ?? throw new InvalidOperationException($"Type '{componentTypeName}' not found in the game assembly.");

        var scene = new Scene(SceneMode.Edit);
        var go = new GameObject("Root");
        go.AddComponent(type);
        scene.Add(go);
        Guid guid = CreateSceneAsset(scene, relativePath);
        Assert.NotEqual(Guid.Empty, guid);
        return guid;
    }

    /// <summary>
    /// Build the project to a fresh temp output directory and assert success. Returns the output path.
    /// Without <paramref name="publish"/> the player itself is left out, see <see cref="DesktopBuildPipeline.SkipPublish"/>.
    /// </summary>
    protected string RunBuild(Guid sceneGuid, AssetPackagingMode packaging = AssetPackagingMode.LooseFiles, bool publish = true)
    {
        EditorRegistries.Initialize(); // idempotent - ensures BuildSettings exists

        BuildSettings build = EditorRegistries.GetSettings<BuildSettings>();
        build.Scenes.Clear();
        build.Scenes.Add(new SceneBuildEntry { Path = "Main.scene", SceneGuid = sceneGuid, Enabled = true });
        build.PackagingMode = packaging;
        if (OperatingSystem.IsLinux()) build.GetOrCreateProfile<DesktopBuildProfile>().SelectedTargetId = "linux-x64";

        string outDir = Path.Combine(Path.GetTempPath(), "ProwlTestBuildOut", Guid.NewGuid().ToString("N"));
        build.OutputDirectory = outDir;

        BuildResult result = new DesktopBuildPipeline { SkipPublish = !publish }.BuildAsync(Project.RootPath, build, outDir).GetAwaiter().GetResult();
        Assert.True(result.Success, $"Build failed: {result.Errors}");
        return result.OutputPath;
    }

    /// <summary>Compile a tiny class library with a given assembly name, against the framework scripts compile against; returns the DLL path.</summary>
    protected static string CompileLibrary(string assemblyName, string code, string version = "1.0.0.0")
    {
        string dir = Path.Combine(Path.GetTempPath(), "ProwlTestLib", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string dll = Path.Combine(dir, $"{assemblyName}.dll");

        var compilation = CSharpCompilation.Create(assemblyName,
            [CSharpSyntaxTree.ParseText(code), CSharpSyntaxTree.ParseText($"[assembly: System.Reflection.AssemblyVersion(\"{version}\")]")],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(p => Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(p)),
            new CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary, optimizationLevel: Microsoft.CodeAnalysis.OptimizationLevel.Release));
        var result = compilation.Emit(dll);
        Assert.True(result.Success, $"Building library '{assemblyName}' failed:\n{string.Join("\n", result.Diagnostics)}");
        return dll;
    }

    /// <summary>Run the built player headlessly for a few frames and return its stdout (asserts a clean exit).</summary>
    protected string RunPlayerHeadless(string outputDir, int frames = 30)
    {
        BuildSettings build = EditorRegistries.GetSettings<BuildSettings>();
        string exe = new DesktopBuildPipeline().GetExecutablePath(outputDir, build);
        Assert.True(File.Exists(exe), $"Executable not found at {exe}");

        var psi = new ProcessStartInfo(exe, $"--headless --frames {frames} --fps 0")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = outputDir,
        };
        using Process proc = Process.Start(psi)!;
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        bool exited = proc.WaitForExit(90_000);
        if (!exited) { try { proc.Kill(true); } catch { } }

        Assert.True(exited, "Headless player did not exit within the timeout.");

        // The captured streams are the only account of what went wrong inside the player, so a bare exit
        // code assertion here costs an hour of guessing every time a build regresses.
        Assert.True(proc.ExitCode == 0,
            $"Player exited with {proc.ExitCode}.{Environment.NewLine}" +
            $"stdout:{Environment.NewLine}{stdout}{Environment.NewLine}" +
            $"stderr:{Environment.NewLine}{stderr}");

        return stdout;
    }

    /// <summary>Best-effort recursive delete (used to clean up temp build outputs).</summary>
    protected static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }

    /// <summary>Run a `dotnet` command and capture its output.</summary>
    protected static (int exit, string stdout, string stderr) RunDotnet(string args, string workingDir)
    {
        var psi = new ProcessStartInfo("dotnet", args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDir,
        };
        using Process p = Process.Start(psi)!;
        string o = p.StandardOutput.ReadToEnd();
        string e = p.StandardError.ReadToEnd();
        p.WaitForExit(180_000);
        return (p.ExitCode, o, e);
    }

    public virtual void Dispose()
    {
        // Modals outlive the test that opened them, and one left open would take the clicks of a later test.
        try { Modal.PopAll(); } catch { }

        // Drop this test's world so the next one binds its own.
        try { Scene.Shutdown(); } catch { }

        Assets.Dispose(); // stops the FileSystemWatcher and clears AssetDatabase.Current / Instance
        Project.CloseCurrent();

        Application.IsEditor = _prevIsEditor;
        Application.IsPlaying = _prevIsPlaying;

        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }

        GC.SuppressFinalize(this);
    }
}
