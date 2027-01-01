// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Linq;
using System.Reflection;
using System.Xml.Linq;

using Prowl.Editor.GUI;
using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Scripting;
using Prowl.Editor.Projects.Settings;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>
/// Tests for how user scripts are compiled into the default Game/Editor assemblies: editor/game
/// isolation, recompilation picking up edits, editor-window discovery, and robust .csproj generation.
/// These invoke the .NET SDK, so they are opt-in under the "Build" category.
/// </summary>
[Trait("Category", "Build")]
public class ScriptCompilationTests : EditorTestHarness
{
    public ScriptCompilationTests()
    {
        EditorRegistries.Initialize();
        EditorRegistries.OnProjectOpened();
    }

    // Editor code may use game code, and the two land in separate assemblies.
    // The editor loads the build on disk at startup only when this says it is current, else it waits for the compile.
    [Fact]
    public void IsUpToDate_UntilAScriptChanges()
    {
        WriteScript("GameThing.cs", "public class GameThing { public static int Value => 42; }");
        Assert.False(ScriptCompiler.IsUpToDate(Project));

        Assert.True(ScriptCompiler.CompileAll(Project).Success);
        Assert.True(ScriptCompiler.IsUpToDate(Project));

        WriteScript("GameThing.cs", "public class GameThing { public static int Value => 43; }");
        Assert.False(ScriptCompiler.IsUpToDate(Project));
    }

    [Fact]
    public void EditorScript_UsesGameType_AndAssembliesAreSeparate()
    {
        WriteScript("GameThing.cs", "public class GameThing { public static int Value => 42; }");
        WriteScript(Path.Combine("Editor", "EditorThing.cs"),
            "public class EditorThing { public static int Read() => GameThing.Value; }");

        ScriptCompiler.CompileResult result = ScriptCompiler.CompileAll(Project);
        Assert.True(result.Success, $"Compile failed:\n{result.Errors}\n{result.Output}");

        var game = Assembly.Load(File.ReadAllBytes(Project.GameAssemblyPath));
        var editor = Assembly.Load(File.ReadAllBytes(Project.EditorAssemblyPath));

        Assert.NotNull(game.GetType("GameThing"));
        Assert.Null(game.GetType("EditorThing"));    // game assembly must not contain editor code
        Assert.NotNull(editor.GetType("EditorThing"));
        Assert.Null(editor.GetType("GameThing"));    // editor code lives only in the editor assembly
    }

    // Game code must not be able to reference editor-only types.
    [Fact]
    public void GameScript_ReferencingEditorType_FailsToCompile()
    {
        WriteScript("GameThing.cs", "public class GameThing { public static int Read() => EditorThing.Value; }");
        WriteScript(Path.Combine("Editor", "EditorThing.cs"), "public class EditorThing { public static int Value => 1; }");

        ScriptCompiler.CompileResult result = ScriptCompiler.CompileAll(Project);

        Assert.False(result.Success, "Game code must not be able to reference editor-only types.");
    }

    // The editor's own assemblies never reach a player, so game code is told where such a script belongs.
    [Fact]
    public void GameScript_UsingTheEditorsAssembly_FailsWithAHint_AndCompilesInEditorFolder()
    {
        const string Tool = "using Prowl.Editor.Core; public class Tool { public static System.Type T => typeof(EditorApplication); }";
        WriteScript("Tool.cs", Tool);

        ScriptCompiler.CompileResult game = ScriptCompiler.CompileAll(Project);

        Assert.False(game.Success);
        Assert.Contains("only the editor has", game.Errors);
        File.Delete(Path.Combine(Project.AssetsPath, "Tool.cs"));
        WriteScript(Path.Combine("Editor", "Tool.cs"), Tool);
        ScriptCompiler.CompileResult editor = ScriptCompiler.CompileAll(Project);
        Assert.True(editor.Success, editor.Errors);
    }

    [Fact]
    public void EditorAssembly_IsNotShippedInBuild()
    {
        WriteScript("PlayComponent.cs", "using Prowl.Runtime; public class PlayComponent : Component { }");
        WriteScript(Path.Combine("Editor", "EditorOnlyTool.cs"), "public class EditorOnlyTool { public static int X => 1; }");

        ScriptCompiler.CompileResult compile = ScriptCompiler.CompileAll(Project);
        Assert.True(compile.Success, $"Compile failed:\n{compile.Errors}");
        Assert.True(File.Exists(Project.EditorAssemblyPath), "Editor assembly should be produced for editing.");

        string outDir = RunBuild(AuthorSceneWithComponent("PlayComponent"));
        try
        {
            Assert.True(File.Exists(Path.Combine(outDir, $"{Project.Name}.Game.dll")), "Game assembly should ship.");
            Assert.False(File.Exists(Path.Combine(outDir, $"{Project.Name}.Editor.dll")), "Editor assembly must not ship.");
            Assert.False(File.Exists(Path.Combine(outDir, "runtimes", $"{Project.Name}.Editor.dll")), "Editor assembly must not ship to runtimes/.");
        }
        finally { TryDeleteDir(outDir); }
    }

    // The build's configuration reaches the game DLL it ships, not only the player host's publish
    [Theory]
    [InlineData(BuildConfiguration.Release)]
    [InlineData(BuildConfiguration.Debug)]
    public void Build_ShipsOptimizedGameScriptsOnlyInRelease(BuildConfiguration configuration)
    {
        WriteScript("PlayComponent.cs", "using Prowl.Runtime; public class PlayComponent : Component { }");
        Assert.True(ScriptCompiler.CompileAll(Project).Success);
        Guid scene = AuthorSceneWithComponent("PlayComponent");

        // Opening a project doesn't reset Config, so a value left here would reach later tests' builds
        BuildSettings settings = EditorRegistries.GetSettings<BuildSettings>();
        BuildConfiguration wasConfig = settings.Config;
        settings.Config = configuration;
        try
        {
            string outDir = RunBuild(scene);
            try
            {
                Assert.Equal(configuration == BuildConfiguration.Debug,
                    IsJitOptimizerDisabled(Path.Combine(outDir, $"{Project.Name}.Game.dll")));
            }
            finally { TryDeleteDir(outDir); }
        }
        finally { settings.Config = wasConfig; }
    }

    // A player is the shipped game, so its scripts see the player's defines and never PROWL_EDITOR.
    [Fact]
    public void PlayerCompile_UsesPlayerDefines_NotTheEditors()
    {
        WriteScript("DefineProbe.cs", """
            public static class DefineProbe
            {
            #if PROWL_EDITOR
                public const bool Editor = true;
            #else
                public const bool Editor = false;
            #endif
            #if MY_GAME_FLAG
                public const bool Flag = true;
            #else
                public const bool Flag = false;
            #endif
            }
            """);

        string outDir = Path.Combine(Project.RootPath, "Temp", "PlayerScripts");
        ScriptCompiler.PlayerCompileResult result = ScriptCompiler.CompileForPlayer(
            Project, Prowl.Editor.Packages.EditorOnlyPackages.None, BuildPlatforms.Windows, ["PROWL", "MY_GAME_FLAG"], BuildConfiguration.Release, outDir);
        Assert.True(result.Result.Success, $"Compile failed:\n{result.Result.Errors}");

        ScriptCompiler.BuildAssembly game = Assert.Single(result.Assemblies);
        Assert.StartsWith(outDir, game.DllPath);

        Type probe = Assembly.Load(File.ReadAllBytes(game.DllPath)).GetType("DefineProbe")!;
        Assert.False((bool)probe.GetField("Editor")!.GetValue(null)!);
        Assert.True((bool)probe.GetField("Flag")!.GetValue(null)!);
    }

    [Fact]
    public void ADefaultAssemblyLeftWithoutScriptsLosesItsOldBuild()
    {
        WriteScript("GameThing.cs", "public class GameThing { }");
        WriteScript(Path.Combine("Editor", "EditorThing.cs"), "public class EditorThing { }");
        Assert.True(ScriptCompiler.CompileAll(Project).Success);
        Assert.True(File.Exists(Project.EditorAssemblyPath));

        File.Delete(Path.Combine(Project.AssetsPath, "Editor", "EditorThing.cs"));
        ScriptCompiler.CompileResult result = ScriptCompiler.CompileAll(Project);

        Assert.True(result.Success, $"Compile failed:\n{result.Errors}");
        Assert.False(File.Exists(Project.EditorAssemblyPath));
    }

    // An asmdef that only exists for the editor through a define constraint is left out of players.
    [Fact]
    public void PlayerCompile_SkipsAsmdefsConstrainedToTheEditor()
    {
        WriteAssemblyDefinition("EditorDebug", new AssemblyDefinition { Name = "EditorDebug", DefineConstraints = ["PROWL_EDITOR"] });
        WriteScript(Path.Combine("EditorDebug", "DebugThing.cs"), "public class DebugThing { }");
        WriteScript("GameThing.cs", "public class GameThing { }");

        ScriptCompiler.PlayerCompileResult result = ScriptCompiler.CompileForPlayer(
            Project, Prowl.Editor.Packages.EditorOnlyPackages.None, BuildPlatforms.Windows, ["PROWL"], BuildConfiguration.Release, Path.Combine(Project.RootPath, "Temp", "PlayerScripts"));
        Assert.True(result.Result.Success, $"Compile failed:\n{result.Result.Errors}");

        Assert.Equal([$"{Project.Name}.Game"], result.Assemblies.Select(a => a.Name));
    }

    // A Release player ships optimized game code and a Debug one stays debuggable. Both builds use the
    // same defines and folder here, so only the configuration keeps their cached compiles and files apart
    [Fact]
    public void PlayerCompile_OptimizesOnlyReleaseBuilds()
    {
        WriteScript("GameThing.cs", "public class GameThing { }");
        string outDir = Path.Combine(Project.RootPath, "Temp", "PlayerScripts");

        Assert.False(IsJitOptimizerDisabled(CompilePlayerScripts(BuildConfiguration.Release, outDir)));
        Assert.True(IsJitOptimizerDisabled(CompilePlayerScripts(BuildConfiguration.Debug, outDir)));
        Assert.False(IsJitOptimizerDisabled(CompilePlayerScripts(BuildConfiguration.Release, outDir)));

        // The editor's own compile stays Debug
        Assert.True(ScriptCompiler.CompileAll(Project).Success);
        Assert.True(IsJitOptimizerDisabled(Project.GameAssemblyPath));
    }

    // Recompiling after an edit reflects the new source (the source-change half of hot-reload).
    [Fact]
    public void Recompile_ReflectsSourceChanges()
    {
        WriteScript("Versioned.cs", "public static class Versioned { public static string Tag() => \"VERSION_ONE\"; }");
        Assert.True(ScriptCompiler.CompileAll(Project).Success);
        Assert.Equal("VERSION_ONE", InvokeVersionedTag());

        WriteScript("Versioned.cs", "public static class Versioned { public static string Tag() => \"VERSION_TWO\"; }");
        Assert.True(ScriptCompiler.CompileAll(Project).Success);
        Assert.Equal("VERSION_TWO", InvokeVersionedTag());
    }

    // Incremental: a recompile with no source change rebuilds nothing and reports nothing to reload;
    // editing a file makes the next recompile rebuild again.
    [Fact]
    public void Recompile_Unchanged_IsSkipped()
    {
        WriteScript("Stable.cs", "public static class Stable { public static int V() => 1; }");
        ScriptCompiler.CompileResult first = ScriptCompiler.CompileAll(Project);
        Assert.True(first.Success);
        Assert.True(first.RequiresReload);

        ScriptCompiler.CompileResult second = ScriptCompiler.CompileAll(Project);
        Assert.True(second.Success);
        Assert.False(second.RequiresReload);

        WriteScript("Stable.cs", "public static class Stable { public static int V() => 2; }");
        ScriptCompiler.CompileResult third = ScriptCompiler.CompileAll(Project);
        Assert.True(third.Success);
        Assert.True(third.RequiresReload);
    }

    // Going back to the last good source reuses its build, which reports its own warnings and not the errors in between.
    [Fact]
    public void Recompile_RestoredAfterAFailure_ReportsOnlyTheGoodBuildsDiagnostics()
    {
        const string Good = "public static class Restored { public static int V() { int unused = 1; return 2; } }";
        WriteScript("Restored.cs", Good);
        ScriptCompiler.CompileResult first = ScriptCompiler.CompileAll(Project);
        Assert.True(first.Success, first.Errors);
        Assert.Contains(first.Diagnostics, d => d.Id == "CS0219");

        WriteScript("Restored.cs", "public static class Restored { public static int V() => missing; }");
        ScriptCompiler.CompileResult broken = ScriptCompiler.CompileAll(Project);
        Assert.False(broken.Success);
        Assert.Contains(broken.Diagnostics, d => d.Severity == "Error");

        WriteScript("Restored.cs", Good);
        ScriptCompiler.CompileResult restored = ScriptCompiler.CompileAll(Project);
        Assert.True(restored.Success);
        Assert.False(restored.RequiresReload);
        Assert.Empty(restored.Errors);
        Assert.Equal(first.Diagnostics, restored.Diagnostics);
    }

    // An assembly brought back unchanged reuses its build, and reports that build's warnings like any other reuse.
    [Fact]
    public void Recompile_AssemblyExcludedAndRestored_StillReportsItsWarnings()
    {
        WriteScript(Path.Combine("Lib", "Lib.cs"), "public static class Lib { public static int V() { int unused = 1; return 2; } }");
        WriteAssemblyDefinition("Lib", new AssemblyDefinition { Name = "Lib" });
        Assert.Contains(ScriptCompiler.CompileAll(Project).Diagnostics, d => d.Id == "CS0219");

        WriteAssemblyDefinition("Lib", new AssemblyDefinition { Name = "Lib", DefineConstraints = ["NOT_DEFINED"] });
        Assert.True(ScriptCompiler.CompileAll(Project).Success);

        WriteAssemblyDefinition("Lib", new AssemblyDefinition { Name = "Lib" });
        Assert.Contains(ScriptCompiler.CompileAll(Project).Diagnostics, d => d.Id == "CS0219");
    }

    // The code editor looks a script up in the last compile, which may have reused a build from before a failed one.
    [Fact]
    public void Recompile_ScriptRestoredAfterAFailure_IsInTheScriptContext()
    {
        WriteScript("User.cs", "public static class User { public static int V() => Used.V; }");
        WriteScript("Used.cs", "public static class Used { public const int V = 1; }");
        string used = Path.GetFullPath(Path.Combine(Project.AssetsPath, "Used.cs"));
        Assert.True(ScriptCompiler.CompileAll(Project).Success);

        File.Delete(used);
        Assert.False(ScriptCompiler.CompileAll(Project).Success);

        WriteScript("Used.cs", "public static class Used { public const int V = 1; }");
        Assert.True(ScriptCompiler.CompileAll(Project).Success);
        Assert.True(RoslynScriptBackend.TryGetScriptContext(Project.RootPath, used, out _));
    }

    // Unsafe code keeps failing once it is no longer allowed, instead of falling back to the build from before.
    [Fact]
    public void Recompile_UnsafeCodeNoLongerAllowed_KeepsFailing()
    {
        WriteScript(Path.Combine("Raw", "Raw.cs"), "public static class Raw { public static unsafe int Read(int* p) => *p; }");
        var definition = new AssemblyDefinition { Name = "Raw", AllowUnsafeCode = true };
        WriteAssemblyDefinition("Raw", definition);
        ScriptCompiler.CompileResult allowed = ScriptCompiler.CompileAll(Project);
        Assert.True(allowed.Success, allowed.Errors);

        definition.AllowUnsafeCode = false;
        WriteAssemblyDefinition("Raw", definition);
        Assert.False(ScriptCompiler.CompileAll(Project).Success);
        Assert.False(ScriptCompiler.CompileAll(Project).Success);
    }

    // The references of a failed compile don't linger once its changes are undone, or later code could use them.
    [Fact]
    public void Recompile_ReferenceRemovedAfterAFailure_IsNotUsable()
    {
        const string Good = "public static class User { public static int V() => 1; }";
        string script = Path.Combine("User", "User.cs");
        WriteScript(Path.Combine("Lib", "Lib.cs"), "public static class Lib { public static int V() => 1; }");
        WriteAssemblyDefinition("Lib", new AssemblyDefinition { Name = "Lib" });
        WriteScript(script, Good);
        WriteAssemblyDefinition("User", new AssemblyDefinition { Name = "User" });
        Assert.True(ScriptCompiler.CompileAll(Project).Success);

        WriteScript(script, "public static class User { public static int V() => missing; }");
        WriteAssemblyDefinition("User", new AssemblyDefinition { Name = "User", References = ["Lib"] });
        Assert.False(ScriptCompiler.CompileAll(Project).Success);

        WriteScript(script, Good);
        WriteAssemblyDefinition("User", new AssemblyDefinition { Name = "User" });
        Assert.True(ScriptCompiler.CompileAll(Project).Success);

        WriteScript(script, "public static class User { public static int V() => Lib.V(); }");
        Assert.False(ScriptCompiler.CompileAll(Project).Success);
    }

    // An assembly that lost its scripts to another isn't compiled again, and must not keep claiming them.
    [Fact]
    public void ScriptContext_FollowsAScriptIntoANewAssemblyDefinition()
    {
        WriteScript(Path.Combine("Raw", "Raw.cs"), "public static class Raw { }");
        string script = Path.GetFullPath(Path.Combine(Project.AssetsPath, "Raw", "Raw.cs"));
        Assert.True(ScriptCompiler.CompileAll(Project).Success);

        WriteAssemblyDefinition("Raw", new AssemblyDefinition { Name = "Raw" });
        Assert.True(ScriptCompiler.CompileAll(Project).Success);

        Assert.True(RoslynScriptBackend.TryGetScriptContext(Project.RootPath, script, out ScriptContext? context));
        Assert.Equal("Raw", context!.UnitName);
    }

    // The old assembly isn't compiled while the new one it references is broken, and must not keep claiming the script either.
    [Fact]
    public void ScriptContext_FollowsAScriptIntoANewAssemblyDefinition_ThatDoesNotCompile()
    {
        WriteScript("Game.cs", "public static class Game { }");
        WriteScript(Path.Combine("Raw", "Raw.cs"), "public static class Raw { }");
        string script = Path.GetFullPath(Path.Combine(Project.AssetsPath, "Raw", "Raw.cs"));
        Assert.True(ScriptCompiler.CompileAll(Project).Success);

        WriteScript(Path.Combine("Raw", "Raw.cs"), "public static class Raw { public static int V() => missing; }");
        WriteAssemblyDefinition("Raw", new AssemblyDefinition { Name = "Raw" });
        Assert.False(ScriptCompiler.CompileAll(Project).Success);

        Assert.True(RoslynScriptBackend.TryGetScriptContext(Project.RootPath, script, out ScriptContext? context));
        Assert.Equal("Raw", context!.UnitName);
    }

    // An assembly rebuilt while another one failed is loaded by the next compile that succeeds, even if that one builds nothing.
    [Fact]
    public void Compile_AfterAPartialFailure_LoadsWhatWasRebuilt()
    {
        string tool = Path.Combine("Editor", "Tool.cs");
        WriteScript("Loaded.cs", "public static class Loaded { public static int V() => 1; }");
        WriteScript(tool, "public static class Tool { }");
        try
        {
            Assert.True(CompileInEditor().Reloaded);
            Assert.Equal(1, LoadedValue());

            WriteScript("Loaded.cs", "public static class Loaded { public static int V() => 2; }");
            WriteScript(tool, "public static class Tool { public static int V() => missing; }");
            Assert.False(CompileInEditor().Success);
            Assert.Equal(1, LoadedValue());

            WriteScript(tool, "public static class Tool { }");
            Assert.True(CompileInEditor().Reloaded);
            Assert.Equal(2, LoadedValue());

            ScriptAssemblyManager.CompileReport unchanged = CompileInEditor();
            Assert.True(unchanged.Success);
            Assert.False(unchanged.Reloaded);
        }
        finally { ForgetLoadedScripts(); }
    }

    // A player build compiles the editor's scripts too, which must not hide the change from the editor.
    [Fact]
    public void Compile_AfterAPlayerBuildCompiledTheChange_LoadsIt()
    {
        WriteScript("Loaded.cs", "public static class Loaded { public static int V() => 1; }");
        try
        {
            Assert.True(CompileInEditor().Reloaded);

            WriteScript("Loaded.cs", "public static class Loaded { public static int V() => 2; }");
            Assert.True(ScriptCompiler.CompileAll(Project).Success);

            Assert.True(CompileInEditor().Reloaded);
            Assert.Equal(2, LoadedValue());
        }
        finally { ForgetLoadedScripts(); }
    }

    // Bringing back an assembly that a reload left out builds nothing, but it still has to be loaded.
    [Fact]
    public void Compile_AssemblyRestoredAfterAReloadWithoutIt_IsLoaded()
    {
        WriteScript("Game.cs", "public static class Game { }");
        WriteScript(Path.Combine("Lib", "Loaded.cs"), "public static class Loaded { public static int V() => 1; }");
        WriteAssemblyDefinition("Lib", new AssemblyDefinition { Name = "Lib", AutoReferenced = false });
        try
        {
            Assert.True(CompileInEditor().Reloaded);

            WriteAssemblyDefinition("Lib", new AssemblyDefinition { Name = "Lib", AutoReferenced = false, DefineConstraints = ["NOT_DEFINED"] });
            WriteScript("Game.cs", "public static class Game { public static int V() => 1; }");
            Assert.True(CompileInEditor().Reloaded);
            Assert.DoesNotContain(ScriptAssemblyManager.LiveAssemblies(), a => a.GetType("Loaded") != null);

            WriteAssemblyDefinition("Lib", new AssemblyDefinition { Name = "Lib", AutoReferenced = false });
            Assert.True(CompileInEditor().Success);
            Assert.Equal(1, LoadedValue());
        }
        finally { ForgetLoadedScripts(); }
    }

    // Excluding an assembly leaves it loaded, so components of its types move to the new code when it comes back.
    [Fact]
    public void Compile_AssemblyExcludedAndRestored_MigratesItsComponents()
    {
        WriteScript("Game.cs", "public static class Game { }");
        WriteScript(Path.Combine("Lib", "Mover.cs"), "public class Mover : Prowl.Runtime.Component { public static int V() => 1; }");
        WriteAssemblyDefinition("Lib", new AssemblyDefinition { Name = "Lib", AutoReferenced = false });
        try
        {
            Assert.True(CompileInEditor().Reloaded);
            var go = new GameObject("Mover");
            go.AddComponent(ScriptAssemblyManager.LiveAssemblies().Select(a => a.GetType("Mover")).First(t => t != null)!);
            Scene.Main!.Add(go);

            WriteAssemblyDefinition("Lib", new AssemblyDefinition { Name = "Lib", AutoReferenced = false, DefineConstraints = ["NOT_DEFINED"] });
            Assert.False(CompileInEditor().Reloaded);

            WriteScript(Path.Combine("Lib", "Mover.cs"), "public class Mover : Prowl.Runtime.Component { public static int V() => 2; }");
            WriteAssemblyDefinition("Lib", new AssemblyDefinition { Name = "Lib", AutoReferenced = false });
            Assert.True(CompileInEditor().Reloaded);
            Assert.Equal(2, go.GetComponents().Single().GetType().GetMethod("V")!.Invoke(null, null));
        }
        finally { ForgetLoadedScripts(); }
    }

    // With every assembly excluded there is nothing to load, which isn't a failed reload.
    [Fact]
    public void Compile_EveryAssemblyExcludedAfterAPartialFailure_Succeeds()
    {
        WriteScript(Path.Combine("Lib", "Lib.cs"), "public static class Lib { public static int V() => 1; }");
        WriteScript(Path.Combine("Tool", "Tool.cs"), "public static class Tool { }");
        WriteAssemblyDefinition("Lib", new AssemblyDefinition { Name = "Lib" });
        WriteAssemblyDefinition("Tool", new AssemblyDefinition { Name = "Tool" });
        try
        {
            Assert.True(CompileInEditor().Reloaded);

            WriteScript(Path.Combine("Lib", "Lib.cs"), "public static class Lib { public static int V() => 2; }");
            WriteScript(Path.Combine("Tool", "Tool.cs"), "public static class Tool { public static int V() => missing; }");
            Assert.False(CompileInEditor().Success);

            WriteAssemblyDefinition("Lib", new AssemblyDefinition { Name = "Lib", DefineConstraints = ["NOT_DEFINED"] });
            WriteAssemblyDefinition("Tool", new AssemblyDefinition { Name = "Tool", DefineConstraints = ["NOT_DEFINED"] });
            Assert.True(CompileInEditor().Success);
        }
        finally { ForgetLoadedScripts(); }
    }

    // A build that couldn't be written is written by the next compile, instead of passing for the one on disk.
    [Fact]
    public void Recompile_AfterAFailedWrite_WritesTheBuild()
    {
        WriteScript("Versioned.cs", "public static class Versioned { public static string Tag() => \"VERSION_ONE\"; }");
        Assert.True(ScriptCompiler.CompileAll(Project).Success);

        WriteScript("Versioned.cs", "public static class Versioned { public static string Tag() => \"VERSION_TWO\"; }");
        using (new FileStream(Project.GameAssemblyPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.ThrowsAny<IOException>(() => ScriptCompiler.CompileAll(Project));

        Assert.True(ScriptCompiler.CompileAll(Project).Success);
        Assert.Equal("VERSION_TWO", InvokeVersionedTag());
    }

    // Reopening the editor reuses the builds on disk instead of compiling everything again.
    [Fact]
    public void Reopen_Unchanged_ReusesBuildOnDisk()
    {
        WriteScript("Stable.cs", "public static class Stable { public static int V() => 1; }");
        WriteScript(Path.Combine("Editor", "Reader.cs"), "public static class Reader { public static int R() => Stable.V(); }");
        Assert.True(ScriptCompiler.CompileAll(Project).Success);

        RoslynScriptBackend.Reset();
        ScriptCompiler.CompileResult reopened = ScriptCompiler.CompileAll(Project);
        Assert.True(reopened.Success);
        Assert.False(reopened.RequiresReload);
        Assert.Equal(2, reopened.CachedAssemblies);

        WriteScript("Stable.cs", "public static class Stable { public static int V() => 2; }");
        RoslynScriptBackend.Reset();
        ScriptCompiler.CompileResult edited = ScriptCompiler.CompileAll(Project);
        Assert.True(edited.Success);
        Assert.True(edited.RequiresReload);
    }

    // An editor script can declare a DockPanel with a [MenuItem]-attributed static opener method,
    // discoverable by the engine's scan (the unified menu system replaced the old [EditorWindow] attribute).
    [Fact]
    public void EditorScript_CanDeclareEditorWindow_DiscoverableByEngineScan()
    {
        WriteScript(Path.Combine("Editor", "MyTestWindow.cs"), """
            using Prowl.Editor;
            using Prowl.Editor.Core;
            using Prowl.Editor.GUI;
            using Prowl.OrigamiUI;
            using Prowl.PaperUI;

            public class MyTestWindow : DockPanel
            {
                [MenuItem("Test/MyTestWindow")]
                static void Open() => EditorApplication.Instance?.OpenPanel<MyTestWindow>();

                public override string Title => "My Test Window";
                public override string Icon => "?";
                public override void OnGUI(Paper paper, float width, float height) { }
            }
            """);

        ScriptCompiler.CompileResult compile = ScriptCompiler.CompileAll(Project);
        Assert.True(compile.Success, $"Compile failed:\n{compile.Errors}\n{compile.Output}");

        var editor = Assembly.Load(File.ReadAllBytes(Project.EditorAssemblyPath));

        // (DockPanel matched by name to avoid a compile dependency on Prowl.PaperUI in the test project.)
        Type? window = editor.GetTypes()
            .Where(t => !t.IsAbstract && DerivesFromDockPanel(t))
            .SingleOrDefault(t => t.Name == "MyTestWindow");

        Assert.NotNull(window);

        MethodInfo? openMethod = window!.GetMethod("Open", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(openMethod);
        MenuItemAttribute? attr = openMethod!.GetCustomAttribute<MenuItemAttribute>();
        Assert.NotNull(attr);
        Assert.Equal("Test/MyTestWindow", attr!.Path);
    }

    // A script path containing '&' must produce a well-formed csproj and compile (XML escaping).
    [Fact]
    public void ScriptInAmpersandFolder_ProducesValidCsprojAndCompiles()
    {
        WriteScript(Path.Combine("R&D", "Tool.cs"), "public class Tool { }");

        ScriptCompiler.CompileResult result = ScriptCompiler.CompileAll(Project);

        Assert.Null(Record.Exception(() => XDocument.Load(Project.GameCsprojPath))); // well-formed XML
        Assert.True(result.Success, $"Compile failed:\n{result.Errors}");
    }

    // A project named like an engine-assembly prefix (e.g. "Origami") must still get engine references.
    [Fact]
    public void ProjectNamedLikeEnginePrefix_StillReferencesEngineDlls()
    {
        string parent = Path.Combine(Path.GetTempPath(), "ProwlPrefixTest", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(parent);
        var proj = Project.Create(parent, "Origami"); // prefix of the engine assembly Origami.dll
        try
        {
            Directory.CreateDirectory(Path.Combine(proj.AssetsPath, "Editor"));
            File.WriteAllText(Path.Combine(proj.AssetsPath, "Editor", "UsesEngine.cs"),
                "using Prowl.OrigamiUI; public class UsesEngine { public static System.Type T() => typeof(DockPanel); }");

            ScriptCompiler.CompileResult result = ScriptCompiler.CompileAll(proj);
            Assert.True(result.Success, $"Engine references were dropped for a prefix-colliding project name:\n{result.Errors}");
        }
        finally { TryDeleteDir(parent); }
    }

    // Moving a script leaves its content and timestamp untouched, so the compiler has to notice the
    // path change itself: the csproj must list the new location and the assembly must be rebuilt.
    [Fact]
    public void MovedScript_UpdatesCsprojAndRebuilds()
    {
        WriteScript("Movable.cs", "public static class Movable { public static int V() => 1; }");
        Assert.True(ScriptCompiler.CompileAll(Project).Success);

        string from = AssetAbsolutePath("Movable.cs");
        string to = AssetAbsolutePath(Path.Combine("Sub", "Movable.cs"));
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Move(from, to);

        ScriptCompiler.CompileResult result = ScriptCompiler.CompileAll(Project);
        Assert.True(result.Success, $"Compile failed:\n{result.Errors}");
        Assert.True(result.RequiresReload, "A moved script changes the unit's file set, so it must rebuild.");

        string csproj = File.ReadAllText(Project.GameCsprojPath);
        Assert.Contains(Path.GetRelativePath(Project.RootPath, to), csproj);
        Assert.DoesNotContain(Path.GetRelativePath(Project.RootPath, from), csproj);
    }

    // Moving a script into an Editor folder hands it to the editor assembly, without any edit to the file.
    [Fact]
    public void ScriptMovedIntoEditorFolder_SwitchesAssembly()
    {
        WriteScript("Relocated.cs", "public class Relocated { }");
        WriteScript("Keeper.cs", "public class Keeper { }"); // keeps the game assembly in the build
        Assert.True(ScriptCompiler.CompileAll(Project).Success);
        Assert.NotNull(Assembly.Load(File.ReadAllBytes(Project.GameAssemblyPath)).GetType("Relocated"));

        string to = AssetAbsolutePath(Path.Combine("Editor", "Relocated.cs"));
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Move(AssetAbsolutePath("Relocated.cs"), to);

        Assert.True(ScriptCompiler.CompileAll(Project).Success);
        Assert.Null(Assembly.Load(File.ReadAllBytes(Project.GameAssemblyPath)).GetType("Relocated"));
        Assert.NotNull(Assembly.Load(File.ReadAllBytes(Project.EditorAssemblyPath)).GetType("Relocated"));
    }

    /// <summary>Compiles and loads the scripts the way the running editor does.</summary>
    private static ScriptAssemblyManager.CompileReport CompileInEditor()
    {
        ScriptAssemblyManager.RequestRecompile(isStartup: true); // without waiting for a focused window
        Assert.True(SpinWait.SpinUntil(() =>
        {
            ScriptAssemblyManager.Update();
            return !ScriptAssemblyManager.IsCompiling;
        }, TimeSpan.FromMinutes(1)), "The compile did not finish.");
        return ScriptAssemblyManager.LastCompile!;
    }

    private static int LoadedValue()
        => (int)ScriptAssemblyManager.LiveAssemblies().Select(a => a.GetType("Loaded")).First(t => t != null)!.GetMethod("V")!.Invoke(null, null)!;

    private string InvokeVersionedTag()
    {
        // Load by bytes so the file stays unlocked for the next recompile.
        var asm = Assembly.Load(File.ReadAllBytes(Project.GameAssemblyPath));
        return (string)asm.GetType("Versioned")!.GetMethod("Tag")!.Invoke(null, null)!;
    }

    private string CompilePlayerScripts(BuildConfiguration configuration, string outDir)
    {
        ScriptCompiler.PlayerCompileResult result = ScriptCompiler.CompileForPlayer(
            Project, Prowl.Editor.Packages.EditorOnlyPackages.None, BuildPlatforms.Windows, ["PROWL"], configuration, outDir);
        Assert.True(result.Result.Success, $"Compile failed:\n{result.Result.Errors}");
        return Assert.Single(result.Assemblies).DllPath;
    }

    // Roslyn marks a Debug assembly with a DebuggableAttribute that tells the JIT not to optimize it
    private static bool IsJitOptimizerDisabled(string dllPath)
        => Assembly.Load(File.ReadAllBytes(dllPath)).GetCustomAttribute<System.Diagnostics.DebuggableAttribute>()
            is { IsJITOptimizerDisabled: true };

    private static bool DerivesFromDockPanel(Type t)
    {
        for (Type? b = t.BaseType; b != null; b = b.BaseType)
            if (b.Name == "DockPanel")
                return true;
        return false;
    }

    [Fact]
    public void AnAnalyzerWhoseFolderWasRemovedStillHasAKey()
    {
        string path = Path.Combine(Path.GetTempPath(), "prowl-gone-" + Guid.NewGuid().ToString("N"), "Gone.dll");

        Assert.StartsWith(path, RoslynScriptBackend.FolderKey(path));
    }
}
