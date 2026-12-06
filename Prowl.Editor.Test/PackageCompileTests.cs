// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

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

    private static void EmitGenerator(string path)
    {
        string trusted = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
        var refs = trusted.Split(Path.PathSeparator).Select(p => MetadataReference.CreateFromFile(p)).ToList();
        refs.Add(MetadataReference.CreateFromFile(typeof(ISourceGenerator).Assembly.Location));
        CSharpCompilation compilation = CSharpCompilation.Create("PackageGen", [CSharpSyntaxTree.ParseText(GeneratorSource)], refs,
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
}
