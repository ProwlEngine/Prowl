// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Prowl.Editor.Packages;
using Prowl.Editor.Projects.Scripting;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>Scripts and source generators that come from a package folder take part in the script compile.</summary>
public class PackageCompileTests : EditorTestHarness
{
    private const string GeneratorSource = """
        using Microsoft.CodeAnalysis;
        [Generator]
        public class G : ISourceGenerator
        {
            public void Initialize(GeneratorInitializationContext context) { }
            public void Execute(GeneratorExecutionContext context)
                => context.AddSource("Gen.g.cs", "public static class FromGenerator { public const int Value = 7; }");
        }
        """;

    public PackageCompileTests()
    {
        EditorRegistries.Initialize();
        EditorRegistries.OnProjectOpened();
    }

    private static void EmitGenerator(string path, string source = GeneratorSource)
    {
        string trusted = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
        var refs = trusted.Split(Path.PathSeparator).Select(p => MetadataReference.CreateFromFile(p)).ToList();
        refs.Add(MetadataReference.CreateFromFile(typeof(ISourceGenerator).Assembly.Location));
        CSharpCompilation compilation = CSharpCompilation.Create("PackageGen", [CSharpSyntaxTree.ParseText(source)], refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var result = compilation.Emit(path);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
    }

    [Fact]
    public void PackageScriptCompilesAgainstTheGeneratorOfAPackage()
    {
        string package = Path.Combine(Project.PackagesPath, "com.acme.gen");
        Directory.CreateDirectory(Path.Combine(package, "Runtime"));
        File.WriteAllText(Path.Combine(package, "package.json"), """{ "name": "com.acme.gen", "version": "1.0.0" }""");
        File.WriteAllText(Path.Combine(package, "Runtime", "Use.cs"), "public static class Use { public static int Value => FromGenerator.Value; }");
        EmitGenerator(Path.Combine(package, "Analyzers", "PackageGen.dll"));

        ScriptCompiler.CompileResult compile = ScriptCompiler.CompileAll(Project);

        Assert.True(compile.Success, $"Compile failed:\n{compile.Errors}\n{compile.Output}");
    }

    [Fact]
    public void GeneratorReplacedInPlaceIsPickedUp()
    {
        string package = Path.Combine(Project.PackagesPath, "com.acme.gen");
        string use = Path.Combine(package, "Runtime", "Use.cs");
        string generator = Path.Combine(package, "Analyzers", "PackageGen.dll");
        Directory.CreateDirectory(Path.Combine(package, "Runtime"));
        File.WriteAllText(Path.Combine(package, "package.json"), """{ "name": "com.acme.gen", "version": "1.0.0" }""");
        File.WriteAllText(use, "public static class Use { public static int Value => FromGenerator.Value; }");
        EmitGenerator(generator);
        ScriptCompiler.CompileResult first = ScriptCompiler.CompileAll(Project);
        Assert.True(first.Success, $"Compile failed: {first.Errors}");

        EmitGenerator(generator, GeneratorSource.Replace("FromGenerator", "FromNewGenerator"));
        File.SetLastWriteTimeUtc(generator, DateTime.UtcNow.AddMinutes(1));
        File.WriteAllText(use, "public static class Use { public static int Value => FromNewGenerator.Value; }");
        ScriptCompiler.CompileResult second = ScriptCompiler.CompileAll(Project);

        Assert.True(second.Success, $"Compile failed: {second.Errors}");
    }

    [Fact]
    public void EditorOnlyPackageScriptsCompileIntoTheEditorAssemblyWithTheirPlugins()
    {
        string package = Path.Combine(Project.PackagesPath, "com.acme.tool");
        Directory.CreateDirectory(Path.Combine(package, "Runtime"));
        Directory.CreateDirectory(Path.Combine(package, "Plugins"));
        File.WriteAllText(Path.Combine(package, "package.json"), """{ "name": "com.acme.tool", "version": "1.0.0" }""");
        File.WriteAllText(Path.Combine(package, "Runtime", "Use.cs"), "public static class UseTool { public static int Value => ToolLib.Value; }");
        File.WriteAllText(Path.Combine(Project.PackagesPath, "manifest.json"), """{ "dependencies": {}, "editorOnly": ["com.acme.tool"] }""");

        string trusted = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
        CSharpCompilation lib = CSharpCompilation.Create("ToolLib", [CSharpSyntaxTree.ParseText("public static class ToolLib { public const int Value = 3; }", cancellationToken: TestContext.Current.CancellationToken)],
            trusted.Split(Path.PathSeparator).Select(p => MetadataReference.CreateFromFile(p)), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.True(lib.Emit(Path.Combine(package, "Plugins", "ToolLib.dll"), cancellationToken: TestContext.Current.CancellationToken).Success);

        ScriptCompiler.CompileResult compile = ScriptCompiler.CompileAll(Project);

        Assert.True(compile.Success, $"Compile failed:\n{compile.Errors}\n{compile.Output}");
    }
    [Fact]
    public void ScriptsInAFolderThatIsNotAPackageAreNotCompiled()
    {
        string stray = Path.Combine(Project.PackagesPath, "stray");
        Directory.CreateDirectory(stray);
        File.WriteAllText(Path.Combine(stray, "Stray.cs"), "public class Stray { }");

        Assert.DoesNotContain(ScriptCompiler.EnumerateScripts(Project), f => f.EndsWith("Stray.cs"));
    }

    [Fact]
    public void AnAssemblyLoadedForScriptsIsNotProvidedByTheEditor()
    {
        var lib = CSharpCompilation.Create("Acme.ScriptLoaded", [CSharpSyntaxTree.ParseText("[assembly: System.Reflection.AssemblyVersion(\"9.0.0.0\")] public class X { }", cancellationToken: TestContext.Current.CancellationToken)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(p => MetadataReference.CreateFromFile(p)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        Assert.True(lib.Emit(image, cancellationToken: TestContext.Current.CancellationToken).Success);
        image.Position = 0;
        var context = new System.Runtime.Loader.AssemblyLoadContext("scripts", isCollectible: true);
        try
        {
            context.LoadFromStream(image);

            Assert.Null(Prowl.Editor.Packages.NuGetSource.ProvidedVersion("Acme.ScriptLoaded"));
        }
        finally { context.Unload(); }
    }

    private string Package(string name)
    {
        string folder = Path.Combine(Project.PackagesPath, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "package.json"), $$"""{ "name": "{{name}}", "version": "1.0.0" }""");
        return folder;
    }

    private static void Emit(string path, string assemblyName, string source, params string[] references)
    {
        string trusted = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
        var refs = trusted.Split(Path.PathSeparator).Select(p => MetadataReference.CreateFromFile(p)).ToList();
        refs.Add(MetadataReference.CreateFromFile(typeof(ISourceGenerator).Assembly.Location));
        refs.AddRange(references.Select(r => MetadataReference.CreateFromFile(r)));
        CSharpCompilation compilation = CSharpCompilation.Create(assemblyName, [CSharpSyntaxTree.ParseText(source, cancellationToken: TestContext.Current.CancellationToken)], refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Assert.True(compilation.Emit(path, cancellationToken: TestContext.Current.CancellationToken).Success);
    }

    // The second package's helper is left out of the analyzer list, as the first package has one of its name.
    [Fact]
    public void AHelperBesideAGeneratorUpdatedInPlaceIsPickedUp()
    {
        string a = Package("com.acme.a");
        string b = Package("com.acme.b");
        Emit(Path.Combine(a, "Analyzers", "Helper.dll"), "Helper", "public static class Helper { public static string Suffix => \"A\"; }");
        string helper = Path.Combine(b, "Analyzers", "Helper.dll");
        Emit(helper, "Helper", "public static class Helper { public static string Suffix => \"One\"; }");
        Emit(Path.Combine(b, "Analyzers", "HelperGen.dll"), "HelperGen", """
            using Microsoft.CodeAnalysis;
            [Generator]
            public class G : ISourceGenerator
            {
                public void Initialize(GeneratorInitializationContext context) { }
                public void Execute(GeneratorExecutionContext context)
                    => context.AddSource("Gen.g.cs", "public static class From" + Helper.Suffix + " { public const int Value = 1; }");
            }
            """, helper);
        string use = Path.Combine(b, "Use.cs");
        File.WriteAllText(use, "public static class Use { public static int V => FromOne.Value; }");
        ScriptCompiler.CompileResult first = ScriptCompiler.CompileAll(Project);
        Assert.True(first.Success, first.Errors);

        Emit(helper, "Helper", "public static class Helper { public static string Suffix => \"Two\"; }");
        File.SetLastWriteTimeUtc(helper, DateTime.UtcNow.AddMinutes(1));
        File.WriteAllText(use, "public static class Use { public static int V => FromTwo.Value; }");
        ScriptCompiler.CompileResult second = ScriptCompiler.CompileAll(Project);

        Assert.True(second.Success, second.Errors);
    }

    [Fact]
    public void SameGeneratorInTwoPackagesRunsOnce()
    {
        string b = Package("com.acme.B");
        string a = Package("com.acme.a");
        EmitGenerator(Path.Combine(b, "Analyzers", "PackageGen.dll"));
        EmitGenerator(Path.Combine(a, "Analyzers", "PackageGen.dll"));
        File.WriteAllText(Path.Combine(a, "Use.cs"), "public static class Use { public static int V => FromGenerator.Value; }");

        ScriptCompiler.CompileResult compile = ScriptCompiler.CompileAll(Project);

        Assert.True(compile.Success, compile.Errors);
        Assert.Equal([a, b], Project.PackageFolders());
    }

    [Fact]
    public void UnreadableManifestFailsTheCompileAndThePlayerBuild()
    {
        File.WriteAllText(Path.Combine(Project.AssetsPath, "A.cs"), "public static class A { }");
        File.WriteAllText(Path.Combine(Project.PackagesPath, "manifest.json"),
            "<<<<<<< HEAD\n{ \"dependencies\": {}, \"editorOnly\": [\"com.acme.tool\"] }\n=======\n{ \"dependencies\": {} }\n>>>>>>> other\n");

        ScriptCompiler.CompileResult editor = ScriptCompiler.CompileAll(Project);
        ScriptCompiler.PlayerCompileResult player = ScriptCompiler.CompileForPlayer(Project, BuildPlatforms.Windows, ["PROWL"],
            Projects.Settings.BuildConfiguration.Release, Path.Combine(Project.TempPath, "PlayerScripts"));

        Assert.False(editor.Success);
        Assert.Contains("manifest.json", editor.Errors);
        Assert.False(player.Result.Success);
        Assert.Contains("manifest.json", player.Result.Errors);
        Assert.Contains("manifest.json", Assert.Throws<InvalidOperationException>(() => PluginScanner.ScanAll(Project)).Message);
    }

    [Fact]
    public void UnreadableManifestStillLoadsTheAssembliesTheLastCompileBuilt()
    {
        string tool = Package("com.acme.tool");
        File.WriteAllText(Path.Combine(tool, "ToolThing.cs"), "public static class ToolThing { }");
        File.WriteAllText(Path.Combine(Project.AssetsPath, "A.cs"), "public static class A { }");
        string manifest = Path.Combine(Project.PackagesPath, "manifest.json");
        File.WriteAllText(manifest, """{ "dependencies": {}, "editorOnly": ["com.acme.tool"] }""");
        ScriptCompiler.CompileResult compile = ScriptCompiler.CompileAll(Project);
        Assert.True(compile.Success, compile.Errors);
        List<string> built = ScriptCompiler.GetEditorAssemblyPaths(Project);

        File.WriteAllText(manifest, "<<<<<<< HEAD\n{ \"dependencies\": {} }\n=======\n{ }\n>>>>>>> other\n");

        Assert.Equal(built, ScriptCompiler.GetEditorAssemblyPaths(Project).Where(File.Exists));
    }

    [Fact]
    public async Task OpeningWaitsForTheRestore()
    {
        var source = new FakePackageSource();
        PackageSources.Register(source);
        source.Publish("com.acme.openwait", "1.0.0", new() { ["package.json"] = """{ "name": "com.acme.openwait", "version": "1.0.0" }""" });
        PackageTestBed.Run(PackageManager.Attach(Project, new TestPackageHost(), Path.Combine(Project.TempPath, "cache")).Add("fake:com.acme.openwait", "1.0.0"));
        PackageManager.Detach();
        PackageFiles.DeleteDirectory(Path.Combine(Project.PackagesPath, "com.acme.openwait"));
        source.Offline = true;
        source.ResolveGate = new TaskCompletionSource();
        try
        {
            PackageManager manager = EditorPackageHost.AttachTo(Project);
            Assert.True(EditorPackageHost.AwaitingOpenRestore);
            EditorPackageHost.Tick();
            PackageOperation restore = manager.ActiveOperation!;
            Assert.NotNull(restore);
            EditorPackageHost.Tick();
            Assert.True(EditorPackageHost.AwaitingOpenRestore);

            source.ResolveGate.SetResult();
            await restore.Completion.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            EditorPackageHost.Tick();

            Assert.False(EditorPackageHost.AwaitingOpenRestore);
        }
        finally { PackageManager.Detach(); }
    }

    [Fact]
    public void ABuildStopsOnAPackageTheProjectNoLongerLists()
    {
        var source = new FakePackageSource();
        PackageSources.Register(source);
        source.Publish("com.acme.unlisted", "1.0.0", new() { ["package.json"] = """{ "name": "com.acme.unlisted", "version": "1.0.0" }""" });
        PackageTestBed.Run(PackageManager.Attach(Project, new TestPackageHost(), Path.Combine(Project.TempPath, "cache")).Add("fake:com.acme.unlisted", "1.0.0"));
        PackageManager.Detach();
        string manifestPath = Path.Combine(Project.PackagesPath, "manifest.json");
        var manifest = ProjectManifest.Load(manifestPath);
        manifest.Dependencies.Remove("com.acme.unlisted");
        manifest.Save(manifestPath);
        try
        {
            Assert.False(EditorPackageHost.RestoreForBuild(Project));
            Assert.Equal(FolderState.Unlisted, PackageManager.Instance!.Find("com.acme.unlisted")!.State);
        }
        finally { PackageManager.Detach(); }
    }

    [Fact]
    public void ABuildGoesOnPastALockEntryWhoseFolderIsGone()
    {
        var source = new FakePackageSource();
        PackageSources.Register(source);
        source.Publish("com.acme.gone", "1.0.0", new() { ["package.json"] = """{ "name": "com.acme.gone", "version": "1.0.0" }""" });
        PackageTestBed.Run(PackageManager.Attach(Project, new TestPackageHost(), Path.Combine(Project.TempPath, "cache")).Add("fake:com.acme.gone", "1.0.0"));
        PackageManager.Detach();
        string manifestPath = Path.Combine(Project.PackagesPath, "manifest.json");
        var manifest = ProjectManifest.Load(manifestPath);
        manifest.Dependencies.Remove("com.acme.gone");
        manifest.Save(manifestPath);
        PackageFiles.DeleteDirectory(Path.Combine(Project.PackagesPath, "com.acme.gone"));
        try
        {
            Assert.True(EditorPackageHost.RestoreForBuild(Project));
        }
        finally { PackageManager.Detach(); }
    }

    [Fact]
    public void ABuildGoesOnPastAnUnusableLockEntryWhoseFolderIsGone()
    {
        string lockPath = Path.Combine(Project.PackagesPath, "packages-lock.json");
        var lockFile = new PackageLock();
        lockFile.Packages["Not A Name"] = new PackageLockEntry { Spec = "fake:Not A Name", Pin = "1.0.0" };
        lockFile.Save(lockPath);
        try
        {
            Assert.True(EditorPackageHost.RestoreForBuild(Project));
        }
        finally { PackageManager.Detach(); }
    }

    [Fact]
    public void RuntimeAssemblyReferencingAnEditorOnlyPackageFails()
    {
        string tool = Package("com.acme.tool");
        new AssemblyDefinition { Name = "Acme.Tool" }.WriteToFile(Path.Combine(tool, "Acme.Tool" + AssemblyDefinitionDatabase.Extension));
        File.WriteAllText(Path.Combine(tool, "ToolThing.cs"), "public static class ToolThing { public const int V = 1; }");
        File.WriteAllText(Path.Combine(Project.PackagesPath, "manifest.json"), """{ "dependencies": {}, "editorOnly": ["com.acme.tool"] }""");
        WriteAssemblyDefinition("Game", new AssemblyDefinition { Name = "Acme.Game", References = { "Acme.Tool" } });
        WriteScript(Path.Combine("Game", "Use.cs"), "public static class Use { public static int V => ToolThing.V; }");

        ScriptCompiler.CompileResult compile = ScriptCompiler.CompileAll(Project);

        Assert.False(compile.Success);
        Assert.Contains("Acme.Tool, which is editor-only", compile.Errors);
    }

    [Fact]
    public void GeneratorsReadThePackagesCompilerVisibleProperties()
    {
        string package = Package("com.acme.gen");
        EmitGenerator(Path.Combine(package, "Analyzers", "PackageGen.dll"), """
            using Microsoft.CodeAnalysis;
            [Generator]
            public class G : ISourceGenerator
            {
                public void Initialize(GeneratorInitializationContext context) { }
                public void Execute(GeneratorExecutionContext context)
                {
                    context.AnalyzerConfigOptions.GlobalOptions.TryGetValue("build_property.AcmeGreeting", out string greeting);
                    context.AddSource("Gen.g.cs", $"public static class Greeting {{ public const int {greeting} = 1; }}");
                }
            }
            """);
        string build = Path.Combine(package, Prowl.Ember.Weavers.MSBuild.PackageBuildFiles.Folder, "build");
        Directory.CreateDirectory(build);
        File.WriteAllText(Path.Combine(build, "com.acme.gen.props"), """
            <Project>
              <PropertyGroup><AcmeWord>hello</AcmeWord><AcmeGreeting Condition="'$(AcmeGreeting)' == ''">$(AcmeWord)_there</AcmeGreeting></PropertyGroup>
              <ItemGroup><CompilerVisibleProperty Include="AcmeGreeting" /></ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(package, "Use.cs"), "public static class Use { public static int V => Greeting.hello_there; }");

        ScriptCompiler.CompileResult compile = ScriptCompiler.CompileAll(Project);

        Assert.True(compile.Success, compile.Errors);
    }
    [Fact]
    public void AnUnreadableManifestStillLoadsTheLastGoodAssemblies()
    {
        File.WriteAllText(Path.Combine(Project.AssetsPath, "A.cs"), "public static class A { }");
        File.WriteAllText(Path.Combine(Project.PackagesPath, "manifest.json"), "{ broken");

        Assert.NotEmpty(ScriptCompiler.GetEditorAssemblyPaths(Project));
    }

}
