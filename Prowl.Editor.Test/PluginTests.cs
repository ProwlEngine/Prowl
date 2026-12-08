// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Linq;

using Prowl.Editor.Projects.Scripting;
using Prowl.Editor.Projects.Settings;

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

    // LoadAssemblies keeps its context in statics, which would make a later test's first load look like a hot reload.
    private static void ForgetLoadedScripts()
    {
        const System.Reflection.BindingFlags Flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        Type manager = typeof(ScriptAssemblyManager);
        ((System.Collections.IList)manager.GetField("s_scriptAssemblies", Flags)!.GetValue(null)!).Clear();
        var context = (System.Runtime.Loader.AssemblyLoadContext?)manager.GetField("s_scriptContext", Flags)!.GetValue(null);
        manager.GetField("s_scriptContext", Flags)!.SetValue(null, null);
        context?.Unload();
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

        string outDir = RunBuild(AuthorEmptyScene());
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

        string outDir = RunBuild(AuthorEmptyScene());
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

        string outDir = RunBuild(AuthorEmptyScene());
        try
        {
            string rid = OperatingSystem.IsLinux() ? "linux-x64" : "win-x64";
            string placed = Path.Combine(outDir, "runtimes", rid, "native", nativeName);
            Assert.True(File.Exists(placed), $"Native plugin not placed at {placed}.");
        }
        finally { TryDeleteDir(outDir); }
    }

    // Two managed plugins with the same file name must not crash the compile (previously threw from ToDictionary).
    [Fact]
    public void DuplicateManagedPluginFilenames_DoNotCrashCompile()
    {
        CopyIntoAssets(CompileLibrary("Common", "namespace CommonA { public class A { } }"), Path.Combine("Plugins", "A", "Common.dll"));
        CopyIntoAssets(CompileLibrary("Common", "namespace CommonB { public class B { } }"), Path.Combine("Plugins", "B", "Common.dll"));

        Exception? ex = Record.Exception(() => ScriptCompiler.CompileAll(Project));
        Assert.Null(ex);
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

    [Fact]
    public void NativesUnderRuntimeFoldersTakeTheirPlatformAndCpuFromThem()
    {
        foreach (string rid in new[] { "linux-x64", "linux-arm64" })
        {
            string dir = Path.Combine(Project.AssetsPath, "Plugins", "runtimes", rid, "native");
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "libacme.so"), [0x7f, (byte)'E', (byte)'L', (byte)'F', 0, 0, 0, 0]);
        }

        List<PluginInfo> plugins = PluginScanner.ScanAll(Project, Prowl.Editor.Packages.EditorOnlyPackages.None);

        Assert.Equal(["linux-arm64", "linux-x64"], plugins.Select(p => p.RuntimeIdentifierFor(BuildPlatforms.Linux)).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(plugins, p => p.AppliesToBuild(BuildPlatforms.Windows));
    }

    [Fact]
    public void RuntimeFolderWinsOverDefaultMetaSettings()
    {
        string dir = Path.Combine(Project.AssetsPath, "Plugins", "runtimes", "linux-arm64", "native");
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "libacme.so");
        File.WriteAllBytes(file, [0x7f, (byte)'E', (byte)'L', (byte)'F', 0, 0, 0, 0]);
        MetaFile.Write(MetaFile.GetMetaPath(file), MetaFile.CreateNew("PluginImporter", 1, new Importers.PluginImporter().DefaultSettings()));

        PluginInfo plugin = PluginScanner.ScanAll(Project, Prowl.Editor.Packages.EditorOnlyPackages.None).Single();

        Assert.Equal("linux-arm64", plugin.RuntimeIdentifierFor(BuildPlatforms.Linux));
        Assert.False(plugin.AppliesToBuild(BuildPlatforms.Windows));
    }

    [Fact]
    public void MetaPlatformSettingsWinOverTheRuntimeFolder()
    {
        string dir = Path.Combine(Project.AssetsPath, "Plugins", "runtimes", "linux-arm64", "native");
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "libacme.so");
        File.WriteAllBytes(file, [0x7f, (byte)'E', (byte)'L', (byte)'F', 0, 0, 0, 0]);
        Prowl.Echo.EchoObject settings = new Importers.PluginImporter().DefaultSettings()!;
        settings[PluginInfo.Keys.AnyPlatform] = new Prowl.Echo.EchoObject(false);
        settings[PluginInfo.Keys.Linux] = new Prowl.Echo.EchoObject(true);
        settings[PluginInfo.Keys.Cpu] = new Prowl.Echo.EchoObject("x64");
        MetaFile.Write(MetaFile.GetMetaPath(file), MetaFile.CreateNew("PluginImporter", 1, settings));

        Assert.Equal("linux-x64", PluginScanner.ScanAll(Project, Prowl.Editor.Packages.EditorOnlyPackages.None).Single().RuntimeIdentifierFor(BuildPlatforms.Linux));
    }

    [Fact]
    public void AChosenAnyPlatformX64WinsOverTheRuntimeFolder()
    {
        string dir = Path.Combine(Project.AssetsPath, "Plugins", "runtimes", "linux-arm64", "native");
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "libacme.so");
        File.WriteAllBytes(file, [0x7f, (byte)'E', (byte)'L', (byte)'F', 0, 0, 0, 0]);
        Prowl.Echo.EchoObject settings = new Importers.PluginImporter().DefaultSettings()!;
        settings[PluginInfo.Keys.PlatformChosen] = new Prowl.Echo.EchoObject(true);
        MetaFile.Write(MetaFile.GetMetaPath(file), MetaFile.CreateNew("PluginImporter", 1, settings));

        PluginInfo plugin = PluginScanner.ScanAll(Project, Prowl.Editor.Packages.EditorOnlyPackages.None).Single();

        Assert.Equal("linux-x64", plugin.RuntimeIdentifierFor(BuildPlatforms.Linux));
        Assert.False(plugin.CpuFromRuntimeFolder);
    }

    [Fact]
    public void NativesUnderAnOsOnlyRuntimeFolderTakeItsPlatformForAnyCpu()
    {
        string dir = Path.Combine(Project.AssetsPath, "Plugins", "runtimes", "osx", "native");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "libacme.dylib"), [0xcf, 0xfa, 0xed, 0xfe, 0, 0, 0, 0]);

        PluginInfo plugin = PluginScanner.ScanAll(Project, Prowl.Editor.Packages.EditorOnlyPackages.None).Single();

        Assert.True(plugin.AppliesToBuild(BuildPlatforms.MacOS));
        Assert.False(plugin.AppliesToBuild(BuildPlatforms.Windows));
        Assert.False(plugin.AnyPlatform);
        Assert.Equal("AnyCPU", plugin.Cpu);
    }

    [Fact]
    public void ABuildTakesOnlyTheRuntimeFolderNativeOfItsOwnCpu()
    {
        foreach (string rid in new[] { "linux-x64", "linux-arm64" })
        {
            string dir = Path.Combine(Project.AssetsPath, "Plugins", "runtimes", rid, "native");
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "libacme.so"), [0x7f, (byte)'E', (byte)'L', (byte)'F', 0, 0, 0, 0]);
        }

        List<PluginInfo> plugins = PluginScanner.ScanAll(Project, Prowl.Editor.Packages.EditorOnlyPackages.None);

        foreach (string arch in new[] { "x64", "arm64" })
        {
            PluginInfo chosen = Assert.Single(PluginScanner.ForBuild(plugins, BuildPlatforms.Linux, arch));
            Assert.Equal("linux-" + arch, chosen.RuntimeIdentifierFor(BuildPlatforms.Linux, arch));
        }
    }

    [Fact]
    public void AUserNativeSetToTheWrongCpuStillReachesTheBuild()
    {
        string dir = Path.Combine(Project.AssetsPath, "Plugins");
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "libacme.so");
        File.WriteAllBytes(file, [0x7f, (byte)'E', (byte)'L', (byte)'F', 0, 0, 0, 0]);
        Prowl.Echo.EchoObject settings = new Importers.PluginImporter().DefaultSettings()!;
        settings[PluginInfo.Keys.Cpu] = new Prowl.Echo.EchoObject("arm64");
        MetaFile.Write(MetaFile.GetMetaPath(file), MetaFile.CreateNew("PluginImporter", 1, settings));

        PluginInfo plugin = Assert.Single(PluginScanner.ForBuild(PluginScanner.ScanAll(Project, Prowl.Editor.Packages.EditorOnlyPackages.None), BuildPlatforms.Linux, "x64"));
        Assert.Equal("arm64", plugin.Cpu);
    }
}
