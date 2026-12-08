// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Reflection;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

using Prowl.Editor.Packages;
using Prowl.Ember.Weavers;
using Prowl.Ember.Weavers.Fody;
using Prowl.Ember.Weavers.MSBuild;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>Which weavers the packages of a project bring to one assembly. How each kind weaves is tested in Prowl.Ember.Tests.</summary>
public class PackageWeaverTests : EditorTestHarness
{
    internal static string[] Trusted => ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);

    internal static byte[] Emit(string name, string source, params Assembly[] extra)
        => Emit(name, source, extra.Select(a => a.Location));

    internal static byte[] Emit(string name, string source, IEnumerable<string> extra)
    {
        string[] given = [.. extra];
        var refs = Trusted.Where(t => !given.Any(g => Path.GetFileName(g) == Path.GetFileName(t))).Concat(given).Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText("global using System.Linq;\n" + source)], refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        EmitResult result = compilation.Emit(stream, options: new EmitOptions().WithDebugInformationFormat(DebugInformationFormat.Embedded));
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return stream.ToArray();
    }

    /// <summary>Where a NuGet package the test project restored is, as files.</summary>
    internal static string Restored(string key)
        => typeof(PackageWeaverTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == key).Value!;

    /// <summary>The assemblies a Fody weaver is built against.</summary>
    internal static string[] FodyReferences => [.. new[] { "FodyHelpers.dll", "Mono.Cecil.dll" }.Select(f => Path.Combine(Restored("PkgFody"), "tasks", "netstandard2.0", f))];

    /// <summary>The Fody package, laid out as an install of it is.</summary>
    internal static void InstallFody(string packages)
    {
        string fody = Path.Combine(packages, "fody");
        foreach (string folder in new[] { "build", "tasks" })
            PackageFiles.CopyDirectory(Path.Combine(Restored("PkgFody"), folder), Path.Combine(fody, FodyWeaver.MsBuildFolder, folder));
        File.WriteAllText(Path.Combine(fody, "package.json"), """{ "name": "fody", "version": "6.9.3" }""");
    }

    /// <summary>A package with one Fody weaver, laid out as an install of it is.</summary>
    internal static string InstallWeaver(string packages, string name, string weaverFile, byte[] weaver)
    {
        string package = Path.Combine(packages, name);
        Directory.CreateDirectory(Path.Combine(package, FodyWeaver.WeaverFolder));
        File.WriteAllText(Path.Combine(package, "package.json"), $$"""{ "name": "{{name}}", "version": "1.0.0" }""");
        File.WriteAllBytes(Path.Combine(package, FodyWeaver.WeaverFolder, weaverFile), weaver);
        return package;
    }

    /// <summary>A native weaver, built against the Ember contract, in a package's Weavers folder.</summary>
    internal static string InstallNativeWeaver(string packages, string name, string source)
    {
        string package = Path.Combine(packages, name);
        Directory.CreateDirectory(Path.Combine(package, PackageWeavers.Folder));
        File.WriteAllText(Path.Combine(package, "package.json"), $$"""{ "name": "{{name}}", "version": "1.0.0" }""");
        string dll = Path.Combine(package, PackageWeavers.Folder, "Acme.Weave.dll");
        File.WriteAllBytes(dll, Emit("Acme.Weave", source, [typeof(IWeaver).Assembly.Location, typeof(Mono.Cecil.ModuleDefinition).Assembly.Location]));
        return dll;
    }

    private const string NoOpWeaver = "[Prowl.Ember.Weavers.Weaver] public class W : Prowl.Ember.Weavers.IWeaver { public void Execute(Prowl.Ember.Weavers.WeaveContext c) { } }";

    private static bool IsBuiltIn(IWeaver weaver) => weaver is FodyWeaver or MSBuildWeaver;

    [Fact]
    public void EditorOnlyPackageWeaversOnlyWeaveEditorAssemblies()
    {
        InstallNativeWeaver(Project.PackagesPath, "com.acme.tool", NoOpWeaver);
        File.WriteAllText(Path.Combine(Project.PackagesPath, "manifest.json"), """{ "dependencies": {}, "editorOnly": ["com.acme.tool"] }""");

        Assert.DoesNotContain(PackageWeavers.For(Project, EditorOnlyPackages.Read(Project), "Game", editorUnit: false, []).Weavers, w => !IsBuiltIn(w));
        Assert.Contains(PackageWeavers.For(Project, EditorOnlyPackages.Read(Project), "Editor", editorUnit: true, []).Weavers, w => !IsBuiltIn(w));
    }

    [Fact]
    public void WeaversJsonIsNotRead()
    {
        string package = Path.Combine(Project.PackagesPath, "com.acme.old");
        Directory.CreateDirectory(package);
        File.WriteAllText(Path.Combine(package, "package.json"), """{ "name": "com.acme.old", "version": "1.0.0" }""");
        File.WriteAllText(Path.Combine(package, "weavers.json"), """{ "weavers": [ { "run": ["false", "{assembly}"] } ] }""");
        var errors = new List<string>();

        WeaveSetup setup = PackageWeavers.For(Project, EditorOnlyPackages.Read(Project), "Game", editorUnit: false, errors);

        Assert.Empty(errors);
        Assert.All(setup.Weavers, w => Assert.True(IsBuiltIn(w)));
        Assert.DoesNotContain(setup.Inputs, i => i.EndsWith("weavers.json"));
    }

    // Two weavers share an assembly name, or a type name as Fody's ModuleWeaver does: both still run.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DifferentWeaversSharingANameBothRun(bool sameAssembly)
    {
        foreach (string name in new[] { "A", "B" })
        {
            string folder = Path.Combine(Project.PackagesPath, $"com.acme.{name.ToLowerInvariant()}");
            Directory.CreateDirectory(Path.Combine(folder, PackageWeavers.Folder));
            File.WriteAllText(Path.Combine(folder, "package.json"), $$"""{ "name": "com.acme.{{name.ToLowerInvariant()}}", "version": "1.0.0" }""");
            File.WriteAllBytes(Path.Combine(folder, PackageWeavers.Folder, "Weaver.dll"), Emit(sameAssembly ? "Weaver" : $"{name}.Weaver",
                sameAssembly ? NoOpWeaver.Replace("class W", $"class W{name}") : NoOpWeaver,
                [typeof(IWeaver).Assembly.Location, typeof(Mono.Cecil.ModuleDefinition).Assembly.Location]));
        }

        Assert.Equal(2, PackageWeavers.For(Project, EditorOnlyPackages.Read(Project), "Game", editorUnit: false, []).Weavers.Count(w => !IsBuiltIn(w)));
    }
}
