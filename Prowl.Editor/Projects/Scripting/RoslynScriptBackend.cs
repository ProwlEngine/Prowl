using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

using Prowl.Analyzers;
using Prowl.Ember.Analyzers;

using CompilationUnit = Prowl.Editor.Projects.Scripting.ScriptCompiler.CompilationUnit;

namespace Prowl.Editor.Projects.Scripting;

/// <summary>What the last editor compile of one unit used, so the code editor sees the same project.</summary>
public sealed record ScriptContext(string UnitName, MetadataReference[] References, string[] Scripts,
    CSharpCompilationOptions Options, CSharpParseOptions ParseOptions)
{
    /// <summary>Prowl's script safety analyzers.</summary>
    public static ImmutableArray<DiagnosticAnalyzer> Analyzers => RoslynScriptBackend.s_scriptAnalyzers;

    /// <summary>What the open project's last compile used for the assembly that owns a script, or null before it has compiled.</summary>
    public static ScriptContext? Of(string scriptPath)
        => Project.Current is { } project && RoslynScriptBackend.TryGetScriptContext(project.RootPath, scriptPath, out ScriptContext? context) ? context : null;
}

/// <summary>
/// Compiles a user assembly in process with Roslyn instead of shelling out to `dotnet build`. Emits to
/// a byte array with an embedded PDB (so stack traces and breakpoints work) which the caller writes to
/// disk and loads. References come from the running process (framework and engine assemblies via the
/// TPA list), plugins, peer user assemblies compiled earlier this run, and resolved NuGet packages.
///
/// Compilation is incremental across calls: each source file is content hashed, unchanged files reuse
/// their exact <see cref="SyntaxTree"/> instance, and the prior <see cref="CSharpCompilation"/> is
/// reused with only the changed trees swapped so Roslyn keeps its cached binding. A unit whose files
/// and references are all unchanged since its last successful compile is skipped entirely.
/// </summary>
internal static class RoslynScriptBackend
{
    public struct CompileOutcome
    {
        public byte[]? Image;                       // emitted assembly, or null on failure
        public IReadOnlyList<Diagnostic> Diagnostics;
        public MetadataReference? SelfReference;    // this unit's image as a reference, for dependents
        public bool Recompiled;                     // false when the unit was unchanged and skipped
        public string? Fingerprint;                 // what the build on disk was made from, when it is cached there
        public bool FromCache;                      // taken from the build on disk instead of compiling
        public byte[]? ReferenceImage;              // the unwoven image dependents compile against, when weaving changed it
    }

    private sealed class UnitState
    {
        public Dictionary<string, (ulong Hash, SyntaxTree Tree)> Trees = [with(StringComparer.OrdinalIgnoreCase)];
        public CSharpCompilation? Compilation;
        public OptimizationLevel Optimization;

        // What the last compile was asked for, whether it built, failed or was skipped. The code editor shows the same.
        public string[] Scripts = [];
        public MetadataReference[] References = Array.Empty<MetadataReference>();
        public bool AllowUnsafe;

        // The analyzer assemblies whose generators ran last, and the driver that ran them, so a rerun only redoes what changed.
        public string[] AnalyzerKeys = Array.Empty<string>();
        public GeneratorDriver? Driver;

        // Snapshot of the last SUCCESSFUL compile, used to decide the whole unit skip and returned by it.
        public Dictionary<string, ulong> SuccessHashes = [with(StringComparer.OrdinalIgnoreCase)];
        public MetadataReference[] SuccessReferences = Array.Empty<MetadataReference>();
        public string[]? SuccessReferenceKeys;
        public string[] SuccessAnalyzerKeys = Array.Empty<string>();
        public string[] SuccessWeavers = Array.Empty<string>();
        public bool SuccessAllowUnsafe;
        public IReadOnlyList<Diagnostic> SuccessDiagnostics = Array.Empty<Diagnostic>();
        public byte[]? Image;
        public byte[]? ReferenceImage;
        public MetadataReference? SelfReference;
    }

    // API keys of the units' own images, so a body edit in one doesn't recompile its dependents.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MetadataReference, string> s_refKeys = [];

    private static readonly ConcurrentDictionary<string, MetadataReference> s_refCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, UnitState> s_states = [];
    private static readonly Lock s_lock = new();
    // Units compile in parallel; s_lock only guards s_states and the states' published fields.
    private static readonly ConcurrentDictionary<string, Lock> s_unitLocks = new();

    internal static readonly CSharpParseOptions s_editorParseOptions = ParseOptions(ScriptCompiler.EditorDefines);

    internal static CSharpParseOptions ParseOptions(IEnumerable<string> defines)
        => new CSharpParseOptions(LanguageVersion.Latest).WithPreprocessorSymbols(defines);

    /// <summary>The editor compile context of the unit that owns <paramref name="scriptPath"/>, if it has been compiled.</summary>
    internal static bool TryGetScriptContext(string projectRoot, string scriptPath, out ScriptContext? context)
    {
        context = null;
        lock (s_lock)
        {
            foreach ((string key, UnitState state) in s_states)
            {
                if (EditorUnitName(projectRoot, key) is not { } unitName) continue;
                string[] scripts = state.Scripts;
                if (!scripts.Contains(scriptPath, StringComparer.OrdinalIgnoreCase)) continue;

                context = new ScriptContext(unitName, state.References, scripts,
                    BuildOptions(state.AllowUnsafe, state.Optimization), s_editorParseOptions);
                return true;
            }
        }
        return false;
    }

    // The unit a state key is for, or null when it is another project's. Player builds share the cache under a
    // "::player:" suffix and are not what the editor runs, so they give null too.
    private static string? EditorUnitName(string projectRoot, string key)
    {
        string prefix = projectRoot + "::";
        return key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !key.Contains("::player:", StringComparison.Ordinal)
            ? key[prefix.Length..] : null;
    }

    /// <summary>
    /// Tells which units an editor compile is about to build, so scripts that moved between units belong to their new
    /// one even if it or the old one doesn't get compiled. The project's other editor units no longer own any.
    /// </summary>
    public static void SetEditorUnits(string projectRoot, IEnumerable<CompilationUnit> units)
    {
        var scripts = units.ToDictionary(u => u.Name, u => u.Scripts.Select(Path.GetFullPath).ToArray(), StringComparer.OrdinalIgnoreCase);
        lock (s_lock)
        {
            foreach ((string key, UnitState state) in s_states)
                if (EditorUnitName(projectRoot, key) is { } name) state.Scripts = scripts.GetValueOrDefault(name, []);
        }
    }

    /// <summary>Drops the cached compilation state of one unit, so its next compile builds it again.</summary>
    public static void Forget(string stateKey)
    {
        lock (s_lock) s_states.Remove(stateKey);
    }

    /// <summary>Drops all cached compilation state (call when a project closes).</summary>
    public static void Reset()
    {
        lock (s_lock) s_states.Clear();
    }

    /// <summary>
    /// Compile one unit. <paramref name="stateKey"/> uniquely identifies the unit across projects and
    /// always comes with the same <paramref name="optimization"/>. <paramref name="peerRefs"/> holds
    /// references to units compiled earlier this run, and <paramref name="nugetDllPaths"/> is the
    /// resolved package set. A <paramref name="cachedImage"/> built by an earlier editor from the same inputs is
    /// taken as is instead of compiling, once its stamp is saved with <see cref="SaveCache"/>. With
    /// <paramref name="cacheOnly"/> a unit that would have to compile returns no image instead.
    /// </summary>
    public static CompileOutcome Compile(
        string stateKey,
        CompilationUnit unit,
        OptimizationLevel optimization,
        IReadOnlyDictionary<string, MetadataReference> peerRefs,
        IReadOnlyList<string> nugetDllPaths,
        CSharpParseOptions? parseOptions = null,
        IReadOnlyList<string>? analyzerPaths = null,
        IReadOnlyDictionary<string, string>? buildProperties = null,
        Packages.WeaveSetup? weaving = null,
        IReadOnlyList<string>? peerPaths = null,
        string? cachedImage = null,
        IReadOnlySet<string>? projectAssemblies = null,
        bool cacheOnly = false)
    {
        string[] analyzers = [.. analyzerPaths ?? []];
        var properties = new Dictionary<string, string>(buildProperties ?? new Dictionary<string, string>(), AnalyzerConfigOptions.KeyComparer);
        string[] analyzerKeys = [.. analyzers.Select(ContentFolderKey), .. properties.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => $"{p.Key}={p.Value}")];
        string[] weavers = weaving == null ? [] : [.. weaving.Inputs.Select(i => File.Exists(i) ? $"{i}|{ReferenceKeys.Content(i)}" : i)];
        parseOptions ??= s_editorParseOptions;
        lock (s_unitLocks.GetOrAdd(stateKey, _ => new Lock()))
        {
            // 1. Read + hash every source and embedded file.
            var currentHashes = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
            var fileBytes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var unreadable = new List<Diagnostic>();
            foreach (string file in unit.Scripts.Concat(unit.Resources.Select(r => r.File)))
            {
                byte[] bytes;
                try { bytes = File.ReadAllBytes(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Compiled as empty, it would build without its types and call that a success.
                    unreadable.Add(Diagnostic.Create(new DiagnosticDescriptor("PROWLSRC001", "File not readable",
                        "'{0}' could not be read: {1}", "Compiler", DiagnosticSeverity.Error, true), Location.None, file, ex.Message));
                    continue;
                }
                fileBytes[file] = bytes;
                currentHashes[file] = Fnv1a64(bytes);
            }
            if (unreadable.Count > 0) return new CompileOutcome { Diagnostics = unreadable, Recompiled = true };

            List<MetadataReference> references = BuildReferences(unit, peerRefs, nugetDllPaths, projectAssemblies);
            string[]? referenceKeys = ReferenceKeyList(references);
            UnitState? state;
            lock (s_lock) s_states.TryGetValue(stateKey, out state);

            // The reuse below never compares levels, so a key that switched level would hand back the old build
            if (state != null && state.Optimization != optimization)
                throw new InvalidOperationException(
                    $"'{stateKey}' was compiled at {state.Optimization} and cannot be recompiled at {optimization}.");

            string? fingerprint = cachedImage == null || referenceKeys == null ? null
                : Fingerprint(unit, optimization, parseOptions, currentHashes, referenceKeys, analyzerKeys, weavers);
            string[] scripts = [.. unit.Scripts.Select(Path.GetFullPath)];
            bool fromCache = false;
            if (state == null && fingerprint != null && LoadCache(cachedImage!, fingerprint) is ({ } cachedBytes, var cachedRef))
            {
                MetadataReference[] refs = [.. references];
                state = new UnitState
                {
                    Scripts = scripts, References = refs, AllowUnsafe = unit.AllowUnsafe, Optimization = optimization,
                    AnalyzerKeys = analyzerKeys, SuccessHashes = currentHashes, SuccessReferences = refs,
                    SuccessAnalyzerKeys = analyzerKeys, SuccessWeavers = weavers, SuccessAllowUnsafe = unit.AllowUnsafe, Image = cachedBytes, ReferenceImage = cachedRef,
                    SuccessReferenceKeys = referenceKeys, SelfReference = MetadataReference.CreateFromImage(cachedRef ?? cachedBytes),
                };
                KeySelfReference(state.SelfReference, cachedRef ?? cachedBytes);
                lock (s_lock) s_states[stateKey] = state;
                fromCache = true;
            }

            // 2. Whole unit skip: unchanged source + references since the last successful compile.
            if (state?.Image != null
                && state.SuccessAllowUnsafe == unit.AllowUnsafe
                && SameHashes(state.SuccessHashes, currentHashes)
                && (SameReferences(state.SuccessReferences, references)
                    || referenceKeys != null && state.SuccessReferenceKeys?.SequenceEqual(referenceKeys, StringComparer.Ordinal) == true)
                && state.SuccessAnalyzerKeys.SequenceEqual(analyzerKeys, StringComparer.OrdinalIgnoreCase)
                && state.SuccessWeavers.SequenceEqual(weavers))
            {
                lock (s_lock)
                {
                    state.Scripts = scripts;
                    state.References = [.. references];
                    state.AllowUnsafe = unit.AllowUnsafe;
                }
                return new CompileOutcome
                {
                    Image = state.Image,
                    Diagnostics = state.SuccessDiagnostics,
                    SelfReference = state.SelfReference,
                    Recompiled = false,
                    FromCache = fromCache,
                    Fingerprint = fingerprint,
                    ReferenceImage = state.ReferenceImage,
                };
            }

            // Asked only whether the build is current, so a unit that would compile answers with no image.
            if (cacheOnly) return new CompileOutcome { Diagnostics = [], Recompiled = true };

            // 3. Build the current tree set, reusing unchanged trees by content hash.
            var newTrees = new Dictionary<string, (ulong Hash, SyntaxTree Tree)>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in unit.Scripts)
            {
                ulong hash = currentHashes[file];
                if (state != null && state.Trees.TryGetValue(file, out (ulong Hash, SyntaxTree Tree) prev) && prev.Hash == hash)
                {
                    newTrees[file] = prev; // unchanged, reuse the exact tree
                }
                else
                {
                    var text = SourceText.From(fileBytes[file], fileBytes[file].Length, Encoding.UTF8);
                    newTrees[file] = (hash, CSharpSyntaxTree.ParseText(text, parseOptions, path: file));
                }
            }

            // 4. Reuse the prior compilation, swapping only changed trees; otherwise create fresh.
            CSharpCompilation compilation;
            if (state?.Compilation != null && state.Compilation.Options.AllowUnsafe == unit.AllowUnsafe)
            {
                compilation = state.Compilation;

                foreach ((string? path, (ulong Hash, SyntaxTree Tree) entry) in state.Trees)
                    if (!newTrees.TryGetValue(path, out (ulong Hash, SyntaxTree Tree) ne) || !ReferenceEquals(ne.Tree, entry.Tree))
                        compilation = compilation.RemoveSyntaxTrees(entry.Tree);

                foreach ((string? path, (ulong Hash, SyntaxTree Tree) entry) in newTrees)
                    if (!state.Trees.TryGetValue(path, out (ulong Hash, SyntaxTree Tree) oe) || !ReferenceEquals(oe.Tree, entry.Tree))
                        compilation = compilation.AddSyntaxTrees(entry.Tree);

                // Not state.References: a skipped compile updates those but leaves the compilation as it was.
                if (!SameReferences([.. compilation.ExternalReferences], references))
                    compilation = compilation.WithReferences(references);
            }
            else
            {
                compilation = CSharpCompilation.Create(unit.Name, newTrees.Values.Select(t => t.Tree), references,
                    BuildOptions(unit.AllowUnsafe, optimization));
            }

            // 5. Run the packages' source generators. What they add goes into the compilation that is emitted, not into
            //    the one kept for the next run; the driver is kept instead and reruns only what changed.
            var generatorDiagnostics = new List<Diagnostic>();
            CSharpCompilation emitted = compilation;
            GeneratorDriver? driver = null;
            (ImmutableArray<ISourceGenerator> generators, ImmutableArray<DiagnosticAnalyzer> packageAnalyzers) = LoadPackageAnalyzers(analyzers, generatorDiagnostics);
            var options = new BuildPropertyOptions(properties);
            if (generators.Length > 0)
            {
                driver = state?.Driver != null && state.AnalyzerKeys.SequenceEqual(analyzerKeys, StringComparer.OrdinalIgnoreCase)
                    ? state.Driver.WithUpdatedParseOptions(parseOptions)
                    : CSharpGeneratorDriver.Create(generators, parseOptions: parseOptions, optionsProvider: options);
                driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation withGenerated, out ImmutableArray<Diagnostic> generatorErrors);
                emitted = (CSharpCompilation)withGenerated;
                generatorDiagnostics.AddRange(generatorErrors.Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning));
            }

            // 6. Emit with an embedded PDB.
            using var peStream = new MemoryStream();
            EmitResult result = emitted.Emit(peStream,
                manifestResources: unit.Resources.Select(r => new ResourceDescription(r.Name, () => new MemoryStream(fileBytes[r.File]), isPublic: true)),
                options: new EmitOptions().WithDebugInformationFormat(DebugInformationFormat.Embedded));

            var diagnostics = result.Diagnostics
                .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
                .ToList();
            diagnostics.AddRange(generatorDiagnostics);
            diagnostics.AddRange(RunAnalyzers(emitted, packageAnalyzers, options));

            // An analyzer reporting an error is describing something that will not survive being run,
            // so it fails the compile the way the compiler's own errors do. Loading the assembly anyway
            // would report the problem and then hit it at run time regardless.
            bool blocked = diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
            byte[]? image = result.Success && !blocked ? peStream.ToArray() : null;
            byte[]? unwoven = image;
            MetadataReference? selfReference = image != null ? MetadataReference.CreateFromImage(image) : null;
            if (selfReference != null) KeySelfReference(selfReference, image!);

            // Weavers rewrite the image after the compiler is done. Dependents keep referencing the unwoven one.
            if (image != null && weaving is { Weavers.Count: > 0 })
            {
                Ember.Weavers.WeaveResult woven = Ember.Weavers.WeavePipeline.Run(image, weaving.Target with
                {
                    References = [.. references.OfType<PortableExecutableReference>().Select(r => r.FilePath).OfType<string>().Concat(peerPaths ?? [])],
                }, weaving.Weavers);
                diagnostics.AddRange(woven.Diagnostics.Select(WeaverDiagnostic));
                image = woven.Success ? woven.Image : null;
            }

            // 6. Update state. Compilation/trees/refs reflect what we just built; the success snapshot
            //    only advances when the emit actually succeeded (so a repeat of failing source does not
            //    get skipped and silently return the last good image).
            MetadataReference[] refArray = [.. references];
            lock (s_lock)
            {
                state ??= new UnitState();
                state.Trees = newTrees;
                state.Scripts = scripts;
                state.Compilation = compilation;
                state.References = refArray;
                state.AllowUnsafe = unit.AllowUnsafe;
                state.Optimization = optimization;
                state.AnalyzerKeys = analyzerKeys;
                state.Driver = driver;

                if (image != null)
                {
                    state.SuccessHashes = currentHashes;
                    state.SuccessReferences = refArray;
                    state.SuccessReferenceKeys = referenceKeys;
                    state.SuccessAnalyzerKeys = analyzerKeys;
                    state.SuccessWeavers = weavers;
                    state.SuccessAllowUnsafe = unit.AllowUnsafe;
                    state.SuccessDiagnostics = diagnostics;
                    state.Image = image;
                    state.ReferenceImage = ReferenceEquals(unwoven, image) ? null : unwoven;
                    state.SelfReference = selfReference;
                }
                s_states[stateKey] = state;
            }

            return new CompileOutcome
            {
                Image = image,
                Diagnostics = diagnostics,
                SelfReference = image != null ? state.SelfReference : null,
                Recompiled = true,
                Fingerprint = image != null ? fingerprint : null,
                ReferenceImage = image != null ? state.ReferenceImage : null,
            };
        }
    }

    private static Diagnostic WeaverDiagnostic(Ember.Weavers.WeaveDiagnostic d)
    {
        var at = new LinePosition(Math.Max(d.Line - 1, 0), Math.Max(d.Column - 1, 0));
        return Diagnostic.Create(new DiagnosticDescriptor("PROWLWEAVE001", "IL weaver", "{0}", "Compiler",
            d.IsError ? DiagnosticSeverity.Error : DiagnosticSeverity.Warning, true),
            d.File == null ? Location.None : Location.Create(d.File, default, new LinePositionSpan(at, at)), d.Message);
    }

    /// <summary>Prowl's script safety analyzers, also run live by the code editor.</summary>
    internal static readonly ImmutableArray<DiagnosticAnalyzer> s_scriptAnalyzers =
        ImmutableArray.Create<DiagnosticAnalyzer>(
            new ReloadDiagnosticAnalyzer(), new EngineObjectNullAnalyzer(), new ComponentConstructorAnalyzer(),
            new BlockingWaitAnalyzer(), new SceneAnalyzer());

    private static IEnumerable<Diagnostic> RunAnalyzers(CSharpCompilation compilation, ImmutableArray<DiagnosticAnalyzer> packageAnalyzers,
        AnalyzerConfigOptionsProvider options)
    {
        try
        {
            return compilation.WithAnalyzers(s_scriptAnalyzers.AddRange(packageAnalyzers), new AnalyzerOptions([], options))
                .GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult()
                .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning);
        }
        catch (Exception ex)
        {
            Runtime.Debug.LogWarning($"[ScriptCompiler] Script analyzers failed: {ex.Message}");
            return Array.Empty<Diagnostic>();
        }
    }

    /// <summary>The build_property.* values MSBuild would hand generators and analyzers as global options.</summary>
    private sealed class BuildPropertyOptions(IReadOnlyDictionary<string, string> properties) : AnalyzerConfigOptionsProvider
    {
        private static readonly Options s_none = new(new Dictionary<string, string>());

        public override AnalyzerConfigOptions GlobalOptions { get; } =
            new Options(properties.ToDictionary(p => "build_property." + p.Key, p => p.Value, AnalyzerConfigOptions.KeyComparer));

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => s_none;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => s_none;

        private sealed class Options(Dictionary<string, string> values) : AnalyzerConfigOptions
        {
            public override bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value) => values.TryGetValue(key, out value);
            public override IEnumerable<string> Keys => values.Keys;
        }
    }

    /// <summary>A file's path with its write time and size, so a file replaced in place by a package update is a new key.</summary>
    private static string FileKey(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? $"{path}|{info.LastWriteTimeUtc.Ticks}|{info.Length}" : path;
    }

    // FolderKey by content, so an analyzer folder copied again unchanged by an engine build keeps its key.
    private static string ContentFolderKey(string path)
    {
        try { return string.Join("||", [path, .. Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.dll").Order(StringComparer.Ordinal).Select(f => $"{f}|{ReferenceKeys.Content(f)}")]); }
        catch (DirectoryNotFoundException) { return path; }
    }

    // An analyzer's key with every assembly beside it, which it may load, so an updated helper gets a fresh context.
    internal static string FolderKey(string path)
    {
        try { return string.Join("||", [FileKey(path), .. Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.dll").Order(StringComparer.Ordinal).Select(FileKey)]); }
        catch (DirectoryNotFoundException) { return FileKey(path); }
    }

    // One reference per version of an analyzer file: loading an assembly is for good.
    private static readonly ConcurrentDictionary<string, AnalyzerFileReference> s_analyzerCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly AnalyzerLoader s_analyzerLoader = new();

    private static (ImmutableArray<ISourceGenerator> Generators, ImmutableArray<DiagnosticAnalyzer> Analyzers) LoadPackageAnalyzers(
        string[] analyzerPaths, List<Diagnostic> diagnostics)
    {
        if (analyzerPaths.Length == 0) return (ImmutableArray<ISourceGenerator>.Empty, ImmutableArray<DiagnosticAnalyzer>.Empty);

        var generators = ImmutableArray.CreateBuilder<ISourceGenerator>();
        var analyzers = ImmutableArray.CreateBuilder<DiagnosticAnalyzer>();
        foreach (string path in analyzerPaths)
        {
            string key = FolderKey(path);
            if (!s_analyzerCache.TryGetValue(key, out AnalyzerFileReference? reference))
            {
                reference = new AnalyzerFileReference(path, s_analyzerLoader);
                reference.AnalyzerLoadFailed += (_, e) => Runtime.Debug.LogWarning(
                    $"[ScriptCompiler] Could not load the analyzer {Path.GetFileName(path)}: {e.Message}");
                reference = s_analyzerCache.GetOrAdd(key, reference);
            }

            try
            {
                generators.AddRange(reference.GetGenerators(LanguageNames.CSharp));
                analyzers.AddRange(reference.GetAnalyzers(LanguageNames.CSharp));
            }
            catch (Exception ex)
            {
                diagnostics.Add(Diagnostic.Create(new DiagnosticDescriptor("PROWLGEN001", "Source generator not loaded",
                    "The source generators and analyzers in '{0}' could not be loaded: {1}", "Compiler", DiagnosticSeverity.Warning, true),
                    Location.None, Path.GetFileName(path), ex.Message));
            }
        }
        return (generators.ToImmutable(), analyzers.ToImmutable());
    }

    // Each analyzer assembly loads into a context of its own, so two packages shipping different builds of one assembly do
    // not collide; what the editor already has (Roslyn above all) resolves to the editor's copy.
    private sealed class AnalyzerLoader : IAnalyzerAssemblyLoader
    {
        private readonly Dictionary<string, Assembly> _loaded = new(StringComparer.OrdinalIgnoreCase);

        public void AddDependencyLocation(string fullPath) { }

        public Assembly LoadFromPath(string fullPath)
        {
            lock (_loaded)
            {
                string key = FolderKey(fullPath);
                if (_loaded.TryGetValue(key, out Assembly? known)) return known;
                var context = new AnalyzerLoadContext(Path.GetDirectoryName(fullPath)!);
                return _loaded[key] = context.LoadFromBytes(fullPath);
            }
        }
    }

    private sealed class AnalyzerLoadContext(string directory) : System.Runtime.Loader.AssemblyLoadContext($"Analyzer: {directory}")
    {
        protected override Assembly? Load(AssemblyName name)
        {
            // A process-wide resolver (Fody's) may answer with an assembly from another analyzer's context: not the editor's.
            try { if (Default.LoadFromAssemblyName(name) is var found && GetLoadContext(found) == Default) return found; }
            catch (Exception) when (name.Name != null) { }

            string beside = Path.Combine(directory, name.Name + ".dll");
            return File.Exists(beside) ? LoadFromBytes(beside) : null;
        }

        // Read into memory so the package folder is not held open and can still be updated or removed.
        public Assembly LoadFromBytes(string path) => LoadFromStream(new MemoryStream(File.ReadAllBytes(path)));
    }

    /// <summary>Severity overrides from the project's code style, applied on top of the built in ones.</summary>
    public static KeyValuePair<string, ReportDiagnostic>[] DiagnosticOverrides { get; set; } = [];

    private static CSharpCompilationOptions BuildOptions(bool allowUnsafe, OptimizationLevel optimization) =>
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            .WithPlatform(Platform.AnyCpu)
            .WithOptimizationLevel(optimization)
            .WithAllowUnsafe(allowUnsafe)
            .WithNullableContextOptions(NullableContextOptions.Annotations)
            .WithConcurrentBuild(true)
            // Referencing runtime implementation assemblies (from the TPA list) instead of ref
            // assemblies produces harmless version mismatch noise. Silence it.
            .WithSpecificDiagnosticOptions(
            [
                new KeyValuePair<string, ReportDiagnostic>("CS1701", ReportDiagnostic.Suppress),
                new KeyValuePair<string, ReportDiagnostic>("CS1702", ReportDiagnostic.Suppress),
                new KeyValuePair<string, ReportDiagnostic>("CS1705", ReportDiagnostic.Suppress),
                .. DiagnosticOverrides,
            ]);

    private static List<MetadataReference> BuildReferences(
        CompilationUnit unit,
        IReadOnlyDictionary<string, MetadataReference> peerRefs,
        IReadOnlyList<string> nugetDllPaths,
        IReadOnlySet<string>? projectAssemblies)
    {
        string engineDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // by simple assembly name
        var refs = new List<MetadataReference>();

        // Framework + engine assemblies: everything the editor process itself has loaded. An asmdef
        // that opts out of engine references excludes the assemblies living in the engine folder,
        // except the shared framework: a self-contained editor publish drops the whole .NET runtime
        // there too, and dropping it would leave the compile without System.Object (CS0518).
        string tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "";
        foreach (string path in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string name = Path.GetFileNameWithoutExtension(path);
            if (unit.NoEngineReferences && !ScriptCompiler.IsFrameworkAssembly(name) && IsUnderDirectory(path, engineDir))
                continue;
            // The project's own assemblies win over one of that name the editor carries, as a test host does.
            if (name == unit.Name || peerRefs.ContainsKey(name) || projectAssemblies?.Contains(name) == true)
                continue;
            if (!unit.IsEditorOnly && EditorOnlyAssemblies.Contains(name))
                continue;
            AddFileReference(refs, seen, name, path);
        }

        // Nothing above is guaranteed to land: an empty TPA list, or a filter that goes wrong, leaves a
        // compile with no System.Object at all (CS0518). Make sure the running corelib is in there.
        Assembly corelib = typeof(object).Assembly;
        string corelibName = corelib.GetName().Name ?? "System.Private.CoreLib";
        if (!seen.Contains(corelibName))
            AddFileReference(refs, seen, corelibName, corelib.Location);

        // User scripts resolve [ReloadIgnore], [ReloadInitializer] and the reload interfaces out of
        // Prowl.Ember.Contracts. It reaches the editor as a lazily loaded transitive dependency, so it may not be
        // in the trusted-platform-assemblies list above and has to be referenced explicitly.
        if (!unit.NoEngineReferences)
        {
            string contractsPath = typeof(Prowl.Ember.IReloadAware).Assembly.Location;
            AddFileReference(refs, seen, Path.GetFileNameWithoutExtension(contractsPath), contractsPath);
        }

        // Managed plugins.
        foreach (string pluginPath in unit.ManagedPluginPaths)
            AddFileReference(refs, seen, SameAssembly.NameOf(pluginPath), pluginPath);

        // Peer user assemblies compiled earlier this run (in dependency order), referenced in memory.
        foreach (string refName in unit.AssemblyReferences)
            if (peerRefs.TryGetValue(refName, out MetadataReference? mref) && seen.Add(refName))
                refs.Add(mref);

        // NuGet package assemblies.
        foreach (string dll in nugetDllPaths)
            AddFileReference(refs, seen, Path.GetFileNameWithoutExtension(dll), dll);

        return refs;
    }

    /// <summary>The one reference to a file as it is now, so units compiled against it see the same reference until it changes.</summary>
    internal static MetadataReference FileReference(string path)
        => s_refCache.TryGetValue(FileKey(path), out MetadataReference? known) ? known : s_refCache.GetOrAdd(FileKey(path), MetadataReference.CreateFromFile(path));

    private static void AddFileReference(List<MetadataReference> refs, HashSet<string> seen, string name, string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        if (!seen.Add(name)) return; // first definition of a given assembly name wins

        string key = FileKey(path);
        if (!s_refCache.TryGetValue(key, out MetadataReference? mref))
        {
            try { mref = MetadataReference.CreateFromFile(path); }
            catch { return; } // native library or unreadable file
            // A parallel compile may have added one first, and units compare references by identity.
            mref = s_refCache.GetOrAdd(key, mref);
        }
        refs.Add(mref);
    }

    private static string Fingerprint(CompilationUnit unit, OptimizationLevel optimization, CSharpParseOptions parseOptions,
        Dictionary<string, ulong> hashes, string[] referenceKeys, string[] analyzerKeys, string[] weavers)
    {
        var text = new StringBuilder();
        text.Append("2|").Append(typeof(CSharpCompilation).Assembly.GetName().Version).Append('|').Append(unit.Name)
            .Append('|').Append(unit.AllowUnsafe).Append('|').Append(optimization).Append('|').Append(parseOptions.LanguageVersion)
            .Append('|').AppendJoin(';', parseOptions.PreprocessorSymbolNames.Order(StringComparer.Ordinal)).Append('\n');
        foreach ((string file, ulong hash) in hashes.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase))
            text.Append(file).Append('=').Append(hash).Append('\n');
        foreach ((string name, string file) in unit.Resources.Select(r => (r.Name, r.File)))
            text.Append("res ").Append(name).Append('=').Append(file).Append('\n');
        text.AppendJoin('\n', referenceKeys).Append('\n');
        text.AppendJoin('\n', analyzerKeys).Append('\n').AppendJoin('\n', weavers);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    // Null when a reference has no stable identity, which leaves the unit uncached.
    private static string[]? ReferenceKeyList(List<MetadataReference> references)
    {
        var keys = new string[references.Count];
        for (int i = 0; i < keys.Length; i++)
        {
            if (s_refKeys.TryGetValue(references[i], out string? key)) keys[i] = "unit " + key;
            else if (references[i] is PortableExecutableReference { FilePath: { } path }) keys[i] = ReferenceKeys.Api(path);
            else return null;
        }
        return keys;
    }

    private static void KeySelfReference(MetadataReference reference, byte[] image)
    {
        if (ReferenceKeys.Api(image) is { } key) s_refKeys.AddOrUpdate(reference, key);
    }

    private static (byte[]? Image, byte[]? Reference) LoadCache(string imagePath, string fingerprint)
    {
        try
        {
            if (!File.Exists(imagePath + ".stamp") || File.ReadAllText(imagePath + ".stamp") != fingerprint) return (null, null);
            byte[] image = File.ReadAllBytes(imagePath);
            return (image, File.Exists(imagePath + ".ref") ? File.ReadAllBytes(imagePath + ".ref") : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, null); }
    }

    /// <summary>Call before overwriting a cached image, so a write cut short never passes for the old build.</summary>
    internal static void ForgetCache(string imagePath)
    {
        try { File.Delete(imagePath + ".stamp"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Marks the image just written to <paramref name="imagePath"/> as built from the inputs of <paramref name="outcome"/>.</summary>
    internal static void SaveCache(string imagePath, CompileOutcome outcome)
    {
        if (outcome.Fingerprint == null) return;
        try
        {
            if (outcome.ReferenceImage != null) File.WriteAllBytes(imagePath + ".ref", outcome.ReferenceImage);
            else File.Delete(imagePath + ".ref");
            File.WriteAllText(imagePath + ".stamp", outcome.Fingerprint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Runtime.Debug.LogWarning($"[ScriptCompiler] Could not save the build cache of {Path.GetFileName(imagePath)}: {ex.Message}");
        }
    }

    private static bool SameHashes(Dictionary<string, ulong> a, Dictionary<string, ulong> b)
    {
        if (a.Count != b.Count) return false;
        foreach ((string? key, ulong hash) in b)
            if (!a.TryGetValue(key, out ulong h) || h != hash) return false;
        return true;
    }

    private static bool SameReferences(MetadataReference[] a, List<MetadataReference> b)
    {
        if (a.Length != b.Count) return false;
        for (int i = 0; i < b.Count; i++)
            if (!ReferenceEquals(a[i], b[i])) return false;
        return true;
    }

    private static ulong Fnv1a64(byte[] data)
    {
        ulong hash = 14695981039346656037UL;
        foreach (byte b in data)
        {
            hash ^= b;
            hash *= 1099511628211UL;
        }
        return hash;
    }

    private static bool IsUnderDirectory(string path, string dir)
    {
        try { return Path.GetFullPath(path).StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }
}

/// <summary>
/// Resolves the NuGet package assemblies a unit compiles against. Packages come from the project's
/// Directory.Build.props, which the generated .csproj auto imports, so resolution runs `dotnet restore`
/// (only when the props file has changed) and reads the resulting <c>project.assets.json</c>. Results
/// are cached to disk keyed off the props file's timestamp so the common inner loop never restores.
/// </summary>
internal static class NuGetReferenceResolver
{
    private static readonly JsonSerializerOptions s_indented = new() { WriteIndented = true };

    // Replaced by tests so no real dotnet process runs.
    internal static Func<IReadOnlyList<string>, string, (int exitCode, string stdout, string stderr)> s_runDotnet = ScriptCompiler.RunDotnetCommand;

    private const long RestoreRetryMilliseconds = 60_000;

    // When each failed restore may be tried again, so an offline editor does not wait on one every compile.
    internal static readonly ConcurrentDictionary<(string CsprojPath, DateTime PropsTime), long> s_failedRestores = new();

    /// <summary>Whether <see cref="Resolve"/> would run a restore rather than read its cache.</summary>
    public static bool NeedsRestore(Project project, List<CompilationUnit> units)
    {
        if (!ScriptCompiler.ProjectDeclaresPackages(project)) return false;
        string propsPath = Path.Combine(project.RootPath, "Directory.Build.props");
        string cachePath = Path.Combine(project.ScriptAssemblyPath, "nuget-refs.json");
        DateTime propsTime = File.Exists(propsPath) ? File.GetLastWriteTimeUtc(propsPath) : DateTime.MinValue;
        return !File.Exists(cachePath) || File.GetLastWriteTimeUtc(cachePath) < propsTime
            || LoadCache(cachePath) is not { } cached || !units.All(u => cached.ContainsKey(u.Name));
    }

    /// <summary>Per unit list of absolute package assembly paths. Empty when the project has no packages.</summary>
    public static Dictionary<string, List<string>> Resolve(Project project, List<CompilationUnit> units)
    {
        var empty = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (!ScriptCompiler.ProjectDeclaresPackages(project))
            return empty;

        string propsPath = Path.Combine(project.RootPath, "Directory.Build.props");
        string cachePath = Path.Combine(project.ScriptAssemblyPath, "nuget-refs.json");
        DateTime propsTime = File.Exists(propsPath) ? File.GetLastWriteTimeUtc(propsPath) : DateTime.MinValue;

        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        // Fresh cache: reuse it, and restore only the units it lacks.
        if (File.Exists(cachePath) && File.GetLastWriteTimeUtc(cachePath) >= propsTime)
        {
            result = LoadCache(cachePath) ?? result;
            if (units.All(u => result.ContainsKey(u.Name))) return result;
        }

        // Refresh: restore each unit and parse its assets immediately (the units share one
        // obj/project.assets.json, so each is parsed before the next restore overwrites it).
        string assetsPath = Path.Combine(project.RootPath, "obj", "project.assets.json");

        var failed = new List<string>();
        foreach (CompilationUnit unit in units.Where(u => !result.ContainsKey(u.Name)).ToList())
        {
            if (s_failedRestores.TryGetValue((unit.CsprojPath, propsTime), out long retryAt) && Environment.TickCount64 < retryAt)
            {
                failed.Add(unit.Name);
                continue;
            }

            Runtime.Debug.Log($"[ScriptCompiler] Restoring NuGet packages for {unit.Name}...");
            (int exit, string? stdout, string? stderr) = s_runDotnet(["restore", unit.CsprojPath], project.RootPath);
            if (exit != 0)
            {
                Runtime.Debug.LogError($"[ScriptCompiler] Package restore failed for {unit.Name}.");
                ScriptCompiler.LogBuildOutput(stdout, stderr);
                s_failedRestores[(unit.CsprojPath, propsTime)] = Environment.TickCount64 + RestoreRetryMilliseconds;
                failed.Add(unit.Name);
                continue;
            }
            result[unit.Name] = ParseAssetsFile(assetsPath);
        }

        if (result.Count > 0) SaveCache(cachePath, result);
        foreach (string name in failed) result[name] = [];
        return result;
    }

    internal static List<string> ParseAssetsFile(string assetsPath)
    {
        var result = new List<string>();
        if (!File.Exists(assetsPath)) return result;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(assetsPath));
            JsonElement root = doc.RootElement;

            var folders = new List<string>();
            if (root.TryGetProperty("packageFolders", out JsonElement pf))
                foreach (JsonProperty f in pf.EnumerateObject())
                    folders.Add(f.Name);

            if (!root.TryGetProperty("targets", out JsonElement targets)) return result;

            foreach (JsonProperty target in targets.EnumerateObject())
            {
                if (target.Name.Contains('/')) continue; // skip runtime specific (RID) targets

                foreach (JsonProperty pkg in target.Value.EnumerateObject())
                {
                    if (!pkg.Value.TryGetProperty("compile", out JsonElement compile)) continue;

                    int slash = pkg.Name.IndexOf('/');
                    if (slash < 0) continue;
                    string id = pkg.Name[..slash];
                    string version = pkg.Name[(slash + 1)..];

                    foreach (JsonProperty item in compile.EnumerateObject())
                    {
                        string rel = item.Name;
                        if (rel.EndsWith("_._", StringComparison.Ordinal)) continue; // empty placeholder

                        string relNative = rel.Replace('/', Path.DirectorySeparatorChar);
                        foreach (string folder in folders)
                        {
                            string abs = Path.Combine(folder, id.ToLowerInvariant(), version.ToLowerInvariant(), relNative);
                            if (File.Exists(abs)) { result.Add(abs); break; }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Runtime.Debug.LogWarning($"[ScriptCompiler] Failed to read package references: {ex.Message}");
        }

        return result;
    }

    private static Dictionary<string, List<string>>? LoadCache(string path)
    {
        try
        {
            Dictionary<string, List<string>>? data = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(path));
            return data == null ? null : new Dictionary<string, List<string>>(data, StringComparer.OrdinalIgnoreCase);
        }
        catch { return null; }
    }

    private static void SaveCache(string path, Dictionary<string, List<string>> data)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(data, s_indented));
        }
        catch (Exception ex)
        {
            Runtime.Debug.LogWarning($"[ScriptCompiler] Failed to cache package references: {ex.Message}");
        }
    }
}
