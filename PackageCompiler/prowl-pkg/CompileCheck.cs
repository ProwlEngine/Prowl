// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

using Prowl.Editor.Projects.Scripting;

namespace Prowl.Editor.Packages;

/// <summary>Compiles the packages' assemblies against a build of the engine, as the editor would.</summary>
internal static class CompileCheck
{
    /// <summary>With <paramref name="emit"/>, each assembly built is also written there, for the editor's bundle.</summary>
    public static List<string> Run(PackageRepo repo, IReadOnlyList<string> references, IReadOnlyList<string> generatorPaths, bool editor,
        string? emit = null, bool optimize = false)
    {
        if (emit != null)
        {
            Directory.CreateDirectory(emit);
            foreach (string stale in Directory.EnumerateFiles(emit, "*.dll")) File.Delete(stale);
        }

        var errors = new List<string>();
        var generators = new List<ISourceGenerator>();
        foreach (string path in generatorPaths)
        {
            var reference = new AnalyzerFileReference(path, Loader.Instance);
            reference.AnalyzerLoadFailed += (_, e) => errors.Add($"Could not load the generator {Path.GetFileName(path)}: {e.ErrorCode} {e.Message}");
            generators.AddRange(reference.GetGenerators(LanguageNames.CSharp));
        }
        MetadataReference[] engine = [.. references.Select(r => MetadataReference.CreateFromFile(r))];

        // Every package of the repository is there, so each one's symbol is defined.
        var defines = new HashSet<string>(editor ? ["PROWL", "PROWL_EDITOR"] : ["PROWL"], StringComparer.OrdinalIgnoreCase);
        var installed = repo.Packages().Select(p => p.Info.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        defines.UnionWith(installed.Select(PackageInfo.DefineOf));

        var left = new List<(string File, AssemblyDefinition Definition)>();
        foreach (RepoPackage package in repo.Packages())
            foreach (string file in Files(package.Folder, "*.asmdef"))
                if (AssemblyDefinition.ReadFromFile(file) is var definition && (editor || !definition.IsEditorOnly) && definition.ConstraintsMet(defines) && definition.RequiresMet(installed))
                    left.Add((file, definition));

        var built = new Dictionary<string, MetadataReference>(StringComparer.OrdinalIgnoreCase);
        // Weavers read references from files, so each built assembly is also written where they can find it.
        string builtFolder = Path.Combine(Path.GetTempPath(), "prowl-pkg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(builtFolder);
        var builtPaths = new List<string>();
        // Only the assemblies written for a bundle are woven: a plain check runs before the weavers of a package
        // being changed are rebuilt, so it would weave with the old ones.
        var weaverErrors = new List<string>();
        List<Ember.Weavers.IWeaver> runtimeWeavers = emit != null ? PackageWeaving.Load(repo, false, weaverErrors) : [];
        List<Ember.Weavers.IWeaver> editorWeavers = emit != null && editor ? PackageWeaving.Load(repo, true, weaverErrors) : runtimeWeavers;
        errors.AddRange(weaverErrors);
        string[] folders = [.. left.Select(a => Path.GetDirectoryName(a.File)!)];
        while (left.Count > 0)
        {
            // Those whose references are built. Verify reports a reference nothing holds.
            var ready = left.Where(a => !a.Definition.References.Any(r => left.Any(o => o.File != a.File && o.Definition.Name.Equals(r, StringComparison.OrdinalIgnoreCase)))).ToList();
            if (ready.Count == 0)
            {
                errors.Add($"Assemblies reference each other: {string.Join(", ", left.Select(a => a.Definition.Name))}.");
                break;
            }

            foreach (var (file, definition) in ready)
            {
                string folder = Path.GetDirectoryName(file)!;
                var parse = new CSharpParseOptions(LanguageVersion.Latest, preprocessorSymbols: editor && definition.IsEditorOnly ? ["PROWL", "PROWL_EDITOR"] : ["PROWL"]);
                IEnumerable<SyntaxTree> sources = Files(folder, "*.cs")
                    .Where(f => !f.StartsWith(Path.Combine(folder, "Embedded") + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    .Where(f => !folders.Any(o => o.Length > folder.Length && f.StartsWith(o + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
                    .Select(f => CSharpSyntaxTree.ParseText(SourceText.From(File.ReadAllText(f), Encoding.UTF8), parse, f));
                var compilation = CSharpCompilation.Create(definition.Name, sources,
                    [.. engine, .. definition.References.Where(built.ContainsKey).Select(r => built[r])],
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: definition.AllowUnsafeCode)
                        .WithOptimizationLevel(optimize ? OptimizationLevel.Release : OptimizationLevel.Debug)
                        .WithNullableContextOptions(NullableContextOptions.Annotations)
                        .WithDeterministic(true));
                CSharpGeneratorDriver.Create(generators, parseOptions: parse).RunGeneratorsAndUpdateCompilation(compilation, out Compilation generated, out _);
                using var image = new MemoryStream();
                var resources = Embedded(folder).Select(r => new ResourceDescription(r.Name, () => File.OpenRead(r.File), isPublic: true));
                EmitResult result = generated.Emit(image, manifestResources: resources,
                    options: new EmitOptions().WithDebugInformationFormat(DebugInformationFormat.Embedded));
                errors.AddRange(result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()));
                byte[]? assembly = image.Length > 0 ? image.ToArray() : null;
                if (assembly != null && result.Success)
                {
                    var target = new Ember.Weavers.WeaveTarget
                    {
                        AssemblyName = definition.Name,
                        ProjectRoot = repo.Root,
                        UnitFolder = folder,
                        References = [.. references, .. builtPaths],
                        Defines = parse.PreprocessorSymbolNames.ToArray(),
                        IsEditor = editor && definition.IsEditorOnly,
                    };
                    assembly = PackageWeaving.Weave(assembly, target, definition.IsEditorOnly ? editorWeavers : runtimeWeavers, errors);
                }
                if (emit != null && assembly != null && result.Success) File.WriteAllBytes(Path.Combine(emit, definition.Name + ".dll"), assembly);
                // A broken one gives its dependents nothing to reference, and its own errors are enough.
                if (assembly != null)
                {
                    built[definition.Name] = MetadataReference.CreateFromImage(assembly);
                    string path = Path.Combine(builtFolder, definition.Name + ".dll");
                    File.WriteAllBytes(path, assembly);
                    builtPaths.Add(path);
                }
            }
            left.RemoveAll(ready.Contains);
        }

        try { Directory.Delete(builtFolder, true); }
        catch (IOException) { }
        return errors;
    }

    private sealed class Loader : IAnalyzerAssemblyLoader
    {
        public static readonly Loader Instance = new();
        public void AddDependencyLocation(string fullPath) { }
        public Assembly LoadFromPath(string fullPath) => Assembly.LoadFrom(fullPath);
    }

    // Named by their path in Embedded/, as the editor names them.
    private static IEnumerable<(string Name, string File)> Embedded(string folder)
    {
        string embedded = Path.Combine(folder, "Embedded");
        return Directory.Exists(embedded)
            ? Files(embedded, "*").Where(f => !f.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                .Select(f => (Path.GetRelativePath(embedded, f).Replace('\\', '/'), f)).OrderBy(r => r.Item1, StringComparer.Ordinal)
            : [];
    }

    private static IEnumerable<string> Files(string folder, string pattern)
        => Directory.EnumerateFiles(folder, pattern, SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(folder, f).Replace('\\', '/').Split('/').Any(p => p.StartsWith('.') || p is "bin" or "obj"))
            .Order(StringComparer.Ordinal);
}
