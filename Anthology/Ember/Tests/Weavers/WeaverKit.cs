using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

using Prowl.Ember.Weavers;

using Xunit;

namespace Prowl.Ember.Tests.Weavers;

/// <summary>A temporary project folder, and assemblies compiled into it, for weaving.</summary>
public abstract class WeaverTestBase : IDisposable
{
    protected readonly string Root = Path.Combine(Path.GetTempPath(), "ember-weave-" + Guid.NewGuid().ToString("N"));

    protected WeaverTestBase() => Directory.CreateDirectory(Root);

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    protected static string[] Trusted => ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);

    /// <summary>What a weaver is built against: the contract and Mono.Cecil.</summary>
    protected static string[] WeaverReferences => [typeof(IWeaver).Assembly.Location, typeof(Mono.Cecil.ModuleDefinition).Assembly.Location];

    /// <summary>Compiles one source file (named <paramref name="name"/>.cs, for debug info) with an embedded PDB.</summary>
    protected static byte[] Emit(string name, string source, IEnumerable<string>? extra = null)
    {
        string[] given = [.. extra ?? []];
        var refs = Trusted.Where(t => !given.Any(g => Path.GetFileName(g) == Path.GetFileName(t))).Concat(given).Select(p => MetadataReference.CreateFromFile(p));
        SyntaxTree tree = CSharpSyntaxTree.ParseText(SourceText.From("using System.Linq;\n" + source, Encoding.UTF8), path: Path.Combine("/src", name + ".cs"));
        var compilation = CSharpCompilation.Create(name, [tree], refs, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        EmitResult result = compilation.Emit(stream, options: new EmitOptions().WithDebugInformationFormat(DebugInformationFormat.Embedded));
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return stream.ToArray();
    }

    protected static string EmitFile(string path, string source, IEnumerable<string>? extra = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Emit(Path.GetFileNameWithoutExtension(path), source, extra));
        return path;
    }

    protected WeaveTarget Target(string assembly = "Target", IEnumerable<string>? references = null, string? unitFolder = null) => new()
    {
        AssemblyName = assembly,
        ProjectRoot = Root,
        UnitFolder = unitFolder ?? Root,
        PackageFolders = Directory.Exists(Path.Combine(Root, "Packages"))
            ? [.. Directory.EnumerateDirectories(Path.Combine(Root, "Packages")).Order(StringComparer.Ordinal)] : [],
        References = [.. Trusted, .. references ?? []],
    };

    protected string Package(string name)
    {
        string folder = Path.Combine(Root, "Packages", name);
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>Where a NuGet package the test project restored is, as files.</summary>
    protected static string Restored(string key)
        => typeof(WeaverTestBase).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == key).Value!;
}
