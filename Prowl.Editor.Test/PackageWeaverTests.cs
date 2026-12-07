// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

using Prowl.Editor.Packages;
using Prowl.Editor.Projects.Scripting;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>Weaver commands from a package or the manifest rewrite the assembly the script compile emits.</summary>
public class PackageWeaverTests : EditorTestHarness
{
    private const string Weaver = """
        using Mono.Cecil;
        using Mono.Cecil.Cil;
        public class ModuleWeaver
        {
            public ModuleDefinition ModuleDefinition { get; set; }
            public void Execute()
            {
                var body = ModuleDefinition.Types.First(t => t.Name == "Use").Methods.First(m => m.Name == "Value").Body;
                body.Instructions.Clear();
                body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4, 42));
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            }
        }
        """;

    internal static string[] Trusted => ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);

    internal static byte[] Emit(string name, string source, params System.Reflection.Assembly[] extra)
    {
        var refs = Trusted.Concat(extra.Select(a => a.Location)).Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText("global using System.Linq;\n" + source)], refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        EmitResult result = compilation.Emit(stream, options: new EmitOptions().WithDebugInformationFormat(DebugInformationFormat.Embedded));
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return stream.ToArray();
    }

    private string WritePackage(string weaversJson, string name = "com.acme.weave")
    {
        string package = Path.Combine(Project.PackagesPath, name);
        Directory.CreateDirectory(Path.Combine(package, ".tools", "fody"));
        File.WriteAllText(Path.Combine(package, "package.json"), $$"""{ "name": "{{name}}", "version": "1.0.0" }""");
        File.WriteAllBytes(Path.Combine(package, ".tools", "fody", "Acme.Fody.dll"), Emit("Acme.Fody", Weaver, typeof(Mono.Cecil.ModuleDefinition).Assembly));
        File.WriteAllText(Path.Combine(package, "weavers.json"), weaversJson);
        return package;
    }

    private const string FodyCommand = """{ "weavers": [ { "run": ["dotnet", "{tools}/Prowl.Weaver.dll", "{assembly}", "{package}/.tools/fody/Acme.Fody.dll"] } ] }""";

    [Fact]
    public void CommandFromThePackageRewritesTheAssembly()
    {
        WritePackage(FodyCommand);

        AssemblyWeaver.Result result = AssemblyWeaver.Run(Emit("Target", "public static class Use { public static int Value() => 1; }"), "Target",
            PackageWeavers.For(Project, editorUnit: false, []), Trusted);

        Assert.Empty(result.Errors);
        var context = new System.Runtime.Loader.AssemblyLoadContext("woven", isCollectible: true);
        Assert.Equal(42, context.LoadFromStream(new MemoryStream(result.Image)).GetType("Use")!.GetMethod("Value")!.Invoke(null, null));
        context.Unload();
    }

    [Fact]
    public void FailingCommandReportsItsOutput()
    {
        WritePackage(FodyCommand);

        AssemblyWeaver.Result result = AssemblyWeaver.Run(Emit("Target", "public static class Other { }"), "Target",
            PackageWeavers.For(Project, editorUnit: false, []), Trusted);

        Assert.Contains("failed", Assert.Single(result.Errors));
    }

    private const string ResolvingWeaver = """
        using Mono.Cecil;
        public class ModuleWeaver
        {
            public ModuleDefinition ModuleDefinition { get; set; }
            public void Execute()
            {
                if (ModuleDefinition.Types.First(t => t.Name == "Comp").BaseType.Resolve() == null)
                    throw new System.Exception("base type not found");
            }
        }
        """;

    [Fact]
    public void WeaverResolvesTypesFromEngineAssemblies()
    {
        string package = WritePackage(FodyCommand);
        File.WriteAllBytes(Path.Combine(package, ".tools", "fody", "Acme.Fody.dll"), Emit("Acme.Fody", ResolvingWeaver, typeof(Mono.Cecil.ModuleDefinition).Assembly));

        AssemblyWeaver.Result result = AssemblyWeaver.Run(Emit("Target", "public class Comp : Prowl.Runtime.Component { }"), "Target",
            PackageWeavers.For(Project, editorUnit: false, []), Trusted);

        Assert.Empty(result.Errors);
    }

    private const string SiblingWeaver = """
        using Mono.Cecil;
        public class ModuleWeaver
        {
            public ModuleDefinition ModuleDefinition { get; set; }
            public void Execute()
            {
                var comp = ModuleDefinition.Types.FirstOrDefault(t => t.Name == "Comp");
                if (comp != null && comp.BaseType.Resolve() == null)
                    throw new System.Exception("base type not found");
            }
        }
        """;

    [Fact]
    public void WeaverResolvesTypesFromOtherScriptAssemblies()
    {
        string package = WritePackage(FodyCommand);
        File.WriteAllBytes(Path.Combine(package, ".tools", "fody", "Acme.Fody.dll"), Emit("Acme.Fody", SiblingWeaver, typeof(Mono.Cecil.ModuleDefinition).Assembly));
        WriteAssemblyDefinition("Base", new AssemblyDefinition { Name = "Acme.Base" });
        File.WriteAllText(Path.Combine(Project.AssetsPath, "Base", "BaseThing.cs"), "public class BaseThing { }");
        WriteAssemblyDefinition("Game", new AssemblyDefinition { Name = "Acme.Game", References = { "Acme.Base" } });
        File.WriteAllText(Path.Combine(Project.AssetsPath, "Game", "Comp.cs"), "public class Comp : BaseThing { }");

        ScriptCompiler.CompileResult compile = ScriptCompiler.CompileAll(Project);

        Assert.True(compile.Success, compile.Errors);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{ "weavers": [ { "program": "fody" } ] }""")]
    public void BrokenWeaverConfigFailsTheCompile(string weaversJson)
    {
        WritePackage(weaversJson);
        File.WriteAllText(Path.Combine(Project.AssetsPath, "A.cs"), "public static class A { }");

        ScriptCompiler.CompileResult compile = ScriptCompiler.CompileAll(Project);

        Assert.False(compile.Success);
        Assert.Contains("weavers.json", compile.Errors);
    }

    [Fact]
    public void ManifestEntryReplacesThePackagesCommands()
    {
        WritePackage(FodyCommand);
        File.WriteAllText(Path.Combine(Project.PackagesPath, "manifest.json"),
            """{ "dependencies": {}, "weavers": { "com.acme.weave": [ { "run": ["echo", "{assembly}"] } ] } }""");

        Assert.Equal(["echo", "{assembly}"], Assert.Single(PackageWeavers.For(Project, editorUnit: false, [])));

        File.WriteAllText(Path.Combine(Project.PackagesPath, "manifest.json"), """{ "dependencies": {}, "weavers": { "com.acme.weave": [] } }""");

        Assert.Empty(PackageWeavers.For(Project, editorUnit: false, []));
    }

    [Fact]
    public void SameWeaverInTwoPackagesRunsOnce()
    {
        WritePackage(FodyCommand, "com.acme.a");
        WritePackage(FodyCommand, "com.acme.b");

        Assert.Single(PackageWeavers.For(Project, editorUnit: false, []));
    }
}
