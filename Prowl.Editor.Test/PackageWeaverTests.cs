// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.ComponentModel;
using System.Reflection;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

using Prowl.Editor.Packages;
using Prowl.Editor.Projects.Scripting;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>Packages rewrite the assembly the script compile emits: Fody weavers through Fody's own task, other targets through MSBuild.</summary>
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
            PackageFiles.CopyDirectory(Path.Combine(Restored("PkgFody"), folder), Path.Combine(fody, PackageWeavers.MsBuildFolder, folder));
        File.WriteAllText(Path.Combine(fody, "package.json"), """{ "name": "fody", "version": "6.9.3" }""");
    }

    /// <summary>A package with one Fody weaver, laid out as an install of it is.</summary>
    internal static string InstallWeaver(string packages, string name, string weaverFile, byte[] weaver)
    {
        string package = Path.Combine(packages, name);
        Directory.CreateDirectory(Path.Combine(package, PackageWeavers.FodyWeaverFolder));
        File.WriteAllText(Path.Combine(package, "package.json"), $$"""{ "name": "{{name}}", "version": "1.0.0" }""");
        File.WriteAllBytes(Path.Combine(package, PackageWeavers.FodyWeaverFolder, weaverFile), weaver);
        return package;
    }

    private string PropertyChanged()
    {
        InstallFody(Project.PackagesPath);
        string restored = Restored("PkgPropertyChanged_Fody");
        InstallWeaver(Project.PackagesPath, "propertychanged.fody", "PropertyChanged.Fody.dll", File.ReadAllBytes(Path.Combine(restored, "weaver", "PropertyChanged.Fody.dll")));
        return Path.Combine(restored, "lib", "netstandard2.0", "PropertyChanged.dll");
    }

    private AssemblyWeaver.Result Weave(string source, string[] references, string? unitFolder = null)
        => AssemblyWeaver.Run(Emit("Target", source, references), "Target", PackageWeavers.For(Project, editorUnit: false, [], unitFolder), Trusted.Concat(references));

    private static List<string?> SetNameTwice(byte[] image)
    {
        var context = new System.Runtime.Loader.AssemblyLoadContext("woven", isCollectible: true);
        object person = Activator.CreateInstance(context.LoadFromStream(new MemoryStream(image)).GetType("Person")!)!;
        var raised = new List<string?>();
        ((INotifyPropertyChanged)person).PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        person.GetType().GetProperty("Name")!.SetValue(person, "Ada");
        person.GetType().GetProperty("Name")!.SetValue(person, "Ada");
        context.Unload();
        return raised;
    }

    private const string Person = "[PropertyChanged.AddINotifyPropertyChangedInterface] public class Person { public string Name { get; set; } }";

    [Fact]
    public void RealFodyWeaverRewritesTheAssembly()
    {
        string library = PropertyChanged();

        AssemblyWeaver.Result result = Weave(Person, [library]);

        Assert.True(result.Errors.Count == 0, string.Join("\n", result.Errors));
        Assert.Equal(["Name"], SetNameTwice(result.Image));
        // As Fody does for a project without one, it writes the configuration it used.
        Assert.True(File.Exists(Path.Combine(Project.RootPath, PackageWeavers.FodyConfig)));
    }

    [Fact]
    public void AnAssemblyDefinitionsFodyWeaversXmlConfiguresItsAssembly()
    {
        string library = PropertyChanged();
        string unit = Path.Combine(Project.AssetsPath, "Game");
        Directory.CreateDirectory(unit);
        File.WriteAllText(Path.Combine(Project.RootPath, PackageWeavers.FodyConfig), "<Weavers><PropertyChanged /></Weavers>");
        File.WriteAllText(Path.Combine(unit, PackageWeavers.FodyConfig), """<Weavers><PropertyChanged CheckForEquality="false" /></Weavers>""");

        AssemblyWeaver.Result result = Weave(Person, [library], unit);

        Assert.True(result.Errors.Count == 0, string.Join("\n", result.Errors));
        Assert.Equal(["Name", "Name"], SetNameTwice(result.Image));
    }

    [Fact]
    public void AFodyWeaverWithoutTheFodyPackageIsAnError()
    {
        InstallWeaver(Project.PackagesPath, "com.acme.weave", "Acme.Fody.dll", [0]);
        var errors = new List<string>();

        PackageWeavers.For(Project, editorUnit: false, errors);

        Assert.Contains(errors, e => e.Contains("nuget:Fody"));
    }

    [Fact]
    public void SameFodyWeaverInTwoPackagesRunsOnce()
    {
        InstallWeaver(Project.PackagesPath, "com.acme.a", "Acme.Fody.dll", [0]);
        InstallWeaver(Project.PackagesPath, "com.acme.b", "Acme.Fody.dll", [0]);

        Assert.Single(PackageWeavers.For(Project, editorUnit: false, []).FodyWeavers);
    }

    [Fact]
    public void WeaversJsonIsNotRead()
    {
        string package = Path.Combine(Project.PackagesPath, "com.acme.old");
        Directory.CreateDirectory(package);
        File.WriteAllText(Path.Combine(package, "package.json"), """{ "name": "com.acme.old", "version": "1.0.0" }""");
        File.WriteAllText(Path.Combine(package, "weavers.json"), """{ "weavers": [ { "run": ["false", "{assembly}"] } ] }""");

        Assert.True(PackageWeavers.For(Project, editorUnit: false, []).IsEmpty);
    }

    private void WriteTargets(string body)
    {
        string build = Path.Combine(Project.PackagesPath, "com.acme.tool", PackageWeavers.MsBuildFolder, "build");
        Directory.CreateDirectory(build);
        File.WriteAllText(Path.Combine(Project.PackagesPath, "com.acme.tool", "package.json"), """{ "name": "com.acme.tool", "version": "1.0.0" }""");
        File.WriteAllText(Path.Combine(build, "com.acme.tool.targets"), $"<Project><Target Name=\"Tool\" AfterTargets=\"AfterCompile\">{body}</Target></Project>");
    }

    [Fact]
    public void PackageTargetsRunAfterTheCompile()
    {
        WriteTargets("""<WriteLinesToFile File="$(SolutionDir)stamp.txt" Lines="@(IntermediateAssembly->'%(Filename)')" />""");

        AssemblyWeaver.Result result = Weave("public class Person { }", []);

        Assert.True(result.Errors.Count == 0, string.Join("\n", result.Errors));
        Assert.Equal("Target", File.ReadAllText(Path.Combine(Project.RootPath, "stamp.txt")).Trim());
    }

    [Fact]
    public void AFailingPackageTargetFailsTheWeave()
    {
        WriteTargets("""<Error Text="the tool broke" />""");

        Assert.Contains(Weave("public class Person { }", []).Errors, e => e.Contains("the tool broke"));
    }

    [Fact]
    public void PackageTargetsWithoutTheSdkSaySo()
    {
        WriteTargets("""<Message Text="hi" />""");
        MsBuildBridge.Dotnet = Path.Combine(Project.RootPath, "no-dotnet-here");
        try
        {
            Assert.Contains(Weave("public class Person { }", []).Errors, e => e.Contains("com.acme.tool") && e.Contains(".NET SDK"));
        }
        finally { MsBuildBridge.Dotnet = "dotnet"; }
    }
}
