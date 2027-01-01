// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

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
    /// <summary>
    /// With <paramref name="emit"/>, each assembly built is also written there, for the editor's bundle.
    /// With <paramref name="cache"/>, an assembly whose inputs are unchanged is taken from there instead of compiled.
    /// </summary>
    public static List<string> Run(PackageRepo repo, IReadOnlyList<string> references, IReadOnlyList<string> generatorPaths, bool editor,
        string? emit = null, bool optimize = false, string? cache = null)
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
        // Players have no editor, so a runtime assembly must not compile against it.
        MetadataReference[] runtimeEngine = [.. engine.Where((_, i) => !Path.GetFileName(references[i]).Equals("Prowl.Editor.dll", StringComparison.OrdinalIgnoreCase))];
        var compileCache = cache == null ? null : new CompileCache(cache);
        string toolKey = compileCache == null ? "" : ToolKey(references, generatorPaths, editor, optimize, emit != null);
        var builtHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Every package of the repository is there, so each one's symbol is defined.
        var defines = new HashSet<string>(editor ? ["PROWL", "PROWL_EDITOR"] : ["PROWL"], StringComparer.OrdinalIgnoreCase);
        var installed = repo.Packages().Select(p => p.Info.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        defines.UnionWith(installed.Select(PackageInfo.DefineOf));

        var left = new List<(string File, AssemblyDefinition Definition)>();
        foreach (RepoPackage package in repo.Packages())
            foreach (string file in Files(package.Folder, "*.asmdef"))
                if (AssemblyDefinition.ReadFromFile(file) is var definition && (editor || !definition.IsEditorOnly) && definition.ConstraintsMet(defines) && definition.RequiresMet(installed))
                    left.Add((file, definition));

        object weaving = new();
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

        void FinishUnit(AssemblyDefinition definition, byte[]? assembly, bool succeeded)
        {
            if (emit != null && assembly != null && succeeded) File.WriteAllBytes(Path.Combine(emit, definition.Name + ".dll"), assembly);
            // A broken one gives its dependents nothing to reference, and its own errors are enough.
            if (assembly == null) return;
            built[definition.Name] = MetadataReference.CreateFromImage(assembly);
            builtHashes[definition.Name] = CompileCache.HashOf(assembly);
            string path = Path.Combine(builtFolder, definition.Name + ".dll");
            File.WriteAllBytes(path, assembly);
            builtPaths.Add(path);
        }
        while (left.Count > 0)
        {
            // Those whose references are built. Verify reports a reference nothing holds.
            var ready = left.Where(a => !a.Definition.References.Any(r => left.Any(o => o.File != a.File && o.Definition.Name.Equals(r, StringComparison.OrdinalIgnoreCase)))).ToList();
            if (ready.Count == 0)
            {
                errors.Add($"Assemblies reference each other: {string.Join(", ", left.Select(a => a.Definition.Name))}.");
                break;
            }

            // Units of one wave do not reference each other, so they compile together. What they leave is merged in order.
            string[] builtSoFar = [.. builtPaths];
            var results = new UnitResult[ready.Count];
            Parallel.For(0, ready.Count, i =>
            {
                var (file, definition) = ready[i];
                string folder = Path.GetDirectoryName(file)!;
                var parse = new CSharpParseOptions(LanguageVersion.Latest, preprocessorSymbols: editor && definition.IsEditorOnly ? ["PROWL", "PROWL_EDITOR"] : ["PROWL"]);
                string[] files = [.. Files(folder, "*.cs")
                    .Where(f => !f.StartsWith(Path.Combine(folder, "Embedded") + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    .Where(f => !folders.Any(o => o.Length > folder.Length && f.StartsWith(o + Path.DirectorySeparatorChar, StringComparison.Ordinal)))];
                var unitWeavers = definition.IsEditorOnly ? editorWeavers : runtimeWeavers;
                string? key = compileCache == null ? null
                    : UnitKey(toolKey, folder, file, definition, parse, files, definition.References.Where(builtHashes.ContainsKey).Select(r => (r, builtHashes[r])), unitWeavers);
                byte[]? assembly = key == null ? null : compileCache!.Get(key);
                if (assembly != null)
                {
                    results[i] = new(definition, assembly, true, [], $"  {definition.Name} -> reused");
                    return;
                }

                var unitErrors = new List<string>();
                IEnumerable<SyntaxTree> sources = files
                    .Select(f => CSharpSyntaxTree.ParseText(SourceText.From(File.ReadAllText(f), Encoding.UTF8), parse, f));
                var compilation = CSharpCompilation.Create(definition.Name, sources,
                    [.. definition.IsEditorOnly ? engine : runtimeEngine, .. definition.References.Where(built.ContainsKey).Select(r => built[r])],
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: definition.AllowUnsafeCode)
                        .WithOptimizationLevel(optimize ? OptimizationLevel.Release : OptimizationLevel.Debug)
                        .WithNullableContextOptions(NullableContextOptions.Annotations)
                        .WithDeterministic(true));
                CSharpGeneratorDriver.Create(generators, parseOptions: parse).RunGeneratorsAndUpdateCompilation(compilation, out Compilation generated, out _);
                using var image = new MemoryStream();
                var resources = Embedded(folder).Select(r => new ResourceDescription(r.Name, () => File.OpenRead(r.File), isPublic: true));
                EmitResult result = generated.Emit(image, manifestResources: resources,
                    options: new EmitOptions().WithDebugInformationFormat(DebugInformationFormat.Embedded));
                unitErrors.AddRange(result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()));
                assembly = image.Length > 0 ? image.ToArray() : null;
                var output = new StringBuilder();
                if (assembly != null && result.Success)
                {
                    var target = new Ember.Weavers.WeaveTarget
                    {
                        AssemblyName = definition.Name,
                        ProjectRoot = repo.Root,
                        UnitFolder = folder,
                        References = [.. references, .. builtSoFar],
                        Defines = parse.PreprocessorSymbolNames.ToArray(),
                        IsEditor = editor && definition.IsEditorOnly,
                    };
                    // Weavers share static state, so one unit is woven at a time.
                    lock (weaving)
                    {
                        var writer = Console.Out;
                        var captured = new StringWriter(output);
                        Console.SetOut(captured);
                        try { assembly = PackageWeaving.Weave(assembly, target, unitWeavers, unitErrors); }
                        finally { Console.SetOut(writer); }
                    }
                }
                if (key != null && assembly != null && result.Success && unitErrors.Count == 0) compileCache!.Put(key, assembly);
                if (compileCache != null && result.Success) output.AppendLine(CultureInfo.CurrentCulture, $"  {definition.Name} -> compiled");
                results[i] = new(definition, assembly, result.Success, unitErrors, output.ToString().TrimEnd());
            });
            foreach (UnitResult unit in results)
            {
                errors.AddRange(unit.Errors);
                FinishUnit(unit.Definition, unit.Assembly, unit.Succeeded);
                if (unit.Output.Length > 0) Console.WriteLine(unit.Output);
            }
            left.RemoveAll(ready.Contains);
        }
        compileCache?.Prune();
        if (compileCache != null) Console.WriteLine($"Packages ({(editor ? "editor" : "runtime")}): {compileCache.Misses} compiled, {compileCache.Hits} reused.");

        try { Directory.Delete(builtFolder, true); }
        catch (IOException) { }
        return errors;
    }

    // Every input of a compile: the tools, the engine it is compiled against, the unit's files and what it references.
    private static string ToolKey(IReadOnlyList<string> references, IReadOnlyList<string> generatorPaths, bool editor, bool optimize, bool weave)
    {
        using var key = new CompileCache.Key();
        key.Add($"compile-1|{editor}|{optimize}|{weave}");
        foreach (Type type in new[] { typeof(CompileCheck), typeof(CSharpCompilation), typeof(AssemblyDefinition), typeof(Ember.Weavers.IWeaver) })
            key.Add(type.Assembly.ManifestModule.ModuleVersionId.ToString("N"));
        foreach (string path in generatorPaths) key.Add(CompileCache.Mvid(path));
        foreach (string path in references) key.Add(CompileCache.Mvid(path));
        return key.Finish();
    }

    private static string UnitKey(string toolKey, string folder, string asmdef, AssemblyDefinition definition, CSharpParseOptions parse, IEnumerable<string> sources,
        IEnumerable<(string Name, string Hash)> dependencies, IEnumerable<Ember.Weavers.IWeaver> weavers)
    {
        using var key = new CompileCache.Key();
        key.Add(toolKey).Add(definition.Name).Add(definition.AllowUnsafeCode.ToString()).Add(string.Join(';', parse.PreprocessorSymbolNames));
        key.Add(File.ReadAllBytes(asmdef));
        foreach (string source in sources) key.Add(Path.GetRelativePath(folder, source)).Add(File.ReadAllBytes(source));
        foreach ((string name, string file) in Embedded(folder)) key.Add(name).Add(File.ReadAllBytes(file));
        foreach ((string name, string hash) in dependencies) key.Add(name).Add(hash);
        foreach (Ember.Weavers.IWeaver weaver in weavers)
            key.Add(weaver.GetType().AssemblyQualifiedName ?? weaver.GetType().FullName!).Add(weaver.GetType().Assembly.ManifestModule.ModuleVersionId.ToString("N"));
        return key.Finish();
    }

    private sealed record UnitResult(AssemblyDefinition Definition, byte[]? Assembly, bool Succeeded, List<string> Errors, string Output);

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
