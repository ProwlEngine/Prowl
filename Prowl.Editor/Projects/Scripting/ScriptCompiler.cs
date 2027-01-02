using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

using Prowl.Editor.Projects.Settings;

namespace Prowl.Editor.Projects.Scripting;

/// <summary>
/// Generates .csproj files for user scripts and compiles them via `dotnet build`.
///
/// User code is split into one assembly per <see cref="AssemblyDefinition"/> (.asmdef), plus two
/// default assemblies for scripts not covered by any asmdef: <c>{Project}.Game</c> (runtime) and
/// <c>{Project}.Editor</c> (editor-only). Managed plugins under <c>Plugins/</c> folders are
/// referenced automatically (or explicitly via an asmdef's precompiled references).
/// </summary>
public static partial class ScriptCompiler
{
    [System.Text.RegularExpressions.GeneratedRegex("<!--.*?-->", System.Text.RegularExpressions.RegexOptions.Singleline)]
    private static partial System.Text.RegularExpressions.Regex XmlComment();

    /// <summary> The result of a script compilation operation, indicating success, build output, errors, and whether a hot-reload is needed. </summary>
    public struct CompileResult
    {
        /// <summary> Whether the compilation succeeded without errors. </summary>
        public bool Success;
        /// <summary> The full build output, including warnings and informational messages. </summary>
        public string Output;
        /// <summary> Error messages from the compilation, if any. </summary>
        public string Errors;
        /// <summary> Whether at least one assembly was rebuilt and requires a hot-reload. </summary>
        public bool RequiresReload;   // true when script assemblies were rebuilt and need a hot-reload
        /// <summary> How many assemblies were taken from builds an earlier editor left on disk. </summary>
        public int CachedAssemblies;
        /// <summary> Every compiler and analyzer error and warning, structured. </summary>
        public List<CompileDiagnostic> Diagnostics;
    }

    /// <summary> One compiler or analyzer message. Line and column are 1 based, file is absolute or empty. </summary>
    public readonly record struct CompileDiagnostic(string Severity, string Id, string File, int Line, int Column, string Message, string Assembly);

    /// <summary>A single user assembly to be generated and compiled.</summary>
    internal sealed class CompilationUnit
    {
        public required string Name;
        public bool IsEditorOnly;   // editor-side: gets editor-only packages/plugins, never shipped in a build
        public bool AllowUnsafe = true;
        public bool NoEngineReferences;
        public AsmDefFile? Source;  // null for the default Game/Editor assemblies
        public readonly List<string> Scripts = [];
        public List<(string Name, string File)> Resources = [];
        public readonly List<string> AssemblyReferences = [];   // other unit names
        public readonly List<string> ManagedPluginPaths = [];   // absolute .dll paths

        public string CsprojPath = "";
        public string OutputDllPath = "";
        public string? Precompiled;   // the bundled dll used instead of compiling, when everything it references is precompiled too
    }

    // ================================================================
    //  Public entry point
    // ================================================================

    /// <summary>Writes the .csproj files and the solution an external IDE opens, without compiling. The solution is rebuilt too.</summary>
    public static void GenerateProjectFiles(Project project)
    {
        // An unreadable manifest is the compile's to report; the IDE gets each package script in both default assemblies.
        var editorOnly = Packages.EditorOnlyPackages.Read(project);
        (List<CompilationUnit>? units, string? error) = BuildPlan(project, editorOnly);
        if (error != null)
        {
            Runtime.Debug.LogError($"[ScriptCompiler] Could not generate project files: {error}");
            return;
        }

        var generated = units.Where(u => u.Source == null || u.Scripts.Count > 0).ToList();
        foreach (CompilationUnit unit in generated)
            GenerateCsproj(project, unit, units, editorOnly);

        try { File.Delete(project.ProjectSolutionPath); }
        catch (IOException) { }
        GenerateSolutionIfMissing(project, generated);
        Runtime.Debug.Log("[ScriptCompiler] Project files generated.");
    }

    /// <summary>Generate .csproj files for all user assemblies and compile them in dependency order.</summary>
    public static CompileResult CompileAll(Project project)
    {
        var editorOnly = Packages.EditorOnlyPackages.Read(project);
        (List<CompilationUnit>? units, string? error) = editorOnly.Unreadable != null ? ([], editorOnly.Unreadable) : BuildPlan(project, editorOnly);
        if (error != null)
            return new CompileResult { Success = false, Errors = error };

        // Generate the default Game/Editor csproj (and any asmdef unit that owns scripts) up front so
        // NuGet packages restore and IDEs resolve references even before the first script exists.
        var generated = units.Where(u => u.Source == null || u.Scripts.Count > 0).ToList();
        foreach (CompilationUnit? unit in generated)
            GenerateCsproj(project, unit, units, editorOnly);

        GenerateSolutionIfMissing(project, generated);

        var compileUnits = units.Where(u => u.Scripts.Count > 0).ToList();
        RoslynScriptBackend.SetEditorUnits(project.RootPath, compileUnits.Where(u => u.Precompiled == null));
        CompileResult result;
        if (compileUnits.Count == 0)
            result = RestorePackagesOnly(project, units);
        else
        {
            Directory.CreateDirectory(project.ScriptAssemblyPath);
            // Debug keeps breakpoints working and matches the code Ember's hot reload is tested against
            result = CompileUnits(project, editorOnly, compileUnits, RoslynScriptBackend.s_editorParseOptions,
                Microsoft.CodeAnalysis.OptimizationLevel.Debug, "", unit => unit.OutputDllPath);
        }

        // A default assembly left without scripts drops its old build, which would otherwise still load beside the rest.
        if (result.Success)
            foreach (CompilationUnit unit in units.Where(u => u.Source == null && u.Scripts.Count == 0))
            {
                try { File.Delete(unit.OutputDllPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Runtime.Debug.LogWarning($"[ScriptCompiler] Could not delete the old {Path.GetFileName(unit.OutputDllPath)}: {ex.Message}");
                }
            }
        return result;
    }

    /// <summary>
    /// Whether the editor assemblies on disk are what <see cref="CompileAll"/> would build now, read from the build
    /// cache without compiling or restoring anything. The units found current stay cached for the next compile.
    /// </summary>
    public static bool IsUpToDate(Project project)
    {
        var editorOnly = Packages.EditorOnlyPackages.Read(project);
        if (editorOnly.Unreadable != null) return false;
        (List<CompilationUnit> units, string? error) = BuildPlan(project, editorOnly);
        if (error != null) return false;
        var compileUnits = units.Where(u => u.Scripts.Count > 0).ToList();
        if (compileUnits.Count == 0) return true;
        if (NuGetReferenceResolver.NeedsRestore(project, compileUnits)) return false;
        return CompileUnits(project, editorOnly, compileUnits, RoslynScriptBackend.s_editorParseOptions,
            Microsoft.CodeAnalysis.OptimizationLevel.Debug, "", unit => unit.OutputDllPath, cacheOnly: true).Success;
    }

    /// <summary>The result of compiling the game assemblies a player ships.</summary>
    public readonly record struct PlayerCompileResult(CompileResult Result, List<BuildAssembly> Assemblies);

    /// <summary>
    /// Compiles the game assemblies a player for <paramref name="targetPlatform"/> ships, with the player's
    /// <paramref name="defines"/> instead of the editor's, into <paramref name="outputDir"/>. A Release
    /// <paramref name="configuration"/> compiles them optimized. The editor's own assemblies are left alone.
    /// </summary>
    public static PlayerCompileResult CompileForPlayer(Project project, Packages.EditorOnlyPackages editorOnly, string targetPlatform,
        IReadOnlyCollection<string> defines, BuildConfiguration configuration, string outputDir)
    {
        Microsoft.CodeAnalysis.OptimizationLevel optimization = configuration switch
        {
            BuildConfiguration.Debug => Microsoft.CodeAnalysis.OptimizationLevel.Debug,
            BuildConfiguration.Release => Microsoft.CodeAnalysis.OptimizationLevel.Release,
            _ => throw new ArgumentOutOfRangeException(nameof(configuration), configuration, "Unknown build configuration."),
        };

        (List<CompilationUnit>? units, string? error) = editorOnly.Unreadable != null ? ([], editorOnly.Unreadable) : BuildPlan(project, editorOnly, defines);
        if (error != null)
            return new(new CompileResult { Success = false, Errors = error }, []);

        var shipped = units
            .Where(u => !u.IsEditorOnly && u.Scripts.Count > 0)
            .Where(u => u.Source == null || u.Source.Definition.IncludedFor(targetPlatform))
            .ToList();
        if (shipped.Count == 0)
            return new(new CompileResult { Success = true, Output = "No scripts to compile." }, []);

        string DllPath(CompilationUnit unit) => Path.Combine(outputDir, $"{unit.Name}.dll");

        Directory.CreateDirectory(outputDir);
        // An unchanged unit only writes its file when it is missing, and a compile for another
        // configuration or define set may have left its own copy here
        foreach (CompilationUnit unit in shipped)
            File.Delete(DllPath(unit));

        CompileResult result = CompileUnits(project, editorOnly, shipped, RoslynScriptBackend.ParseOptions(defines), optimization,
            $"::player:{configuration}:{string.Join(';', defines.Order(StringComparer.Ordinal))}", DllPath);

        List<BuildAssembly> assemblies = result.Success
            ? [.. shipped.Select(u => new BuildAssembly(u.Name, DllPath(u)))]
            : [];
        return new(result, assemblies);
    }

    // Compiles each unit once the units it references are done, so independent ones build in parallel.
    private static CompileResult CompileUnits(Project project, Packages.EditorOnlyPackages editorOnly, List<CompilationUnit> compileUnits,
        Microsoft.CodeAnalysis.CSharp.CSharpParseOptions parseOptions, Microsoft.CodeAnalysis.OptimizationLevel optimization,
        string stateSuffix, Func<CompilationUnit, string> outputPath, bool cacheOnly = false)
    {
        // Resolve NuGet references once (restores only when Directory.Build.props changed).
        Dictionary<string, List<string>> nugetRefs = NuGetReferenceResolver.Resolve(project, compileUnits);

        var output = new StringBuilder();
        var errors = new StringBuilder();
        var diagnostics = new List<CompileDiagnostic>();
        var peerRefs = new ConcurrentDictionary<string, Microsoft.CodeAnalysis.MetadataReference>(StringComparer.OrdinalIgnoreCase);
        var peerPaths = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var warned = new HashSet<string>();
        void Warn(string message)
        {
            if (!warned.Add(message)) return;
            Runtime.Debug.LogWarning($"[ScriptCompiler] {message}");
            output.AppendLine(message);
        }
        var unitsByName = compileUnits.ToDictionary(u => u.Name, StringComparer.OrdinalIgnoreCase);
        var projectAssemblies = new HashSet<string>(unitsByName.Keys, StringComparer.OrdinalIgnoreCase);
        bool player = stateSuffix.StartsWith("::player", StringComparison.Ordinal);

        // Weavers and analyzers load assemblies, so they are set up here before anything runs in parallel.
        var setups = new List<(CompilationUnit Unit, Packages.WeaveSetup Weavers, IReadOnlyList<string> Analyzers)>();
        foreach (CompilationUnit unit in compileUnits)
        {
            var weaverErrors = new List<string>();
            Packages.WeaveSetup weavers = Packages.PackageWeavers.For(project, editorOnly, unit.Name, unit.IsEditorOnly, weaverErrors,
                unit.Source?.Directory ?? project.RootPath, parseOptions.PreprocessorSymbolNames, player, Warn);
            IReadOnlyList<string> analyzers = Packages.PackageAnalyzers.WithBuiltIn(Packages.PackageAnalyzers.For(project, editorOnly, unit.IsEditorOnly, Warn));
            if (weaverErrors.Count > 0)
            {
                foreach (string message in weaverErrors)
                {
                    Runtime.Debug.LogError(message);
                    output.AppendLine(message);
                    errors.AppendLine(message);
                    diagnostics.Add(new CompileDiagnostic("Error", "PROWLWEAVE002", "", 0, 0, message, unit.Name));
                }
                return new CompileResult { Success = false, Output = output.ToString(), Errors = errors.ToString(), Diagnostics = diagnostics };
            }
            setups.Add((unit, weavers, analyzers));
        }

        // Null when a unit it references failed, which already fails the compile.
        var tasks = new Dictionary<string, Task<(RoslynScriptBackend.CompileOutcome Outcome, bool Written)?>>(StringComparer.OrdinalIgnoreCase);
        foreach ((CompilationUnit unit, Packages.WeaveSetup weavers, IReadOnlyList<string> analyzers) in setups)
        {
            var dependencies = unit.AssemblyReferences.Where(tasks.ContainsKey).Select(n => tasks[n]).ToArray();
            tasks[unit.Name] = Task.Run(async () =>
            {
                await Task.WhenAll(dependencies);
                if (dependencies.Any(d => d.Result is not { Outcome.Image: not null }))
                    return ((RoslynScriptBackend.CompileOutcome, bool)?)null;

                string stateKey = $"{project.RootPath}::{unit.Name}{stateSuffix}";
                RoslynScriptBackend.CompileOutcome outcome = unit.Precompiled != null ? UsePrecompiled(unit, outputPath(unit))
                    : RoslynScriptBackend.Compile(stateKey, unit, optimization, peerRefs,
                        nugetRefs.TryGetValue(unit.Name, out List<string>? pkgs) ? pkgs : Array.Empty<string>(), parseOptions,
                        analyzers, weavers.Target.Properties, weavers, [.. ReferencedPeers(unit, unitsByName).Where(peerPaths.ContainsKey).Select(r => peerPaths[r])],
                        stateSuffix.Length == 0 ? outputPath(unit) : null, projectAssemblies, cacheOnly);
                if (outcome.Image == null) return (outcome, false);

                // Written before dependents start, since their weavers read it from disk. Skipped when unchanged, unless missing.
                string dllPath = outputPath(unit);
                bool written = outcome.Recompiled || !File.Exists(dllPath);
                if (cacheOnly && written) return (outcome with { Image = null }, false);
                if (written)
                {
                    if (stateSuffix.Length == 0) RoslynScriptBackend.ForgetCache(dllPath);
                    try { File.WriteAllBytes(dllPath, outcome.Image); }
                    catch
                    {
                        // Or the next compile would take the file still there for this build.
                        RoslynScriptBackend.Forget(stateKey);
                        throw;
                    }
                    if (stateSuffix.Length == 0) RoslynScriptBackend.SaveCache(dllPath, outcome);
                }
                if (outcome.SelfReference != null) peerRefs[unit.Name] = outcome.SelfReference;
                peerPaths[unit.Name] = dllPath;
                return (outcome, written);
            });
        }

        // Every compile finishes before returning, so none writes after the result is read. Reported in dependency order.
        try { Task.WaitAll([.. tasks.Values]); }
        catch (AggregateException) { }
        if (cacheOnly)
            return new CompileResult { Success = tasks.Values.All(t => t.IsCompletedSuccessfully && t.Result is { Outcome.Image: not null }) };

        bool anyRecompiled = false;
        int cached = 0;
        foreach ((CompilationUnit unit, _, _) in setups)
        {
            if (tasks[unit.Name].GetAwaiter().GetResult() is not { } result) continue;
            (RoslynScriptBackend.CompileOutcome outcome, bool written) = result;

            foreach (Microsoft.CodeAnalysis.Diagnostic d in outcome.Diagnostics)
            {
                string line = d.ToString();
                string? hint = MissingReference(d, unit, compileUnits) ?? EditorOnlyAssemblies.Hint(d, unit);
                if (hint != null) line += " " + hint;
                output.AppendLine(line);

                Microsoft.CodeAnalysis.FileLinePositionSpan span = d.Location.GetMappedLineSpan();
                diagnostics.Add(new CompileDiagnostic(
                    d.Severity.ToString(), d.Id, span.IsValid ? span.Path : "",
                    span.IsValid ? span.StartLinePosition.Line + 1 : 0, span.IsValid ? span.StartLinePosition.Character + 1 : 0,
                    (d.GetMessage(System.Globalization.CultureInfo.InvariantCulture) + " " + hint).TrimEnd(), unit.Name));
                if (d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
                {
                    Runtime.Debug.LogError(line);
                    errors.AppendLine(line);
                }
                else
                {
                    Runtime.Debug.LogWarning(line);
                }
            }

            if (outcome.Image == null)
            {
                Runtime.Debug.LogError($"[ScriptCompiler] {unit.Name} compilation failed.");
                return new CompileResult { Success = false, Output = output.ToString(), Errors = errors.ToString(), Diagnostics = diagnostics };
            }

            if (outcome.FromCache) cached++;
            anyRecompiled |= written;
        }

        // Nothing actually rebuilt (a spurious or no-op recompile) means there is nothing to reload.
        return new CompileResult { Success = true, Output = output.ToString(), Errors = errors.ToString(), RequiresReload = anyRecompiled, CachedAssemblies = cached, Diagnostics = diagnostics };
    }

    // Taken as is; only a changed file counts as rebuilt, so an unchanged bundle reloads nothing.
    private static RoslynScriptBackend.CompileOutcome UsePrecompiled(CompilationUnit unit, string dllPath)
    {
        byte[] image = File.ReadAllBytes(unit.Precompiled!);
        bool same = File.Exists(dllPath) && new FileInfo(dllPath).Length == image.Length && File.ReadAllBytes(dllPath).AsSpan().SequenceEqual(image);
        return new RoslynScriptBackend.CompileOutcome
        {
            Image = image, Diagnostics = [], SelfReference = RoslynScriptBackend.FileReference(unit.Precompiled!), Recompiled = !same,
        };
    }

    // Names the assembly a missing type is in, when the assembly definition only lacks a reference to it.
    private static string? MissingReference(Microsoft.CodeAnalysis.Diagnostic d, CompilationUnit unit, List<CompilationUnit> units)
    {
        if (unit.Source == null || d.Id is not ("CS0103" or "CS0234" or "CS0246") || d.Location.SourceTree is not { } tree) return null;
        string name = tree.GetText().ToString(d.Location.SourceSpan).Split('.')[^1].Split('<')[0].Trim();
        if (!Microsoft.CodeAnalysis.CSharp.SyntaxFacts.IsValidIdentifier(name)) return null;

        var declares = new System.Text.RegularExpressions.Regex($@"\b((class|struct|interface|enum|record)\s+|namespace\s+[\w.]*\b){name}\b");
        CompilationUnit? owner = units.FirstOrDefault(u => u != unit && u.Source != null && (unit.IsEditorOnly || !u.IsEditorOnly)
            && !unit.AssemblyReferences.Contains(u.Name, StringComparer.OrdinalIgnoreCase)
            && u.Scripts.Any(s => File.Exists(s) && declares.IsMatch(File.ReadAllText(s))));
        return owner == null ? null : $"'{name}' is in the assembly {owner.Name}. Add it to the references of {Path.GetFileName(unit.Source.FilePath)}.";
    }

    // Every unit a unit references, directly or through others, so a weaver can resolve base types further down.
    private static HashSet<string> ReferencedPeers(CompilationUnit unit, Dictionary<string, CompilationUnit> unitsByName)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>(unit.AssemblyReferences);
        while (pending.TryPop(out string? name))
            if (found.Add(name) && unitsByName.TryGetValue(name, out CompilationUnit? peer))
                foreach (string next in peer.AssemblyReferences) pending.Push(next);
        return found;
    }

    /// <summary>
    /// No scripts to build, so restore the default assemblies instead. This validates configured NuGet
    /// packages (a bad name or version surfaces now instead of only after the first script is written)
    /// and lets IDEs resolve them. Returns success with nothing to reload when there is nothing to do.
    /// </summary>
    private static CompileResult RestorePackagesOnly(Project project, List<CompilationUnit> units)
    {
        if (!ProjectDeclaresPackages(project))
            return new CompileResult { Success = true, Output = "No scripts to compile." };

        var output = new StringBuilder();
        var errors = new StringBuilder();

        foreach (CompilationUnit? unit in units.Where(u => u.Source == null))
        {
            Runtime.Debug.Log($"[ScriptCompiler] Restoring packages for {unit.Name}...");
            (int exitCode, string stdout, string stderr) result = RunDotnetCommand(["restore", unit.CsprojPath], project.RootPath);
            output.AppendLine(result.stdout);
            if (!string.IsNullOrEmpty(result.stderr))
                errors.AppendLine(result.stderr);

            if (result.exitCode != 0)
            {
                Runtime.Debug.LogError($"[ScriptCompiler] Package restore failed for {unit.Name}.");
                LogBuildOutput(result.stdout, result.stderr);
                return new CompileResult { Success = false, Output = output.ToString(), Errors = errors.ToString() };
            }
        }

        Runtime.Debug.Log("[ScriptCompiler] Package restore complete.");
        return new CompileResult { Success = true, Output = output.ToString(), Errors = errors.ToString() };
    }

    /// <summary>
    /// Output DLL paths for every user assembly that has scripts, in dependency order.
    /// Used by the assembly manager to load them all into the editor.
    /// </summary>
    public static List<string> GetEditorAssemblyPaths(Project project)
    {
        // The assemblies already built are loaded even while the manifest can't be read; only a compile needs it.
        // Ones the last compile did not build are left out by the loader, as their files don't exist.
        (List<CompilationUnit>? units, string _) = BuildPlan(project, Packages.EditorOnlyPackages.Read(project));
        return [.. units.Where(u => u.Scripts.Count > 0).Select(u => u.OutputDllPath)];
    }

    /// <summary>A user assembly destined for a player build.</summary>
    public readonly record struct BuildAssembly(string Name, string DllPath);

    /// <summary>The defines editor compiles see. A player build uses its own set, without PROWL_EDITOR.</summary>
    public static string[] EditorDefines => ["PROWL", "PROWL_EDITOR", GetVersionDefine(), ..EditorRegistries.GetSettings<CSharpSettings>().Constants];

    // ================================================================
    //  Build plan
    // ================================================================

    // While the manifest can't be read, a package script may belong to either default assembly, so both list it.
    private static (List<CompilationUnit> units, string? error) BuildPlan(Project project, Packages.EditorOnlyPackages editorOnly, IReadOnlyCollection<string>? defines = null)
    {
        List<AsmDefFile> asmdefs = AssemblyDefinitionDatabase.LoadAll(project);

        // Reject duplicate assembly names early - they would clobber each other's output.
        var dupes = asmdefs.GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList();
        if (dupes.Count > 0)
            return ([], $"Duplicate assembly definition name(s): {string.Join(", ", dupes.Select(d => d.Key))}");

        // Reject asmdef names reserved for the default assemblies - they would clobber the defaults.
        string[] reserved = new[] { $"{project.Name}.Game", $"{project.Name}.Editor" };
        var clashing = asmdefs.Where(a => reserved.Contains(a.Name, StringComparer.OrdinalIgnoreCase))
            .Select(a => a.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (clashing.Count > 0)
            return ([], $"Assembly definition name(s) reserved for the default assemblies: {string.Join(", ", clashing)}");

        HashSet<string> installed = InstalledPackages(project);
        var activeDefines = new HashSet<string>(defines ?? EditorDefines, StringComparer.OrdinalIgnoreCase);
        activeDefines.UnionWith(installed.Select(Packages.PackageInfo.DefineOf));

        var units = new List<CompilationUnit>();
        var byName = new Dictionary<string, CompilationUnit>(StringComparer.OrdinalIgnoreCase);

        // Default assemblies (scripts not owned by any asmdef).
        var defaultGame = new CompilationUnit { Name = $"{project.Name}.Game", IsEditorOnly = false };
        var defaultEditor = new CompilationUnit { Name = $"{project.Name}.Editor", IsEditorOnly = true };
        units.Add(defaultGame);
        units.Add(defaultEditor);

        // Asmdef-defined assemblies (only those whose define constraints and required packages are satisfied).
        var asmdefUnits = new List<(AsmDefFile file, CompilationUnit unit)>();
        foreach (AsmDefFile file in asmdefs)
        {
            if (!file.Definition.ConstraintsMet(activeDefines) || !file.Definition.RequiresMet(installed))
                continue;

            var unit = new CompilationUnit
            {
                Name = file.Name,
                IsEditorOnly = file.Definition.IsEditorOnly || InEditorOnlyPackage(project, file.FilePath, editorOnly),
                AllowUnsafe = file.Definition.AllowUnsafeCode,
                NoEngineReferences = file.Definition.NoEngineReferences,
                Source = file,
                Resources = Project.IsInside(file.FilePath, project.PackagesPath) ? AssemblyDefinitionDatabase.EmbeddedResources(file) : [],
            };
            units.Add(unit);
            asmdefUnits.Add((file, unit));
        }

        foreach (CompilationUnit unit in units)
            byName[unit.Name] = unit;

        // Classify scripts into their owning assembly.
        {
            foreach (string script in EnumerateScripts(project))
            {
                AsmDefFile? owner = AssemblyDefinitionDatabase.FindOwner(script, asmdefs);
                if (owner != null)
                {
                    // Owned by an asmdef. If that asmdef was excluded by define constraints it has no
                    // unit, so the script is simply not compiled (it must NOT leak into the defaults).
                    if (byName.TryGetValue(owner.Name, out CompilationUnit? ownerUnit))
                        ownerUnit.Scripts.Add(script);
                }
                else if (IsEditorPath(project, script) || InEditorOnlyPackage(project, script, editorOnly))
                {
                    defaultEditor.Scripts.Add(script);
                }
                else
                {
                    defaultGame.Scripts.Add(script);
                    if (editorOnly.Unreadable != null && Project.IsInside(script, project.PackagesPath))
                        defaultEditor.Scripts.Add(script);
                }
            }
        }

        // Resolve plugin and assembly references.
        List<PluginInfo> plugins = PluginScanner.ScanAll(project, editorOnly);
        // The editor loads a plugin by its name alone, so scripts compile against the one of each name it loads.
        (List<PluginInfo> managed, string? duplicateError, List<string> duplicateWarnings) = PluginScanner.ChooseManaged(plugins);
        if (duplicateError != null)
            return ([], duplicateError);
        foreach (string warning in duplicateWarnings)
            Runtime.Debug.LogWarning($"[ScriptCompiler] {warning}");
        var autoManaged = managed.Where(p => p.AutoReferenced).ToList();

        // A plugin of an assembly's name would be referenced in its place, without a word.
        foreach ((AsmDefFile file, CompilationUnit _) in asmdefUnits)
            if (managed.FirstOrDefault(p => p.Identity.Equals(file.Name, StringComparison.OrdinalIgnoreCase)) is { } same)
                return ([], $"The assembly definition {file.Name} has the same name as the plugin {same.AbsolutePath}. Rename one of them.");

        // Set of unit names that actually produce a DLL (have scripts) - only these are referenceable.
        var producing = new HashSet<string>(units.Where(u => u.Scripts.Count > 0).Select(u => u.Name), StringComparer.OrdinalIgnoreCase);

        foreach (CompilationUnit unit in units)
        {
            // Managed plugin references.
            IEnumerable<PluginInfo> pluginRefs;
            if (unit.Source is { Definition.OverrideReferences: true } src)
            {
                pluginRefs = src.Definition.PrecompiledReferences
                    .Select(name => plugins.FirstOrDefault(p => p.IsManaged && p.FileName.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    .Select(named => named == null ? null : managed.FirstOrDefault(p => p.Identity.Equals(named.Identity, StringComparison.OrdinalIgnoreCase)))
                    .Where(p => p != null)!;
                // Named by hand, it gets the check auto references get: a player never ships an editor-only plugin.
                if (!unit.IsEditorOnly && pluginRefs.FirstOrDefault(p => p.EditorOnly) is { } editorPlugin)
                    return ([], $"{unit.Name} references {editorPlugin.FileName}, which is editor-only and never ships in a player. Move the reference to an editor-only assembly.");
            }
            else
            {
                // Game assemblies may only reference non-editor-only plugins (build separation);
                // editor-only assemblies can reference everything.
                pluginRefs = autoManaged.Where(p => unit.IsEditorOnly || !p.EditorOnly);
            }
            foreach (PluginInfo p in pluginRefs)
                unit.ManagedPluginPaths.Add(p!.AbsolutePath);

            // Assembly references.
            if (unit.Source != null)
            {
                foreach (string refName in unit.Source.Definition.References)
                {
                    if (refName.Equals(unit.Name, StringComparison.OrdinalIgnoreCase))
                        continue; // ignore self-reference
                    if (!unit.IsEditorOnly && byName.TryGetValue(refName, out CompilationUnit? referenced) && referenced.IsEditorOnly)
                        return ([], $"{unit.Name} references {referenced.Name}, which is editor-only and never ships in a player. Move the reference to an editor-only assembly, or make {referenced.Name} a runtime assembly.");
                    if (producing.Contains(refName))
                        unit.AssemblyReferences.Add(refName);
                    else if (byName.ContainsKey(refName))
                    { /* referenced asmdef has no scripts -> nothing to link */ }
                    else
                        Runtime.Debug.LogWarning($"[ScriptCompiler] {unit.Name} references unknown assembly '{refName}'.");
                }
            }
        }

        // Default assemblies auto-reference auto-referenced asmdef assemblies, so loose scripts can
        // use asmdef code without an explicit reference.
        foreach ((AsmDefFile? file, CompilationUnit? unit) in asmdefUnits)
        {
            if (unit.Scripts.Count == 0 || !file.Definition.AutoReferenced) continue;

            // The default Game ships to every player platform, so it may only auto-reference an asmdef
            // that also ships everywhere - otherwise a build for an excluded platform would carry a
            // dangling reference. The default Editor never ships, so it can reference anything.
            bool shipsEverywhere = BuildPlatforms.Players.All(p => file.Definition.IncludedFor(p));
            if (!unit.IsEditorOnly && shipsEverywhere)
                defaultGame.AssemblyReferences.Add(unit.Name);
            defaultEditor.AssemblyReferences.Add(unit.Name);
        }
        if (defaultGame.Scripts.Count > 0)
            defaultEditor.AssemblyReferences.Add(defaultGame.Name);

        // Fill in generated file paths.
        foreach (CompilationUnit unit in units)
        {
            unit.CsprojPath = Path.Combine(project.RootPath, $"{unit.Name}.csproj");
            unit.OutputDllPath = Path.Combine(project.ScriptAssemblyPath, $"{unit.Name}.dll");
        }

        // Order by dependency (referenced assemblies build first).
        (List<CompilationUnit>? ordered, string? cycle) = TopologicalSort(units, byName);
        if (cycle != null)
            return ([], $"Cyclic assembly references detected: {cycle}");

        // A package from the editor's bundle carries its dlls. One built against a package since compiled from source compiles too.
        foreach (CompilationUnit unit in ordered)
            if (unit.Source != null && Project.IsInside(unit.Source.FilePath, project.PackagesPath)
                && Path.Combine(unit.Source.Directory, unit.Name + ".dll") is var dll && File.Exists(dll)
                && unit.AssemblyReferences.All(r => byName[r].Precompiled != null))
                unit.Precompiled = dll;

        return (ordered, null);
    }

    private static (List<CompilationUnit> ordered, string? cycle) TopologicalSort(
        List<CompilationUnit> units, Dictionary<string, CompilationUnit> byName)
    {
        var ordered = new List<CompilationUnit>();
        var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // 0=unseen,1=visiting,2=done
        string? cycle = null;

        void Visit(CompilationUnit u, List<string> stack)
        {
            if (cycle != null) return;
            state.TryGetValue(u.Name, out int s);
            if (s == 2) return;
            if (s == 1)
            {
                cycle = string.Join(" -> ", stack.SkipWhile(n => !n.Equals(u.Name, StringComparison.OrdinalIgnoreCase)).Append(u.Name));
                return;
            }

            state[u.Name] = 1;
            stack.Add(u.Name);
            foreach (string dep in u.AssemblyReferences)
                if (byName.TryGetValue(dep, out CompilationUnit? depUnit))
                    Visit(depUnit, stack);
            stack.RemoveAt(stack.Count - 1);
            state[u.Name] = 2;
            ordered.Add(u);
        }

        foreach (CompilationUnit u in units)
            Visit(u, []);

        return (cycle == null ? ordered : [], cycle);
    }

    // ================================================================
    //  csproj generation
    // ================================================================

    private static void GenerateCsproj(Project project, CompilationUnit unit, List<CompilationUnit> allUnits, Packages.EditorOnlyPackages editorOnly)
    {
        string engineDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
        string outputDir = Path.GetRelativePath(project.RootPath, project.ScriptAssemblyPath);

        // Only the user's own output assemblies must be excluded from the engine-reference sweep -
        // match them by exact name, never by a name prefix (a project named "Prowl" must still get
        // Prowl.Echo etc.).
        var unitNames = new HashSet<string>(allUnits.Select(u => u.Name), StringComparer.OrdinalIgnoreCase);
        var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var sb = new StringBuilder();
        sb.AppendLine("<Project Sdk=\"Microsoft.NET.Sdk\">");
        sb.AppendLine("  <PropertyGroup>");
        sb.AppendLine("    <TargetFramework>net11.0</TargetFramework>");
        // EnableDefaultItems=false stops MSBuild from auto-globbing DLLs sitting next to the
        // project; every reference is added explicitly below.
        sb.AppendLine("    <EnableDefaultItems>false</EnableDefaultItems>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    <AllowUnsafeBlocks>{(unit.AllowUnsafe ? "true" : "false")}</AllowUnsafeBlocks>");
        sb.AppendLine("    <Nullable>annotations</Nullable>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    <OutputPath>{Xml(outputDir)}</OutputPath>");
        sb.AppendLine("    <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>");
        sb.AppendLine("    <AppendRuntimeIdentifierToOutputPath>false</AppendRuntimeIdentifierToOutputPath>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    <AssemblyName>{Xml(unit.Name)}</AssemblyName>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    <DefineConstants>{string.Join(';', EditorDefines)}</DefineConstants>");
        sb.AppendLine("  </PropertyGroup>");

        sb.AppendLine("  <PropertyGroup>");
        foreach (var(key, value) in EditorRegistries.GetSettings<CSharpSettings>().Properties)
            sb.AppendLine(CultureInfo.InvariantCulture, $"    <{key}>{value}</{key}>");
        sb.AppendLine("  </PropertyGroup>");

        sb.AppendLine("  <ItemGroup>");

        // Engine references (Private=true forces use of the HintPath instead of local probing).
        if (!unit.NoEngineReferences)
        {
            AppendReference(sb, emitted, "Prowl.Runtime", Path.Combine(engineDir, "Prowl.Runtime.dll"), copyLocal: true);
            if (unit.IsEditorOnly)
                AppendReference(sb, emitted, "Prowl.Editor", Path.Combine(engineDir, "Prowl.Editor.dll"), copyLocal: true);

            foreach (string dll in Directory.EnumerateFiles(engineDir, "*.dll"))
            {
                string name = Path.GetFileNameWithoutExtension(dll);
                if (name == "Prowl.Runtime" || name == "Prowl.Editor" || unitNames.Contains(name)) continue;
                if (name == "Prowl.Ember.Analyzers" || name == "Prowl.Analyzers") continue; // added below as <Analyzer>, not plain references

                // A self-contained Prowl publish drops the whole .NET runtime next to the app. Never
                // reference the shared-framework assemblies (esp. System.Private.CoreLib): they are the
                // *implementation* copies, and referencing them on top of the SDK's reference assemblies
                // gives the compiler two definitions of System.Object/String/etc. (CS0433 -> CS0518).
                // Skip the native runtime libs too (coreclr/clrjit/hostfxr/... -> MSB3246 "bad image").
                if (IsFrameworkAssembly(name)) continue;
                if (!unit.IsEditorOnly && EditorOnlyAssemblies.Contains(name)) continue;
                if (!IsManagedAssembly(dll)) continue;

                AppendReference(sb, emitted, name, dll, copyLocal: true);
            }

            // Run the Prowl script-safety analyzers over user scripts so the warnings show in the IDE too,
            // matching the editor's own in-process compile.
            foreach (string analyzer in new[] { "Prowl.Ember.Analyzers.dll", "Prowl.Analyzers.dll" })
            {
                string analyzerDll = Path.Combine(engineDir, analyzer);
                if (File.Exists(analyzerDll))
                    sb.AppendLine(CultureInfo.InvariantCulture, $"    <Analyzer Include=\"{Xml(analyzerDll)}\" />");
            }
        }

        foreach (string analyzer in Packages.PackageAnalyzers.For(project, editorOnly, unit.IsEditorOnly))
            sb.AppendLine(CultureInfo.InvariantCulture, $"    <Analyzer Include=\"{Xml(analyzer)}\" />");

        // Managed plugin references.
        foreach (string pluginPath in unit.ManagedPluginPaths)
            AppendReference(sb, emitted, SameAssembly.NameOf(pluginPath), pluginPath, copyLocal: true);

        // Other user assemblies (built earlier; share OutputPath so they must not be copied over).
        foreach (string refName in unit.AssemblyReferences)
        {
            string dll = Path.Combine(project.ScriptAssemblyPath, $"{refName}.dll");
            AppendReference(sb, emitted, refName, dll, copyLocal: false);
        }

        sb.AppendLine("  </ItemGroup>");

        // NuGet packages, project references, and any other user MSBuild come from the project's
        // Directory.Build.props, which MSBuild auto-imports into every generated csproj (this one lives
        // at the project root; the player build lives under Temp/ which is also inside the root).

        // Compile items.
        sb.AppendLine("  <ItemGroup>");
        foreach (string script in unit.Scripts)
            sb.AppendLine(CultureInfo.InvariantCulture, $"    <Compile Include=\"{Xml(Path.GetRelativePath(project.RootPath, script))}\" />");
        foreach ((string name, string file) in unit.Resources)
            sb.AppendLine(CultureInfo.InvariantCulture, $"    <EmbeddedResource Include=\"{Xml(Path.GetRelativePath(project.RootPath, file))}\" LogicalName=\"{Xml(name)}\" WithCulture=\"false\" Type=\"Non-Resx\" />");
        sb.AppendLine("  </ItemGroup>");

        sb.AppendLine("</Project>");

        // Left alone when unchanged, so an open IDE doesn't reload the project on every compile.
        string csproj = sb.ToString();
        if (!File.Exists(unit.CsprojPath) || File.ReadAllText(unit.CsprojPath) != csproj)
            File.WriteAllText(unit.CsprojPath, csproj);
    }

    /// <summary>
    /// Writes a .slnx listing the generated csproj files, so an IDE has a single solution to open.
    /// Only created when absent: the file is a user-editable entry point (they may add their own
    /// projects to it) as needed.
    /// </summary>
    private static void GenerateSolutionIfMissing(Project project, List<CompilationUnit> generatedUnits)
    {
        if (File.Exists(project.ProjectSolutionPath) || generatedUnits.Count == 0)
            return;

        var sb = new StringBuilder();
        sb.AppendLine("<Solution>");
        foreach (CompilationUnit? unit in generatedUnits.OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase))
            sb.AppendLine(CultureInfo.InvariantCulture, $"  <Project Path=\"{Xml(Path.GetRelativePath(project.RootPath, unit.CsprojPath))}\" />");
        sb.AppendLine("</Solution>");

        try
        {
            File.WriteAllText(project.ProjectSolutionPath, sb.ToString());
        }
        catch (Exception ex)
        {
            // A missing solution file never blocks compilation.
            Runtime.Debug.LogWarning($"[ScriptCompiler] Failed to write solution file: {ex.Message}");
        }
    }

    /// <summary>Appends a Reference item, skipping duplicates (by Include name) and XML-escaping values.</summary>
    private static void AppendReference(StringBuilder sb, HashSet<string> emitted, string include, string hintPath, bool copyLocal)
    {
        if (!emitted.Add(include)) return; // a later reference with the same name (e.g. plugin vs engine DLL) is dropped
        sb.AppendLine(CultureInfo.InvariantCulture, $"    <Reference Include=\"{Xml(include)}\">");
        sb.AppendLine(CultureInfo.InvariantCulture, $"      <HintPath>{Xml(hintPath)}</HintPath>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"      <Private>{(copyLocal ? "true" : "false")}</Private>");
        sb.AppendLine("    </Reference>");
    }

    /// <summary>
    /// True for .NET shared-framework / runtime assemblies. The SDK's targeting pack already supplies
    /// reference assemblies for all of these, so a generated csproj must never reference the runtime's
    /// own implementation copies (which sit in the engine folder only on a self-contained publish).
    /// </summary>
    internal static bool IsFrameworkAssembly(string name)
    {
        if (name.StartsWith("System.", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.StartsWith("Microsoft.VisualBasic", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.StartsWith("Microsoft.Win32.", StringComparison.OrdinalIgnoreCase)) return true;
        return name.ToLowerInvariant() switch
        {
            "system" or "mscorlib" or "netstandard" or "windowsbase" or "microsoft.csharp" or "microsoft.diasymreader.native" => true,
            _ => false,
        };
    }

    /// <summary>True if the file is a managed .NET assembly. Native libraries (coreclr.dll, clrjit.dll,
    /// hostfxr.dll, msquic.dll, …) shipped by a self-contained publish are not compile references and
    /// otherwise produce MSB3246 "bad image" warnings.</summary>
    private static bool IsManagedAssembly(string path) => s_managedEngineDlls.GetOrAdd(path, static p =>
    {
        try { System.Reflection.AssemblyName.GetAssemblyName(p); return true; }
        catch (BadImageFormatException) { return false; } // native library
        catch { return false; }
    });

    // Only asked about the engine's own folder, whose files keep their kind while the editor runs.
    private static readonly ConcurrentDictionary<string, bool> s_managedEngineDlls = new(StringComparer.Ordinal);

    /// <summary>XML-escapes a value for safe interpolation into a generated .csproj.</summary>
    private static string Xml(string value) => System.Security.SecurityElement.Escape(value) ?? value;

    // ================================================================
    //  Helpers (kept stable for callers outside this class)
    // ================================================================

    /// <summary>Every .cs file under Assets and under the packages, hidden folders left out.</summary>
    internal static IEnumerable<string> EnumerateScripts(Project project)
        => project.EnumerateContent("*.cs");

    private static bool InEditorOnlyPackage(Project project, string absolutePath, Packages.EditorOnlyPackages editorOnly)
        => Project.PackageNameOf(project.GetAssetPath(absolutePath) ?? "") is { } name && editorOnly.Contains(name);

    private static bool IsEditorPath(Project project, string absolutePath)
    {
        string root = Project.IsInside(absolutePath, project.PackagesPath) ? project.PackagesPath : project.AssetsPath;
        string relative = Path.GetRelativePath(root, absolutePath);
        return relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(s => s.Equals("Editor", StringComparison.OrdinalIgnoreCase));
    }

    // For asmdef requires and defineConstraints, so an assembly can build on a package that may not be installed.
    private static HashSet<string> InstalledPackages(Project project)
        => Directory.Exists(project.PackagesPath)
            ? Directory.EnumerateDirectories(project.PackagesPath)
                .Where(folder => File.Exists(Path.Combine(folder, "package.json")))
                .Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase)!
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    internal static string GetVersionDefine()
    {
        string version = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.1";
        int plus = version.IndexOf('+');
        if (plus >= 0) version = version[..plus];
        return "PROWL_" + version.Replace('.', '_').Replace('-', '_').ToUpperInvariant();
    }

    /// <summary>
    /// True if the project's Directory.Build.props declares at least one NuGet PackageReference.
    /// Comments are stripped first so the commented examples in the generated template do not count.
    /// </summary>
    internal static bool ProjectDeclaresPackages(Project project)
    {
        string props = Path.Combine(project.RootPath, "Directory.Build.props");
        if (!File.Exists(props)) return false;

        string text;
        try { text = File.ReadAllText(props); }
        catch { return false; }

        text = XmlComment().Replace(text, "");
        return text.Contains("<PackageReference", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Runs the dotnet CLI with the given arguments (quoted automatically) and captures its exit code and output, killing it after a timeout.</summary>
    internal static (int exitCode, string stdout, string stderr) RunDotnetCommand(IReadOnlyList<string> args, string workingDir)
        => RunCommand("dotnet", args, workingDir);

    /// <summary>Runs a program with the given arguments and captures its exit code and output, killing it after a timeout.</summary>
    internal static (int exitCode, string stdout, string stderr) RunCommand(string file, IReadOnlyList<string> args, string workingDir)
    {
        string command = args.Count > 0 ? $"{file} {args[0]}" : file;
        var psi = new ProcessStartInfo(file, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDir,
        };
        // A tool built for an older runtime (a weaver) should still start on the one installed.
        psi.Environment.TryAdd("DOTNET_ROLL_FORWARD", "Major");

        try
        {
            using var process = System.Diagnostics.Process.Start(psi);
            if (process == null) return (-1, "", $"Failed to start {command}.");

            // Read both streams concurrently so neither pipe fills up and deadlocks the child. Reading
            // asynchronously (rather than with ReadAllText) keeps whatever was written before a timeout,
            // and the tree kill (which RunAndCaptureText can't do) also ends MSBuild's child processes.
            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync();

            // 120s timeout: multiple assemblies may need restoring or building.
            string? failure = null;
            if (!process.WaitForExit(TimeSpan.FromSeconds(120)))
                failure = $"{command} timed out after 120 seconds.";
            else if (!Task.WaitAll([stdoutTask, stderrTask], TimeSpan.FromSeconds(30)))
                failure = $"{command} exited but its output streams did not close.";

            if (failure == null)
                return (process.ExitCode, stdoutTask.Result, stderrTask.Result);

            // Killing the tree closes the pipes, which lets the reads finish with the partial output.
            try { process.Kill(entireProcessTree: true); } catch { }
            Task.WaitAll([stdoutTask, stderrTask], TimeSpan.FromSeconds(5));
            string stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : "";
            string stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : "";
            if (stderr.Length > 0 && !stderr.EndsWith('\n'))
                stderr += Environment.NewLine;
            return (-1, stdout, stderr + failure);
        }
        catch (Exception ex)
        {
            return (-1, "", $"Failed to run {command}: {ex.Message}. Is the .NET SDK installed?");
        }
    }

    internal static void LogBuildOutput(string stdout, string stderr)
    {
        foreach (string line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = line.Trim();
            if (trimmed.Contains(": error "))
                Runtime.Debug.LogError(trimmed);
            else if (trimmed.Contains(": warning "))
                Runtime.Debug.LogWarning(trimmed);
            else if (!string.IsNullOrWhiteSpace(trimmed))
                Runtime.Debug.Log(trimmed);
        }

        if (!string.IsNullOrEmpty(stderr))
            Runtime.Debug.LogError(stderr);
    }
}
