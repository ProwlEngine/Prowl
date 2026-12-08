// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Reflection;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Mono.Cecil;

using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Scripting;
using Prowl.Editor.Projects.Settings;
using Prowl.Ember.Tests.Weavers;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>
/// Weaved scripts through the real compile paths. "prowl" is a native Ember weaver, "fody" runs a Fody weaver through the Fody
/// package's task, and "tool" runs a package's MSBuild target that calls a tool. All move a method's body into a __UserCode_ helper.
/// </summary>
[Trait("Category", "Build")]
public class PackageWeaverBuildTests : EditorTestHarness
{
    private const string Weave = """
        using Mono.Cecil;
        using Mono.Cecil.Cil;
        public static class Weave
        {
            public static void Apply(ModuleDefinition module)
            {
                foreach (var type in module.Types.Where(t => t.Methods.Any(m => m.Name == "Bonus")))
                {
                    var original = type.Methods.First(m => m.Name == "Bonus");
                    var user = new MethodDefinition("__UserCode_Bonus", MethodAttributes.Private | MethodAttributes.HideBySig, original.ReturnType);
                    foreach (var i in original.Body.Instructions) user.Body.Instructions.Add(i);
                    type.Methods.Add(user);
                    original.DebugInformation.SequencePoints.Clear();
                    original.Body.Instructions.Clear();
                    var il = original.Body.GetILProcessor();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Call, user);
                    il.Emit(OpCodes.Ldc_I4, 10);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Ret);
                }
            }
        }
        """;

    private const string FodyWeaver = """
        public class ModuleWeaver : Fody.BaseModuleWeaver
        {
            public override void Execute() => Weave.Apply(ModuleDefinition);
            public override System.Collections.Generic.IEnumerable<string> GetAssembliesForScanning() => [];
        }
        """;

    private const string NativeWeaver = """
        [Prowl.Ember.Weavers.Weaver]
        public class NativeWeave : Prowl.Ember.Weavers.IWeaver
        {
            public void Execute(Prowl.Ember.Weavers.WeaveContext context) => Weave.Apply(context.Module);
        }
        """;

    private const string ToolProgram = """
        using Mono.Cecil;
        var module = ModuleDefinition.ReadModule(args[0], new ReaderParameters { ReadWrite = true, ReadSymbols = true });
        Weave.Apply(module);
        module.Write(new WriterParameters { WriteSymbols = true, SymbolWriterProvider = new Mono.Cecil.Cil.EmbeddedPortablePdbWriterProvider() });
        """;

    public PackageWeaverBuildTests()
    {
        EditorRegistries.Initialize();
        EditorRegistries.OnProjectOpened();
    }

    private void InstallWeaver(string style, int bonus = 10)
    {
        if (style == "prowl")
        {
            PackageWeaverTests.InstallNativeWeaver(Project.PackagesPath, "com.acme.weave", Weave.Replace("Ldc_I4, 10", $"Ldc_I4, {bonus}") + NativeWeaver);
            return;
        }
        if (style == "fody")
        {
            PackageWeaverTests.InstallFody(Project.PackagesPath);
            PackageWeaverTests.InstallWeaver(Project.PackagesPath, "com.acme.weave", "Acme.Fody.dll",
                WeaverTestBase.Emit("Acme.Fody", Weave + FodyWeaver, PackageWeaverTests.FodyReferences));
            return;
        }

        string package = Path.Combine(Project.PackagesPath, "com.acme.weave");
        string tools = Path.Combine(package, Prowl.Editor.Packages.PackageBuildFiles.Folder, "tools");
        string build = Path.Combine(package, Prowl.Editor.Packages.PackageBuildFiles.Folder, "build");
        Directory.CreateDirectory(tools);
        Directory.CreateDirectory(build);
        File.WriteAllText(Path.Combine(package, "package.json"), """{ "name": "com.acme.weave", "version": "1.0.0" }""");
        Assembly cecil = typeof(ModuleDefinition).Assembly;
        var compilation = CSharpCompilation.Create("WeaveTool",
            [CSharpSyntaxTree.ParseText("global using System.Linq;\n" + Weave), CSharpSyntaxTree.ParseText(ToolProgram)],
            WeaverTestBase.Trusted.Append(cecil.Location).Select(p => MetadataReference.CreateFromFile(p)),
            new CSharpCompilationOptions(OutputKind.ConsoleApplication));
        var result = compilation.Emit(Path.Combine(tools, "WeaveTool.dll"));
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        File.Copy(cecil.Location, Path.Combine(tools, "Mono.Cecil.dll"), overwrite: true);
        int major = Environment.Version.Major;
        File.WriteAllText(Path.Combine(tools, "WeaveTool.runtimeconfig.json"),
            $$"""{ "runtimeOptions": { "tfm": "net{{major}}.0", "framework": { "name": "Microsoft.NETCore.App", "version": "{{major}}.0.0" } } }""");
        File.WriteAllText(Path.Combine(build, "com.acme.weave.targets"), """
            <Project>
              <Target Name="Weave" AfterTargets="AfterCompile">
                <Exec Command="dotnet &quot;$(MSBuildThisFileDirectory)../tools/WeaveTool.dll&quot; &quot;@(IntermediateAssembly)&quot;" />
              </Target>
            </Project>
            """);
    }

    private static string Enemy(int bonus, string extra = "")
        => $"using Prowl.Runtime; public class Enemy : Component {{ public int Hp; {extra} public int Bonus() => {bonus}; }}";

    private static int Bonus(Type type, Component instance) => (int)type.GetMethod("Bonus")!.Invoke(instance, null)!;

    // The weaved type is recompiled and migrated: state carries over, and the helper the weaver added does not trip the migration.
    [Theory]
    [InlineData("prowl")]
    [InlineData("fody")]
    [InlineData("tool")]
    public void WeavedComponent_SurvivesHotReload(string style)
    {
        InstallWeaver(style);
        Assembly v1 = CompileGameAssembly("Enemy.cs", Enemy(1));
        Type enemyV1 = v1.GetType("Enemy")!;
        Assert.NotNull(enemyV1.GetMethod("__UserCode_Bonus", BindingFlags.NonPublic | BindingFlags.Instance));

        var scene = new Scene(SceneMode.Edit);
        var go = new GameObject("A");
        Component a = go.AddComponent(enemyV1);
        enemyV1.GetField("Hp")!.SetValue(a, 100);
        scene.Add(go);
        Assert.Equal(11, Bonus(enemyV1, a));

        Assembly v2 = CompileGameAssembly("Enemy.cs", Enemy(2, "public int Shield;"));
        Type enemyV2 = v2.GetType("Enemy")!;
        var problems = new List<string>();
        void Capture(LogEvent e) { if (e.Severity is LogSeverity.Error or LogSeverity.Warning) lock (problems) problems.Add(e.Message); }
        Debug.OnLog += Capture;
        try { SceneHotReload.Migrate(scene, v1, v2); }
        finally { Debug.OnLog -= Capture; }

        Component migrated = go.GetComponents().Single();
        Assert.Same(enemyV2, migrated.GetType());
        Assert.Equal(100, enemyV2.GetField("Hp")!.GetValue(migrated));
        Assert.Equal(0, enemyV2.GetField("Shield")!.GetValue(migrated));
        Assert.Equal(12, Bonus(enemyV2, migrated));
        // The editor's own types report some diagnostics on every reload. Only ones about the weaved type count here.
        Assert.DoesNotContain(problems, p => p.Contains("Enemy") && !p.Contains("EMB3003"));
    }

    [Theory]
    [InlineData("prowl")]
    [InlineData("fody")]
    [InlineData("tool")]
    public void PlayerBuild_ShipsTheWeavedAssembly(string style)
    {
        InstallWeaver(style);
        WriteScript("Enemy.cs", Enemy(1));

        string outDir = Path.Combine(Project.RootPath, "Temp", "PlayerScripts");
        ScriptCompiler.PlayerCompileResult result = ScriptCompiler.CompileForPlayer(Project, Prowl.Editor.Packages.EditorOnlyPackages.None, BuildPlatforms.Windows, ["PROWL"], BuildConfiguration.Release, outDir);
        Assert.True(result.Result.Success, $"Compile failed:\n{result.Result.Errors}");

        using ModuleDefinition shipped = ModuleDefinition.ReadModule(Assert.Single(result.Assemblies).DllPath);
        TypeDefinition enemy = shipped.Types.Single(t => t.Name == "Enemy");
        Assert.Contains(enemy.Methods, m => m.Name == "__UserCode_Bonus");
        Assert.Contains(enemy.Methods.Single(m => m.Name == "Bonus").Body.Instructions, i => i.Operand is MethodReference { Name: "__UserCode_Bonus" });
    }

    // Debuggers step through what the weaver left alone, however the weaver got at the assembly.
    [Theory]
    [InlineData("prowl")]
    [InlineData("fody")]
    [InlineData("tool")]
    public void WeavedAssemblyKeepsItsDebugInfo(string style)
    {
        InstallWeaver(style);
        CompileGameAssembly("Enemy.cs", Enemy(1, "public int Twice() { return Hp * 2; }"));

        using ModuleDefinition module = ModuleDefinition.ReadModule(Project.GameAssemblyPath, new ReaderParameters { ReadSymbols = true });
        Assert.True(module.Types.Single(t => t.Name == "Enemy").Methods.Single(m => m.Name == "Twice").DebugInformation.HasSequencePoints);
    }

    [Fact]
    public void AWeaverErrorFailsTheCompileUntilFixed()
    {
        PackageWeaverTests.InstallNativeWeaver(Project.PackagesPath, "com.acme.weave", """
            [Prowl.Ember.Weavers.Weaver]
            public class Picky : Prowl.Ember.Weavers.IWeaver
            {
                public void Execute(Prowl.Ember.Weavers.WeaveContext context)
                {
                    if (context.Module.Types.Any(t => t.Name == "Bad")) context.ReportError("acme refuses Bad");
                }
            }
            """);
        WriteScript("Bad.cs", "public class Bad { }");

        ScriptCompiler.CompileResult failed = ScriptCompiler.CompileAll(Project);
        Assert.False(failed.Success);
        Assert.Contains("acme refuses Bad", failed.Errors);

        File.Delete(Path.Combine(Project.AssetsPath, "Bad.cs"));
        Assert.NotNull(CompileGameAssembly("Good.cs", "public class Good { }").GetType("Good"));
    }

    [Fact]
    public void WeaverReplacedInPlaceWeavesAgain()
    {
        InstallWeaver("prowl");
        Assembly first = CompileGameAssembly("Enemy.cs", Enemy(1));
        Assert.Equal(11, Bonus(first.GetType("Enemy")!, new GameObject("A").AddComponent(first.GetType("Enemy")!)));

        InstallWeaver("prowl", bonus: 20);
        File.SetLastWriteTimeUtc(Path.Combine(Project.PackagesPath, "com.acme.weave", Packages.PackageWeavers.Folder, "Acme.Weave.dll"), DateTime.UtcNow.AddMinutes(1));
        Assembly second = CompileGameAssembly();

        Assert.Equal(21, Bonus(second.GetType("Enemy")!, new GameObject("B").AddComponent(second.GetType("Enemy")!)));
    }
}
