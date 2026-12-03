using System;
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
    }

    private sealed class UnitState
    {
        public Dictionary<string, (ulong Hash, SyntaxTree Tree)> Trees = [with(StringComparer.OrdinalIgnoreCase)];
        public CSharpCompilation? Compilation;
        public MetadataReference[] References = Array.Empty<MetadataReference>();
        public bool AllowUnsafe;
        public OptimizationLevel Optimization;

        // The analyzer assemblies whose source generators ran last, the build properties they were given, and the
        // driver that ran them. A driver keeps what each incremental generator computed, so the next run only redoes
        // what the edit touched.
        public string[] AnalyzerPaths = Array.Empty<string>();
        public string OptionsKey = "";
        public GeneratorDriver? Driver;

        // Snapshot of the last SUCCESSFUL compile, used to decide the whole unit skip.
        public Dictionary<string, ulong> SuccessHashes = [with(StringComparer.OrdinalIgnoreCase)];
        public MetadataReference[] SuccessReferences = Array.Empty<MetadataReference>();
        public string[] SuccessAnalyzerPaths = Array.Empty<string>();
        public string SuccessOptionsKey = "";
        public byte[]? Image;
        public MetadataReference? SelfReference;
        public IReadOnlyList<Diagnostic> Diagnostics = Array.Empty<Diagnostic>();
    }

    private static readonly Dictionary<string, MetadataReference> s_refCache = [with(StringComparer.OrdinalIgnoreCase)];
    private static readonly Dictionary<string, UnitState> s_states = [];
    private static readonly Lock s_lock = new();

    internal static readonly CSharpParseOptions EditorParseOptions = ParseOptions(ScriptCompiler.EditorDefines);

    internal static CSharpParseOptions ParseOptions(IEnumerable<string> defines)
        => new CSharpParseOptions(LanguageVersion.Latest).WithPreprocessorSymbols(defines);

    /// <summary>What the last editor compile of one unit used, so the code editor sees the same project.</summary>
    internal sealed record ScriptContext(string UnitName, MetadataReference[] References, string[] Scripts,
        CSharpCompilationOptions Options, CSharpParseOptions ParseOptions);

    /// <summary>The editor compile context of the unit that owns <paramref name="scriptPath"/>, if it has been compiled.</summary>
    internal static bool TryGetScriptContext(string projectRoot, string scriptPath, out ScriptContext? context)
    {
        context = null;
        string prefix = projectRoot + "::";
        lock (s_lock)
        {
            foreach ((string? key, UnitState? state) in s_states)
            {
                // Player builds share the cache under a "::player:" suffix and are not what the editor runs.
                if (!key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || key.Contains("::player:", StringComparison.Ordinal))
                    continue;
                string[] scripts = state.Trees.Keys.Select(Path.GetFullPath).ToArray();
                if (!scripts.Contains(scriptPath, StringComparer.OrdinalIgnoreCase)) continue;

                context = new ScriptContext(key.Substring(prefix.Length), state.References, scripts,
                    BuildOptions(state.AllowUnsafe, state.Optimization), EditorParseOptions);
                return true;
            }
        }
        return false;
    }

    /// <summary>Drops all cached compilation state (call when a project closes).</summary>
    public static void Reset()
    {
        lock (s_lock) s_states.Clear();
    }

    /// <summary>
    /// Compile one unit. <paramref name="stateKey"/> uniquely identifies the unit across projects and
    /// always comes with the same <paramref name="optimization"/>. <paramref name="peerRefs"/> holds
    /// references to units compiled earlier this run, <paramref name="nugetDllPaths"/> is the resolved
    /// package set, and <paramref name="analyzerPaths"/> the packages' analyzer assemblies: their source
    /// generators run over the unit before it is emitted, and their analyzers over what is emitted, both
    /// given <paramref name="analyzerOptions"/>, the build properties MSBuild would hand them.
    /// </summary>
    public static CompileOutcome Compile(
        string stateKey,
        CompilationUnit unit,
        OptimizationLevel optimization,
        IReadOnlyDictionary<string, MetadataReference> peerRefs,
        IReadOnlyList<string> nugetDllPaths,
        CSharpParseOptions? parseOptions = null,
        IReadOnlyList<string>? analyzerPaths = null,
        IReadOnlyDictionary<string, string>? analyzerOptions = null)
    {
        string[] analyzers = [.. analyzerPaths ?? []];
        analyzerOptions ??= new Dictionary<string, string>();
        string optionsKey = string.Join("\n", analyzerOptions.OrderBy(o => o.Key, StringComparer.OrdinalIgnoreCase).Select(o => $"{o.Key}={o.Value}"));
        parseOptions ??= EditorParseOptions;
        lock (s_lock)
        {
            // 1. Read + hash every source file.
            var currentHashes = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
            var fileBytes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in unit.Scripts)
            {
                byte[] bytes;
                try { bytes = File.ReadAllBytes(file); }
                catch { bytes = Array.Empty<byte>(); }
                fileBytes[file] = bytes;
                currentHashes[file] = Fnv1a64(bytes);
            }

            List<MetadataReference> references = BuildReferences(unit, peerRefs, nugetDllPaths);
            s_states.TryGetValue(stateKey, out UnitState? state);

            // The reuse below never compares levels, so a key that switched level would hand back the old build
            if (state != null && state.Optimization != optimization)
                throw new InvalidOperationException(
                    $"'{stateKey}' was compiled at {state.Optimization} and cannot be recompiled at {optimization}.");

            // 2. Whole unit skip: unchanged source + references since the last successful compile.
            if (state?.Image != null
                && state.AllowUnsafe == unit.AllowUnsafe
                && SameHashes(state.SuccessHashes, currentHashes)
                && SameReferences(state.SuccessReferences, references)
                && state.SuccessAnalyzerPaths.SequenceEqual(analyzers, StringComparer.OrdinalIgnoreCase)
                && state.SuccessOptionsKey == optionsKey)
            {
                return new CompileOutcome
                {
                    Image = state.Image,
                    Diagnostics = state.Diagnostics,
                    SelfReference = state.SelfReference,
                    Recompiled = false
                };
            }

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
            if (state?.Compilation != null && state.AllowUnsafe == unit.AllowUnsafe)
            {
                compilation = state.Compilation;

                foreach ((string? path, (ulong Hash, SyntaxTree Tree) entry) in state.Trees)
                    if (!newTrees.TryGetValue(path, out (ulong Hash, SyntaxTree Tree) ne) || !ReferenceEquals(ne.Tree, entry.Tree))
                        compilation = compilation.RemoveSyntaxTrees(entry.Tree);

                foreach ((string? path, (ulong Hash, SyntaxTree Tree) entry) in newTrees)
                    if (!state.Trees.TryGetValue(path, out (ulong Hash, SyntaxTree Tree) oe) || !ReferenceEquals(oe.Tree, entry.Tree))
                        compilation = compilation.AddSyntaxTrees(entry.Tree);

                if (!SameReferences(state.References, references))
                    compilation = compilation.WithReferences(references);
            }
            else
            {
                compilation = CSharpCompilation.Create(unit.Name, newTrees.Values.Select(t => t.Tree), references,
                    BuildOptions(unit.AllowUnsafe, optimization));
            }

            // 5. Run the packages' source generators. What they add goes into the compilation that is emitted, not
            //    into the one kept for the next run, which stays the user's sources only so the tree swapping above
            //    keeps working; the driver is kept instead, and reruns only what changed.
            var generatorDiagnostics = new List<Diagnostic>();
            CSharpCompilation emitted = compilation;
            GeneratorDriver? driver = null;
            (ImmutableArray<ISourceGenerator> generators, ImmutableArray<DiagnosticAnalyzer> packageAnalyzers) = LoadPackageAnalyzers(analyzers, generatorDiagnostics);
            var options = new GlobalOptionsProvider(analyzerOptions);
            if (generators.Length > 0)
            {
                if (state?.Driver != null && state.AnalyzerPaths.SequenceEqual(analyzers, StringComparer.OrdinalIgnoreCase))
                {
                    driver = state.Driver.WithUpdatedParseOptions(parseOptions);
                    // New options are a new input, which every generator reading them reruns for; the same ones aren't.
                    if (state.OptionsKey != optionsKey) driver = driver.WithUpdatedAnalyzerConfigOptions(options);
                }
                else driver = CSharpGeneratorDriver.Create(generators, parseOptions: parseOptions, optionsProvider: options);
                driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation withGenerated, out ImmutableArray<Diagnostic> generatorErrors);
                emitted = (CSharpCompilation)withGenerated;
                generatorDiagnostics.AddRange(generatorErrors.Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning));
            }

            // 6. Emit with an embedded PDB.
            using var peStream = new MemoryStream();
            EmitResult result = emitted.Emit(peStream,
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

            // 7. Update state. Compilation/trees/refs reflect what we just built; the success snapshot
            //    only advances when the emit actually succeeded (so a repeat of failing source does not
            //    get skipped and silently return the last good image).
            MetadataReference[] refArray = [.. references];
            state ??= new UnitState();
            state.Trees = newTrees;
            state.Compilation = compilation;
            state.References = refArray;
            state.AllowUnsafe = unit.AllowUnsafe;
            state.Optimization = optimization;
            state.Diagnostics = diagnostics;
            state.AnalyzerPaths = analyzers;
            state.OptionsKey = optionsKey;
            state.Driver = driver;

            if (image != null)
            {
                state.SuccessHashes = currentHashes;
                state.SuccessReferences = refArray;
                state.SuccessAnalyzerPaths = analyzers;
                state.SuccessOptionsKey = optionsKey;
                state.Image = image;
                state.SelfReference = MetadataReference.CreateFromImage(image);
            }
            s_states[stateKey] = state;

            return new CompileOutcome
            {
                Image = image,
                Diagnostics = diagnostics,
                SelfReference = image != null ? state.SelfReference : null,
                Recompiled = true
            };
        }
    }

    /// <summary>Prowl's script safety analyzers, also run live by the code editor.</summary>
    internal static readonly ImmutableArray<DiagnosticAnalyzer> ScriptAnalyzers =
        ImmutableArray.Create<DiagnosticAnalyzer>(
            new ReloadDiagnosticAnalyzer(), new EngineObjectNullAnalyzer(), new ComponentConstructorAnalyzer(),
            new BlockingWaitAnalyzer(), new SceneAnalyzer());

    /// <summary>
    /// Run the Prowl script-safety analyzers, and the packages' own, over the compilation and surface their
    /// diagnostics. A package analyzer that throws is reported as a warning (AD0001) rather than failing the rest.
    /// </summary>
    private static IEnumerable<Diagnostic> RunAnalyzers(CSharpCompilation compilation, ImmutableArray<DiagnosticAnalyzer> packageAnalyzers,
        AnalyzerConfigOptionsProvider options)
    {
        try
        {
            return compilation.WithAnalyzers(ScriptAnalyzers.AddRange(packageAnalyzers), new AnalyzerOptions([], options))
                .GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult()
                .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning);
        }
        catch (Exception ex)
        {
            Runtime.Debug.LogWarning($"[ScriptCompiler] Script analyzers failed: {ex.Message}");
            return Array.Empty<Diagnostic>();
        }
    }

    // One reference per analyzer file for the session: loading an assembly is for good, and Roslyn caches what a
    // reference finds in it. A file that changes is a new package version at a new path.
    private static readonly Dictionary<string, AnalyzerFileReference> s_analyzerCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly AnalyzerLoader s_analyzerLoader = new();

    /// <summary>
    /// The C# source generators and analyzers in these analyzer assemblies. One that cannot be loaded is reported as a
    /// warning and skipped.
    /// </summary>
    private static (ImmutableArray<ISourceGenerator> Generators, ImmutableArray<DiagnosticAnalyzer> Analyzers) LoadPackageAnalyzers(
        string[] analyzerPaths, List<Diagnostic> diagnostics)
    {
        if (analyzerPaths.Length == 0) return (ImmutableArray<ISourceGenerator>.Empty, ImmutableArray<DiagnosticAnalyzer>.Empty);

        var generators = ImmutableArray.CreateBuilder<ISourceGenerator>();
        var analyzers = ImmutableArray.CreateBuilder<DiagnosticAnalyzer>();
        foreach (string path in analyzerPaths)
        {
            if (!s_analyzerCache.TryGetValue(path, out AnalyzerFileReference? reference))
            {
                reference = new AnalyzerFileReference(path, s_analyzerLoader);
                reference.AnalyzerLoadFailed += (_, e) => Runtime.Debug.LogWarning(
                    $"[ScriptCompiler] Could not load the analyzer {Path.GetFileName(path)}: {e.Message}");
                s_analyzerCache[path] = reference;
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

    /// <summary>
    /// Build properties handed to analyzers and generators the way MSBuild hands them: as global options
    /// (<c>build_property.RootNamespace</c> and the like), which every file sees too.
    /// </summary>
    private sealed class GlobalOptionsProvider(IReadOnlyDictionary<string, string> values) : AnalyzerConfigOptionsProvider
    {
        private readonly Options _options = new(values);

        public override AnalyzerConfigOptions GlobalOptions => _options;
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => _options;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => _options;

        private sealed class Options(IReadOnlyDictionary<string, string> values) : AnalyzerConfigOptions
        {
            // Keys are case insensitive, as in a config file.
            private readonly Dictionary<string, string> _values = new(values, StringComparer.OrdinalIgnoreCase);

            public override bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value)
                => _values.TryGetValue(key, out value);

            public override IEnumerable<string> Keys => _values.Keys;
        }
    }

    /// <summary>
    /// Loads an analyzer assembly into a context of its own, so two packages shipping different builds of one assembly do
    /// not collide. What the editor already has, Roslyn above all, resolves to the editor's copy, so a generator runs
    /// against the compiler that hosts it; anything else is looked for beside the analyzer.
    /// </summary>
    private sealed class AnalyzerLoader : IAnalyzerAssemblyLoader
    {
        private readonly Dictionary<string, Assembly> _loaded = new(StringComparer.OrdinalIgnoreCase);

        public void AddDependencyLocation(string fullPath) { }

        public Assembly LoadFromPath(string fullPath)
        {
            lock (_loaded)
            {
                if (_loaded.TryGetValue(fullPath, out Assembly? known)) return known;
                var context = new AnalyzerLoadContext(Path.GetDirectoryName(fullPath)!);
                return _loaded[fullPath] = context.LoadFromAssemblyPath(fullPath);
            }
        }
    }

    private sealed class AnalyzerLoadContext(string directory) : System.Runtime.Loader.AssemblyLoadContext($"Analyzer: {directory}")
    {
        protected override Assembly? Load(AssemblyName name)
        {
            try { return Default.LoadFromAssemblyName(name); }
            catch (Exception) when (name.Name != null) { }

            string beside = Path.Combine(directory, name.Name + ".dll");
            return File.Exists(beside) ? LoadFromAssemblyPath(beside) : null;
        }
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
        IReadOnlyList<string> nugetDllPaths)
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
            AddFileReference(refs, seen, Path.GetFileNameWithoutExtension(pluginPath), pluginPath);

        // Peer user assemblies compiled earlier this run (in dependency order), referenced in memory.
        foreach (string refName in unit.AssemblyReferences)
            if (peerRefs.TryGetValue(refName, out MetadataReference? mref) && seen.Add(refName))
                refs.Add(mref);

        // NuGet package assemblies.
        foreach (string dll in nugetDllPaths)
            AddFileReference(refs, seen, Path.GetFileNameWithoutExtension(dll), dll);

        return refs;
    }

    private static void AddFileReference(List<MetadataReference> refs, HashSet<string> seen, string name, string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        if (!seen.Add(name)) return; // first definition of a given assembly name wins

        if (!s_refCache.TryGetValue(path, out MetadataReference? mref))
        {
            try { mref = MetadataReference.CreateFromFile(path); }
            catch { return; } // native library or unreadable file
            s_refCache[path] = mref;
        }
        refs.Add(mref);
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
/// What a unit takes from its NuGet packages: the assemblies it compiles against, the analyzer assemblies, source
/// generators among them, that run over it, and the build properties MSBuild would hand those (null with no analyzers).
/// </summary>
internal sealed record PackageAssets(List<string> References, List<string> Analyzers, Dictionary<string, string>? AnalyzerOptions = null)
{
    public static PackageAssets Empty => new([], []);
}

/// <summary>
/// Resolves what a unit takes from NuGet packages. Packages come from the project's Directory.Build.props, which the
/// generated .csproj auto imports, so resolution runs `dotnet restore` (only when the props files have changed) and
/// reads the resulting <c>project.assets.json</c>. Results are cached to disk keyed off what the props files hold so
/// the common inner loop never restores.
/// </summary>
internal static class NuGetReferenceResolver
{
    private static readonly JsonSerializerOptions s_indented = new() { WriteIndented = true };

    /// <summary>Per unit list of absolute package assembly paths. Empty when the project has no packages.</summary>
    public static Dictionary<string, PackageAssets> Resolve(Project project, List<CompilationUnit> units)
    {
        var empty = new Dictionary<string, PackageAssets>(StringComparer.OrdinalIgnoreCase);
        if (!ScriptCompiler.ProjectDeclaresPackages(project))
            return empty;

        string propsPath = Path.Combine(project.RootPath, "Directory.Build.props");
        // Named apart from the old nuget-refs.json, which held references only, so a project compiled before analyzers
        // were resolved restores once more instead of reading a cache with none in it.
        string cachePath = Path.Combine(project.ScriptAssemblyPath, "nuget-assets.json");
        // What the cache was made from, compared whole. Under central package management the versions are in the
        // Directory.Packages.props MSBuild imports, so that file counts, and which one it is: one appearing, going, or
        // put back as it was (a rolled back package change restores a file with its old time) restores again, where a
        // check for a newer file misses every change that makes nothing newer.
        string keyPath = Path.Combine(project.ScriptAssemblyPath, "nuget-assets.key");
        // What the cache holds counts too: one made before the analyzers' build properties were read restores once more.
        string key = CacheFormat + InputsKey(propsPath, Packages.NuGetPropsFile.ImportedCentralFile(project.RootPath));

        // What a unit gets from the props files depends on them and on its name alone (the editor-only group is chosen
        // by the name; units reference each other's built assemblies, never each other's packages). So the cache holds
        // each unit restored for the props as they are, and a unit it doesn't hold yet (a package's new assembly, an
        // editor unit after a player build restored only the shipped ones) is restored and added.
        Dictionary<string, PackageAssets> cache = File.Exists(cachePath) && ReadKey(keyPath) == key
            ? LoadCache(cachePath) ?? new(StringComparer.OrdinalIgnoreCase)
            : new(StringComparer.OrdinalIgnoreCase);
        List<CompilationUnit> missing = [.. units.Where(u => !cache.ContainsKey(u.Name))];
        if (missing.Count == 0) return cache;

        // Restore each unit and parse its assets immediately (the units share one obj/project.assets.json, so each is
        // parsed before the next restore overwrites it).
        var result = new Dictionary<string, PackageAssets>(cache, StringComparer.OrdinalIgnoreCase);
        string assetsPath = Path.Combine(project.RootPath, "obj", "project.assets.json");
        bool restored = false;

        foreach (CompilationUnit unit in missing)
        {
            Runtime.Debug.Log($"[ScriptCompiler] Restoring NuGet packages for {unit.Name}...");
            (int exit, string? stdout, string? stderr) = ScriptCompiler.RunDotnetCommand(["restore", unit.CsprojPath], project.RootPath);
            if (exit != 0)
            {
                // Compiled without its packages this time, and never cached so: the next compile tries again, as
                // after the network comes back.
                Runtime.Debug.LogError($"[ScriptCompiler] Package restore failed for {unit.Name}.");
                ScriptCompiler.LogBuildOutput(stdout, stderr);
                result[unit.Name] = PackageAssets.Empty;
                continue;
            }
            PackageAssets assets = ParseAssetsFile(assetsPath);
            result[unit.Name] = assets;
            if (assets.Analyzers.Count > 0)
            {
                // Without the build properties the analyzers run all the same, this once: the unit isn't cached, so
                // the next compile asks again.
                if (ReadAnalyzerOptions(project, unit) is not { } options) continue;
                result[unit.Name] = assets = assets with { AnalyzerOptions = options };
            }
            cache[unit.Name] = assets;
            restored = true;
        }

        // The old key goes first and the new one last, so a key never vouches for a cache it wasn't made with.
        if (restored && DeleteKey(keyPath) && SaveCache(cachePath, cache)) WriteKey(keyPath, key);
        return result;
    }

    private const string CacheFormat = "assets+options\n";

    /// <summary>
    /// The build properties MSBuild hands a unit's analyzers and generators (<c>build_property.RootNamespace</c> and
    /// the like, and any a package's props make visible), read from the global config its build would write. Null when
    /// it can't be made.
    /// </summary>
    internal static Dictionary<string, string>? ReadAnalyzerOptions(Project project, CompilationUnit unit)
    {
        (int exit, string? stdout, string? stderr) = ScriptCompiler.RunDotnetCommand(
            ["msbuild", unit.CsprojPath, "-nologo", "-t:GenerateMSBuildEditorConfigFile", "-getProperty:GeneratedMSBuildEditorConfigFile"],
            project.RootPath);
        // The value asked for is what's printed, relative to the project file.
        string? written = stdout?.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
        if (exit != 0 || string.IsNullOrEmpty(written))
        {
            Runtime.Debug.LogWarning($"[ScriptCompiler] The build properties for {unit.Name}'s package analyzers couldn't be read, so they run without them.");
            ScriptCompiler.LogBuildOutput(stdout, stderr);
            return null;
        }
        try
        {
            return ParseGlobalConfig(File.ReadAllText(Path.Combine(Path.GetDirectoryName(unit.CsprojPath)!, written)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Runtime.Debug.LogWarning($"[ScriptCompiler] The build properties for {unit.Name}'s package analyzers couldn't be read, so they run without them: {ex.Message}");
            return null;
        }
    }

    /// <summary>The options a global analyzer config sets for every file: its key = value lines, but for the is_global marker.</summary>
    internal static Dictionary<string, string> ParseGlobalConfig(string text)
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            if (line[0] == '[') break; // a section for some files only
            int equals = line.IndexOf('=');
            if (equals <= 0) continue;
            string name = line[..equals].Trim();
            if (!name.Equals("is_global", StringComparison.OrdinalIgnoreCase)) options[name] = line[(equals + 1)..].Trim();
        }
        return options;
    }

    // Each file's full path and a hash of what it holds ("-" for none given, "none" for one not there). One that can't
    // be read never matches, so it restores.
    internal static string InputsKey(params string?[] files)
    {
        var key = new StringBuilder();
        foreach (string? file in files)
        {
            key.Append(file == null ? "-" : Path.GetFullPath(file)).Append('|');
            try
            {
                key.Append(file != null && File.Exists(file)
                    ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))) : "none");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                key.Append("unreadable-").Append(Guid.NewGuid().ToString("N"));
            }
            key.Append('\n');
        }
        return key.ToString();
    }

    private static string? ReadKey(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool DeleteKey(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Runtime.Debug.LogWarning($"[ScriptCompiler] Failed to clear what the package cache was made from, so it isn't kept: {ex.Message}");
            return false;
        }
    }

    // Without it the next compile restores again, which is slower, never wrong.
    private static void WriteKey(string path, string key)
    {
        try { File.WriteAllText(path, key); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Runtime.Debug.LogWarning($"[ScriptCompiler] Failed to record what the package cache was made from: {ex.Message}");
        }
    }

    internal static PackageAssets ParseAssetsFile(string assetsPath)
    {
        var result = PackageAssets.Empty;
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
            root.TryGetProperty("libraries", out JsonElement libraries);

            foreach (JsonProperty target in targets.EnumerateObject())
            {
                if (target.Name.Contains('/')) continue; // skip runtime specific (RID) targets

                foreach (JsonProperty pkg in target.Value.EnumerateObject())
                {
                    if (pkg.Value.TryGetProperty("type", out JsonElement type) && type.GetString() != "package") continue;

                    int slash = pkg.Name.IndexOf('/');
                    if (slash < 0) continue;
                    string id = pkg.Name[..slash];
                    string version = pkg.Name[(slash + 1)..];

                    if (pkg.Value.TryGetProperty("compile", out JsonElement compile))
                    {
                        foreach (JsonProperty item in compile.EnumerateObject())
                        {
                            string rel = item.Name;
                            if (rel.EndsWith("_._", StringComparison.Ordinal)) continue; // empty placeholder
                            if (Locate(folders, id, version, rel) is { } abs) result.References.Add(abs);
                        }
                    }

                    // Restore does not list a package's analyzers under its target, only among the library's files,
                    // which is where MSBuild's ResolvePackageAssets finds them too.
                    if (libraries.ValueKind == JsonValueKind.Object
                        && libraries.TryGetProperty(pkg.Name, out JsonElement library)
                        && library.TryGetProperty("files", out JsonElement files))
                    {
                        foreach (string rel in CSharpAnalyzers(files.EnumerateArray().Select(f => f.GetString() ?? "")))
                            if (Locate(folders, id, version, rel) is { } abs) result.Analyzers.Add(abs);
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

    /// <summary>
    /// The analyzer assemblies of one package for C#, by NuGet's layout: <c>analyzers/dotnet/cs/</c> and the
    /// language-neutral <c>analyzers/dotnet/</c>. A package that also ships Roslyn-versioned folders
    /// (<c>analyzers/dotnet/roslyn4.8/cs/</c>) has its newest one the running compiler supports used instead, as the SDK does.
    /// </summary>
    internal static IEnumerable<string> CSharpAnalyzers(IEnumerable<string> packageFiles)
    {
        var plain = new List<string>();
        var versioned = new List<(Version Roslyn, string Path)>();

        foreach (string file in packageFiles)
        {
            if (!file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
            string[] parts = file.Split('/');
            if (parts.Length < 3 || parts[0] != "analyzers" || parts[1] != "dotnet") continue;

            // analyzers/dotnet/[roslynX.Y/][cs/]Name.dll
            int at = 2;
            Version? roslyn = null;
            if (parts[at].StartsWith("roslyn", StringComparison.OrdinalIgnoreCase))
            {
                if (!Version.TryParse(parts[at]["roslyn".Length..], out roslyn)) continue;
                at++;
            }
            if (parts.Length - at == 2 && parts[at] != "cs") continue; // another language's
            if (parts.Length - at > 2 || parts.Length - at < 1) continue;

            if (roslyn is null) plain.Add(file);
            else versioned.Add((roslyn, file));
        }

        if (versioned.Count == 0) return plain;

        Version compiler = typeof(CSharpCompilation).Assembly.GetName().Version ?? new Version(0, 0);
        Version? best = versioned.Select(v => v.Roslyn).Where(v => v <= compiler).OrderDescending().FirstOrDefault();
        return best is null ? plain : versioned.Where(v => v.Roslyn == best).Select(v => v.Path);
    }

    private static string? Locate(List<string> folders, string id, string version, string relative)
    {
        string relNative = relative.Replace('/', Path.DirectorySeparatorChar);
        foreach (string folder in folders)
        {
            string abs = Path.Combine(folder, id.ToLowerInvariant(), version, relNative);
            if (File.Exists(abs)) return abs;
        }
        return null;
    }

    private static Dictionary<string, PackageAssets>? LoadCache(string path)
    {
        try
        {
            Dictionary<string, PackageAssets>? data = JsonSerializer.Deserialize<Dictionary<string, PackageAssets>>(File.ReadAllText(path));
            return data == null ? null : new Dictionary<string, PackageAssets>(data, StringComparer.OrdinalIgnoreCase);
        }
        catch { return null; }
    }

    private static bool SaveCache(string path, Dictionary<string, PackageAssets> data)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(data, s_indented));
            return true;
        }
        catch (Exception ex)
        {
            Runtime.Debug.LogWarning($"[ScriptCompiler] Failed to cache package references: {ex.Message}");
            return false;
        }
    }
}