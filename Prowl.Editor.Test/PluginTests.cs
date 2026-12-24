// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Linq;
using System.Reflection;

using Prowl.Editor.Projects.Scripting;
using Prowl.Editor.Projects.Settings;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>
/// Tests for the plugin system: managed/native libraries under <c>Plugins/</c> folders being
/// referenced, shipped, editor-only-excluded, and resolved at runtime. These shell out to the .NET
/// SDK and launch the built player, so they are opt-in under the "Build" category.
/// </summary>
[Trait("Category", "Build")]
public class PluginTests : EditorTestHarness
{
    public PluginTests()
    {
        EditorRegistries.Initialize();
        EditorRegistries.OnProjectOpened();
    }

    [Fact]
    public void ManagedPlugin_IsReferenced_Shipped_AndUsedAtRuntime()
    {
        const string Marker = "MANAGED_PLUGIN_OK";

        string pluginDll = CompileLibrary("Acme.Greeter",
            "namespace Acme.Greeter { public static class Greeter { public static string Message => \"MANAGED_PLUGIN_OK\"; } }");
        CopyIntoAssets(pluginDll, Path.Combine("Plugins", "Acme.Greeter.dll"));

        WriteScript("PluginUser.cs", """
            using Prowl.Runtime;
            using Acme.Greeter;

            public class PluginUser : Component
            {
                public override void Start() => System.Console.WriteLine(Greeter.Message);
            }
            """);

        ScriptCompiler.CompileResult compile = ScriptCompiler.CompileAll(Project);
        Assert.True(compile.Success, $"Compile failed:\n{compile.Errors}\n{compile.Output}");

        string outDir = RunBuild(AuthorSceneWithComponent("PluginUser"));
        try
        {
            Assert.True(File.Exists(Path.Combine(outDir, "runtimes", "Acme.Greeter.dll")), "Managed plugin was not shipped.");
            Assert.Contains(Marker, RunPlayerHeadless(outDir));
        }
        finally { TryDeleteDir(outDir); }
    }

    // A package keeps its managed assemblies under Plugins/ inside its own folder, which is not under Assets/.
    [Fact]
    public void ManagedPluginOfAPackage_IsReferenced_Shipped_AndUsedAtRuntime()
    {
        string pluginDll = CompileLibrary("Acme.PackageGreeter",
            "namespace Acme.PackageGreeter { public static class Greeter { public static string Message => \"PACKAGE_PLUGIN_OK\"; } }");
        string package = Path.Combine(Project.PackagesPath, "com.acme.greeter");
        Directory.CreateDirectory(Path.Combine(package, "Plugins"));
        File.WriteAllText(Path.Combine(package, "package.json"), """{ "name": "com.acme.greeter", "version": "1.0.0" }""");
        File.Copy(pluginDll, Path.Combine(package, "Plugins", "Acme.PackageGreeter.dll"));

        WriteScript("PackagePluginUser.cs", """
            using Prowl.Runtime;
            using Acme.PackageGreeter;

            public class PackagePluginUser : Component
            {
                public override void Start() => System.Console.WriteLine(Greeter.Message);
            }
            """);

        ScriptCompiler.CompileResult compile = ScriptCompiler.CompileAll(Project);
        Assert.True(compile.Success, $"Compile failed:\n{compile.Errors}\n{compile.Output}");

        string outDir = RunBuild(AuthorSceneWithComponent("PackagePluginUser"));
        try
        {
            Assert.True(File.Exists(Path.Combine(outDir, "runtimes", "Acme.PackageGreeter.dll")), "The package's plugin was not shipped.");
            Assert.Contains("PACKAGE_PLUGIN_OK", RunPlayerHeadless(outDir));
        }
        finally { TryDeleteDir(outDir); }
    }

    // The editor may already hold an older copy of a library a package ships a newer copy of.
    [Fact]
    public void PackagePlugin_NewerThanACopyTheEditorAlreadyHas_IsTheOneScriptsUse()
    {
        string name = "Dup" + Guid.NewGuid().ToString("N")[..8];
        string older = CompileLibrary(name, $"namespace {name} {{ public static class Api {{ public static int Old => 1; }} }}", "1.0.0.0");
        string newer = CompileLibrary(name, $"namespace {name} {{ public static class Api {{ public static int Old => 1; public static int New => 2; }} }}", "2.0.0.0");
        System.Runtime.Loader.AssemblyLoadContext.Default.LoadFromAssemblyPath(older);

        string package = Path.Combine(Project.PackagesPath, "com.acme.dup");
        Directory.CreateDirectory(Path.Combine(package, "Plugins"));
        File.WriteAllText(Path.Combine(package, "package.json"), """{ "name": "com.acme.dup", "version": "1.0.0" }""");
        File.Copy(newer, Path.Combine(package, "Plugins", name + ".dll"));
        WriteScript("DupUser.cs", $"public static class DupUser {{ public static int Value => {name}.Api.New; }}");

        ScriptCompiler.CompileResult compile = ScriptCompiler.CompileAll(Project);
        Assert.True(compile.Success, $"Compile failed:\n{compile.Errors}\n{compile.Output}");

        try
        {
            ScriptAssemblyManager.LoadAssemblies(Project);
            Type user = ScriptAssemblyManager.LiveAssemblies().Select(a => a.GetType("DupUser")).First(t => t != null)!;
            Assert.Equal(2, user.GetProperty("Value")!.GetValue(null));
        }
        finally { ForgetLoadedScripts(); }
    }

    // A hot reload that drops an assembly (its package was removed) may leave the old one loaded and unreachable.
    [Fact]
    public void ScriptAssemblyLeftBehindByAReload_IsNotLive()
    {
        string type = "Gone" + Guid.NewGuid().ToString("N")[..8];
        WriteScript(type + ".cs", $"public static class {type} {{ }}");
        Assert.True(ScriptCompiler.CompileAll(Project).Success);

        ScriptAssemblyManager.LoadAssemblies(Project);
        Assert.Contains(ScriptAssemblyManager.LiveAssemblies(), a => a.GetType(type) != null);

        const System.Reflection.BindingFlags Flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        Type manager = typeof(ScriptAssemblyManager);
        ((System.Collections.IList)manager.GetField("s_scriptAssemblies", Flags)!.GetValue(null)!).Clear();
        var old = (System.Runtime.Loader.AssemblyLoadContext)manager.GetField("s_scriptContext", Flags)!.GetValue(null)!;
        manager.GetField("s_scriptContext", Flags)!.SetValue(null, null);
        try { Assert.DoesNotContain(ScriptAssemblyManager.LiveAssemblies(), a => a.GetType(type) != null); }
        finally { old.Unload(); }
    }

    // A script reload keeps the plugin a component holds, so its objects carry over as they are.
    [Fact]
    public void HotReload_OfScripts_KeepsTheLoadedPlugin()
    {
        string name = "Keep" + Guid.NewGuid().ToString("N")[..8];
        CopyIntoAssets(CompileLibrary(name, $"namespace {name} {{ public class Box {{ public int V; }} }}"), Path.Combine("Plugins", name + ".dll"));

        try
        {
            Component holder = LoadHolder(name, $"public class Holder : Prowl.Runtime.Component {{ public {name}.Box Box; }}", out Scene scene);
            object box = Activator.CreateInstance(holder.GetType().GetField("Box")!.FieldType)!;
            box.GetType().GetField("V")!.SetValue(box, 7);
            holder.GetType().GetField("Box")!.SetValue(holder, box);

            Component reloaded = Reload(holder, $"public class Holder : Prowl.Runtime.Component {{ public {name}.Box Box; public int Added; }}");

            Assert.NotSame(holder.GetType(), reloaded.GetType());
            Assert.Same(box, reloaded.GetType().GetField("Box")!.GetValue(reloaded));
            scene.Dispose();
        }
        finally { ForgetLoadedScripts(); }
    }

    // A plugin replaced on disk reloads with the scripts, and its objects migrate onto the new build.
    [Fact]
    public void HotReload_AfterThePluginChanged_MigratesItsObjects()
    {
        string name = "Swap" + Guid.NewGuid().ToString("N")[..8];
        string plugin = Path.Combine("Plugins", name + ".dll");
        CopyIntoAssets(CompileLibrary(name, $"namespace {name} {{ public class Box {{ public int V; }} }}"), plugin);

        try
        {
            Component holder = LoadHolder(name, $"public class Holder : Prowl.Runtime.Component {{ public {name}.Box Box; }}", out Scene scene);
            Type oldBox = holder.GetType().GetField("Box")!.FieldType;
            object box = Activator.CreateInstance(oldBox)!;
            oldBox.GetField("V")!.SetValue(box, 7);
            holder.GetType().GetField("Box")!.SetValue(holder, box);

            CopyIntoAssets(CompileLibrary(name, $"namespace {name} {{ public class Box {{ public int V; public int W; }} }}"), plugin);
            Component reloaded = Reload(holder, $"public class Holder : Prowl.Runtime.Component {{ public {name}.Box Box; public int Added; }}");

            object migrated = reloaded.GetType().GetField("Box")!.GetValue(reloaded)!;
            Assert.NotSame(oldBox, migrated.GetType());
            Assert.NotNull(migrated.GetType().GetField("W"));
            Assert.Equal(7, migrated.GetType().GetField("V")!.GetValue(migrated));
            scene.Dispose();
        }
        finally { ForgetLoadedScripts(); }
    }

    private Component LoadHolder(string plugin, string source, out Scene scene)
    {
        WriteScript("Holder.cs", source);
        ScriptCompiler.CompileResult compile = ScriptCompiler.CompileAll(Project);
        Assert.True(compile.Success, $"Compile failed:\n{compile.Errors}\n{compile.Output}");
        ScriptAssemblyManager.LoadAssemblies(Project);

        Type holderType = ScriptAssemblyManager.LiveAssemblies().Select(a => a.GetType("Holder")).First(t => t != null)!;
        scene = new Scene(SceneMode.Edit);
        var go = new GameObject("Holder");
        Component holder = go.AddComponent(holderType);
        scene.Add(go);
        return holder;
    }

    private Component Reload(Component holder, string source)
    {
        WriteScript("Holder.cs", source);
        ScriptCompiler.CompileResult compile = ScriptCompiler.CompileAll(Project);
        Assert.True(compile.Success, $"Compile failed:\n{compile.Errors}\n{compile.Output}");

        var warnings = new List<string>();
        void Capture(LogEvent e) { if (e.Severity is LogSeverity.Error or LogSeverity.Warning) lock (warnings) warnings.Add(e.Message); }
        Debug.OnLog += Capture;
        try
        {
            MethodInfo reload = typeof(ScriptAssemblyManager).GetMethod("TryHotReload", BindingFlags.NonPublic | BindingFlags.Static)!;
            Assert.True((bool)reload.Invoke(null, [Project])!);
        }
        finally { Debug.OnLog -= Capture; }

        Assert.DoesNotContain(warnings, w => w.Contains("EMB3001", StringComparison.Ordinal) || w.Contains("EMB3002", StringComparison.Ordinal));
        return holder.GameObject.GetComponents().Single();
    }

    // LoadAssemblies keeps its contexts in statics, which would make a later test's first load look like a hot reload.
    private static void ForgetLoadedScripts()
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

    // A plugin whose file name differs from its assembly name must be shipped under its ASSEMBLY name
    // (that's what the player's managed resolver probes for).
    [Fact]
    public void ManagedPlugin_IsShippedUnderItsAssemblyName_NotFileName()
    {
        string realDll = CompileLibrary("RealAsm", "namespace RealNs { public class RealApi { public int V => 5; } }");
        CopyIntoAssets(realDll, Path.Combine("Plugins", "Renamed.dll")); // file name != assembly name

        WriteScript("UsesPlugin.cs", "using RealNs; public class UsesPlugin { public static int X() => new RealApi().V; }");

        ScriptCompiler.CompileResult compile = ScriptCompiler.CompileAll(Project);
        Assert.True(compile.Success, $"Compile failed:\n{compile.Errors}");

        string outDir = RunBuild(AuthorEmptyScene(), publish: false);
        try
        {
            Assert.True(File.Exists(Path.Combine(outDir, "runtimes", "RealAsm.dll")), "Plugin should ship under its assembly name.");
            Assert.False(File.Exists(Path.Combine(outDir, "runtimes", "Renamed.dll")), "Plugin should not ship under its file name.");
        }
        finally { TryDeleteDir(outDir); }
    }

    [Fact]
    public void EditorOnlyPlugin_IsNotShippedInBuild()
    {
        string editorPlugin = CompileLibrary("Acme.EditorTool",
            "namespace Acme.EditorTool { public static class Tool { public static int X => 1; } }");
        CopyIntoAssets(editorPlugin, Path.Combine("Editor", "Plugins", "Acme.EditorTool.dll")); // Editor/ => editor-only

        string runtimePlugin = CompileLibrary("Acme.Runtime",
            "namespace Acme.Runtime { public static class R { public static int X => 2; } }");
        CopyIntoAssets(runtimePlugin, Path.Combine("Plugins", "Acme.Runtime.dll"));

        string outDir = RunBuild(AuthorEmptyScene(), publish: false);
        try
        {
            Assert.False(File.Exists(Path.Combine(outDir, "runtimes", "Acme.EditorTool.dll")), "Editor-only plugin must not ship.");
            Assert.True(File.Exists(Path.Combine(outDir, "runtimes", "Acme.Runtime.dll")), "Runtime plugin should ship.");
        }
        finally { TryDeleteDir(outDir); }
    }

    [Fact]
    public void NativePlugin_IsPlacedInPlatformRuntimes()
    {
        string nativeDir = Path.Combine(Project.AssetsPath, "Plugins");
        Directory.CreateDirectory(nativeDir);
        string nativeName = OperatingSystem.IsLinux() ? "acme_native.so" : "acme_native.dll";
        string nativePath = Path.Combine(nativeDir, nativeName);
        File.WriteAllBytes(nativePath, [0x4D, 0x5A, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05]); // not a valid managed assembly

        Assert.True(PluginScanner.ScanAll(Project, Prowl.Editor.Packages.EditorOnlyPackages.None).Single(p => p.FileName == nativeName).IsNative,
            "A fake native library should be classified as native.");

        string outDir = RunBuild(AuthorEmptyScene(), publish: false);
        try
        {
            string rid = OperatingSystem.IsLinux() ? "linux-x64" : "win-x64";
            string placed = Path.Combine(outDir, "runtimes", rid, "native", nativeName);
            Assert.True(File.Exists(placed), $"Native plugin not placed at {placed}.");
        }
        finally { TryDeleteDir(outDir); }
    }

    // The editor and a player could each pick a different one of them.
    [Fact]
    public void ManagedPluginsOfTheSameNameAreAnError()
    {
        CopyIntoAssets(CompileLibrary("Common", "namespace CommonA { public class A { } }"), Path.Combine("Editor", "Plugins", "Common.dll"));
        CopyIntoAssets(CompileLibrary("Common", "namespace CommonB { public class B { } }"), Path.Combine("Plugins", "Common.dll"));
        WriteScript("UsesCommon.cs", "public class UsesCommon { public CommonB.B Value; }");

        ScriptCompiler.CompileResult compile = ScriptCompiler.CompileAll(Project);

        Assert.False(compile.Success);
        Assert.Contains("Common.dll", compile.Errors);
    }

    [Fact]
    public void IdenticalManagedPluginsOfTheSameNameCompile()
    {
        string library = CompileLibrary("Common", "namespace CommonA { public class A { } }");
        CopyIntoAssets(library, Path.Combine("Plugins", "A", "Common.dll"));
        CopyIntoAssets(library, Path.Combine("Plugins", "B", "Common.dll"));
        WriteScript("UsesCommon.cs", "public class UsesCommon { public CommonA.A Value; }");

        ScriptCompiler.CompileResult compile = ScriptCompiler.CompileAll(Project);

        Assert.True(compile.Success, $"Compile failed:\n{compile.Errors}\n{compile.Output}");
    }

    [Fact]
    public void ManagedPluginsOfTheSameNameForOtherPlatformsCompileAgainstTheEditorsOwn()
    {
        CopyIntoAssets(CompileLibrary("Common", "namespace CommonA { public class A { } }"), Path.Combine("Plugins", "A", "Common.dll"));
        CopyIntoAssets(CompileLibrary("Common", "namespace CommonB { public class B { } }"), Path.Combine("Plugins", "B", "Common.dll"));
        string otherPlatform = OperatingSystem.IsWindows() ? PluginInfo.Keys.Linux : PluginInfo.Keys.Windows;
        Prowl.Echo.EchoObject settings = new Importers.PluginImporter().DefaultSettings()!;
        settings[PluginInfo.Keys.AnyPlatform] = new Prowl.Echo.EchoObject(false);
        settings[otherPlatform] = new Prowl.Echo.EchoObject(true);
        string other = Path.Combine(Project.AssetsPath, "Plugins", "A", "Common.dll");
        MetaFile.Write(MetaFile.GetMetaPath(other), MetaFile.CreateNew("PluginImporter", 1, settings));
        WriteScript("UsesCommon.cs", "public class UsesCommon { public CommonB.B Value; }");

        ScriptCompiler.CompileResult compile = ScriptCompiler.CompileAll(Project);

        Assert.True(compile.Success, $"Compile failed:\n{compile.Errors}\n{compile.Output}");
    }

    [Theory]
    [InlineData("none", "linux-arm64")]
    [InlineData("default", "linux-arm64")]
    [InlineData("linux-x64", "linux-x64")]
    [InlineData("chosen", "linux-x64")]
    public void RuntimeFolderSetsANativesCpuUnlessItsMetaChoseOne(string meta, string rid)
    {
        Assert.Equal(rid, ScanNative(Path.Combine("runtimes", "linux-arm64", "native"), meta).RuntimeIdentifierFor(BuildPlatforms.Linux));
    }

    [Fact]
    public void NativesUnderAnOsOnlyRuntimeFolderTakeItsPlatformForAnyCpu()
    {
        PluginInfo plugin = ScanNative(Path.Combine("runtimes", "osx", "native"), "none");

        Assert.True(plugin.AppliesToBuild(BuildPlatforms.MacOS));
        Assert.False(plugin.AppliesToBuild(BuildPlatforms.Windows));
        Assert.Equal("AnyCPU", plugin.Cpu);
    }

    [Fact]
    public void ABuildTakesOnlyTheRuntimeFolderNativeOfItsOwnCpu()
    {
        ScanNative(Path.Combine("runtimes", "linux-x64", "native"), "none");
        ScanNative(Path.Combine("runtimes", "linux-arm64", "native"), "none");

        foreach (string arch in new[] { "x64", "arm64" })
        {
            PluginInfo chosen = Assert.Single(PluginScanner.ForBuild(PluginScanner.ScanAll(Project, Prowl.Editor.Packages.EditorOnlyPackages.None), BuildPlatforms.Linux, arch));
            Assert.Equal("linux-" + arch, chosen.RuntimeIdentifierFor(BuildPlatforms.Linux, arch));
        }
    }

    [Fact]
    public void AUserNativeSetToTheWrongCpuStillReachesTheBuild()
    {
        ScanNative("", "arm64");

        Assert.Equal("arm64", Assert.Single(PluginScanner.ForBuild(PluginScanner.ScanAll(Project, Prowl.Editor.Packages.EditorOnlyPackages.None), BuildPlatforms.Linux, "x64")).Cpu);
    }

    [Theory]
    [InlineData("none", true)]
    [InlineData("default", true)]
    [InlineData("without the key", true)]
    [InlineData("off", false)]
    public void AManagedPluginIsKeptWholeInNativeAotUnlessItsMetaTurnsThatOff(string meta, bool kept)
    {
        CopyIntoAssets(typeof(PluginInfo).Assembly.Location, Path.Combine("Plugins", "Managed.dll"));
        if (meta != "none")
        {
            Prowl.Echo.EchoObject settings = new Importers.PluginImporter().DefaultSettings()!;
            Assert.True(settings[PluginInfo.Keys.KeepWholeInNativeAot].BoolValue);
            if (meta == "without the key") settings.Remove(PluginInfo.Keys.KeepWholeInNativeAot);
            if (meta == "off") settings[PluginInfo.Keys.KeepWholeInNativeAot] = new Prowl.Echo.EchoObject(false);
            MetaFile.Write(MetaFile.GetMetaPath(AssetAbsolutePath("Plugins/Managed.dll")), MetaFile.CreateNew("PluginImporter", 1, settings));
        }

        PluginInfo plugin = Assert.Single(PluginScanner.ScanAll(Project, Prowl.Editor.Packages.EditorOnlyPackages.None));

        Assert.True(plugin.IsManaged);
        Assert.Equal(kept, plugin.KeepWholeInNativeAot);
    }

    private PluginInfo ScanNative(string folder, string meta)
    {
        string dir = Path.Combine(Project.AssetsPath, "Plugins", folder);
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "libacme.so");
        File.WriteAllBytes(file, [0x7f, (byte)'E', (byte)'L', (byte)'F', 0, 0, 0, 0]);
        if (meta != "none")
        {
            Prowl.Echo.EchoObject settings = new Importers.PluginImporter().DefaultSettings()!;
            if (meta == "arm64") settings[PluginInfo.Keys.Cpu] = new Prowl.Echo.EchoObject("arm64");
            if (meta == "chosen") settings[PluginInfo.Keys.PlatformChosen] = new Prowl.Echo.EchoObject(true);
            if (meta == "linux-x64")
            {
                settings[PluginInfo.Keys.AnyPlatform] = new Prowl.Echo.EchoObject(false);
                settings[PluginInfo.Keys.Linux] = new Prowl.Echo.EchoObject(true);
            }
            MetaFile.Write(MetaFile.GetMetaPath(file), MetaFile.CreateNew("PluginImporter", 1, settings));
        }
        return PluginScanner.ScanAll(Project, Prowl.Editor.Packages.EditorOnlyPackages.None).Single(p => p.AbsolutePath == file);
    }
}
