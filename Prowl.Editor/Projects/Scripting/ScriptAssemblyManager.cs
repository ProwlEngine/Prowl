using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Editor.Core;
using Prowl.Editor.Core.Tasks;
using Prowl.Editor.Theming;
using Prowl.Rosetta;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

namespace Prowl.Editor.Projects.Scripting;

/// <summary>
/// Manages script assembly compilation, loading, and hot-reload. Recompiles migrate the live graph onto the
/// new types in place via <see cref="SceneHotReload"/>, which is the only reload path: there is no unload and
/// no restart, so there is no second path to keep in step with this one. A failed migration is logged and
/// toasted, and the previous code stays running until the next successful reload.
/// </summary>
public static class ScriptAssemblyManager
{
    private static bool s_recompileRequested;
    private static DateTime s_lastScriptChange;
    private static bool s_isCompiling;
    private static bool s_startupCompilePending;
    private static bool s_startupRequestedWhileCompiling;
    private static readonly Lock s_pendingLock = new();
    private static ScriptCompiler.CompileResult? s_pendingResult; // published cross-thread under _pendingLock
    private static DateTime s_compileStartedUtc; // when the in-flight compile began, for the summary timing
    private static CompileTask? s_compileTask; // shows the in-flight compile in the status bar
    private static TimeSpan s_debounceDelay = TimeSpan.FromSeconds(1);

    private static AssemblyLoadContext? s_scriptContext;

    // The stale build left unloaded at startup for the startup compile to replace, loaded instead if that compile fails.
    private static List<(string Path, byte[] Bytes)>? s_deferred;
    private static readonly List<Assembly> s_scriptAssemblies = [];

    // Guards s_scriptAssemblies. Type lookups read it from any thread (Echo deserializing on a worker, for one)
    // while a reload rewrites it on the main thread, so readers take a snapshot under this lock.
    private static readonly Lock s_scriptAssembliesLock = new();

    // Raw IL bytes of each loaded user assembly, kept so hot reload can read a swapped assembly's IL with
    // Cecil (for lambda/closure migration). Keyed weakly so an unloaded assembly's bytes can be collected.
    [Prowl.Ember.ReloadIgnore]
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Assembly, byte[]> s_assemblyBytes = [];

    /// <summary>The raw IL bytes an assembly was loaded from, or null if it wasn't loaded through here.</summary>
    internal static byte[]? GetAssemblyBytes(Assembly asm) => s_assemblyBytes.TryGetValue(asm, out byte[]? bytes) ? bytes : null;

    // Plugin resolution state, refreshed each time assemblies are (re)loaded.
    private static readonly Dictionary<string, string> s_managedPlugins = [with(StringComparer.OrdinalIgnoreCase)];
    private static readonly List<PluginInfo> s_nativePlugins = [];
    private static DllImportResolver? s_nativeResolver;
    private static string s_pluginLoadDir = "";

    // Managed plugins load once into their own context, which every script build resolves from, so a script
    // reload keeps their types. A plugin changed on disk starts a new context, since one holds one build per name.
    [Prowl.Ember.ReloadIgnore]
    private static AssemblyLoadContext? s_pluginContext;
    [Prowl.Ember.ReloadIgnore]
    private static readonly Dictionary<string, LoadedPlugin> s_loadedPlugins = [with(StringComparer.OrdinalIgnoreCase)];
    private static readonly Lock s_pluginLock = new();

    // The context a changed plugin replaced, kept until a reload has migrated the live graph off it.
    [Prowl.Ember.ReloadIgnore]
    private static AssemblyLoadContext? s_retiredPluginContext;
    [Prowl.Ember.ReloadIgnore]
    private static Assembly[] s_retiredPlugins = [];

    private readonly record struct LoadedPlugin(string Path, DateTime Stamp, Assembly Assembly);

    static ScriptAssemblyManager()
    {
        RuntimeUtils.AssemblySource = LiveAssemblies;

        // Echo resolves a persisted $type by scanning the domain, which finds the superseded build first. Its
        // override hook is consulted after the predefined and structural cases, so this only redirects the scan.
        Prowl.Echo.TypeNameRegistry.TypeResolver = RuntimeUtils.FindType;

        // Echo falls back to its own scans when the resolver misses, for loose and former names. Without this they
        // would search the superseded builds too, and bind a renamed type's old name to the outgoing class.
        Prowl.Echo.TypeNameRegistry.AssemblySource = LiveAssemblies;
    }

    /// <summary> Whether this is one of the project's live script assemblies. </summary>
    public static bool IsScriptAssembly(Assembly assembly)
    {
        lock (s_scriptAssembliesLock)
        {
            return s_scriptAssemblies.Contains(assembly);
        }
    }

    /// <summary>A copy of the live script assemblies, safe to enumerate while a reload replaces them.</summary>
    private static Assembly[] ScriptAssemblySnapshot()
    {
        lock (s_scriptAssembliesLock)
        {
            return [.. s_scriptAssemblies];
        }
    }

    /// <summary>
    /// Every loaded assembly worth reflecting over, the live script build first and superseded builds left out.
    /// A hot reload leaves the outgoing assembly loaded under the same simple name, so without this a lookup by
    /// name lands on the previous types and an enumeration reports every user type twice.
    /// </summary>
    public static IEnumerable<Assembly> LiveAssemblies()
    {
        var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Assembly[] scripts = ScriptAssemblySnapshot();

        foreach (Assembly asm in scripts)
        {
            live.Add(asm.GetName().Name ?? string.Empty);
            yield return asm;
        }

        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (Array.IndexOf(scripts, asm) >= 0) continue;

            // Sharing a name with a live script assembly without being one means it is a previous build.
            if (live.Contains(asm.GetName().Name ?? string.Empty)) continue;

            // An assembly of a removed package, or a plugin build a change replaced, has no live namesake, but its old context may still be pinned.
            if (!asm.IsDynamic && AssemblyLoadContext.GetLoadContext(asm) is { } context
                && ((context.Name == "ProwlScripts" && context != s_scriptContext) || (context.Name == "ProwlPlugins" && context != s_pluginContext)))
                continue;

            yield return asm;
        }
    }

    /// <summary> How a finished compile went. Reloaded is true when new code is now running. </summary>
    public sealed record CompileReport(bool Success, bool Reloaded, int DurationMs, IReadOnlyList<ScriptCompiler.CompileDiagnostic> Diagnostics, DateTime FinishedUtc);

    /// <summary> The most recent finished compile, or null if none has finished since the editor started. </summary>
    public static CompileReport? LastCompile { get; private set; }

    /// <summary> Raised on the main thread when a compile has been fully handled, after any hot reload. </summary>
    public static event Action<CompileReport>? CompileFinished;

    /// <summary> Whether a compile is running or has been asked for and not started yet. </summary>
    public static bool IsCompiling => s_isCompiling || s_recompileRequested;

    private static void Finish(bool success, bool reloaded, int durationMs, List<ScriptCompiler.CompileDiagnostic>? diagnostics)
    {
        var report = new CompileReport(success, reloaded, durationMs, diagnostics ?? [], DateTime.UtcNow);
        LastCompile = report;
        s_compileTask?.Finish();
        s_compileTask = null;
        try { CompileFinished?.Invoke(report); }
        catch (Exception ex) { Debug.LogException($"[ScriptAssemblyManager] A CompileFinished handler threw", ex); }
    }

    private const string CompileErrorsNotice = "scripts.errors";

    /// <summary>Tells the user that scripts don't compile, for as long as that is so.</summary>
    /// <param name="compiled">Whether the latest compile succeeded.</param>
    /// <param name="diagnostics">What the latest compile reported.</param>
    internal static void UpdateErrorNotice(bool compiled, IReadOnlyList<ScriptCompiler.CompileDiagnostic>? diagnostics)
    {
        if (compiled)
        {
            EditorNotices.Clear(CompileErrorsNotice);
            return;
        }

        // None are listed when the compile itself broke, which still counts as a failure.
        int errors = diagnostics?.Count(d => d.Severity == "Error") ?? 0;
        string text = errors > 0 ? Loc.GetPlural("editor.script_errors", errors) : Loc.Get("editor.scripts_failed");
        EditorNotices.Set(CompileErrorsNotice, new EditorNotice(NoticeSeverity.Error, text, Loc.Get("editor.script_errors_tip"),
            static () => EditorApplication.Instance?.OpenPanel<GUI.Panels.ConsolePanel>()));
    }

    /// <summary>A compile as the status bar shows it, from when it starts until its code is loaded or it fails.</summary>
    private sealed class CompileTask : IBackgroundTask
    {
        private volatile bool _done;

        public string Title { get; } = Loc.Get("editor.task_compiling");
        public string Status => "";
        public float Progress => -1f;
        public string Icon => EditorIcons.Code;
        public bool IsRunning => !_done;
        public bool IsDone => _done;

        /// <summary>Marks the compile as over, however it went.</summary>
        public void Finish() => _done = true;
    }

    /// <summary>Pending-recompile flag, so tests can assert that a change asked for one.</summary>
    internal static bool RecompilePending { get => s_recompileRequested; set => s_recompileRequested = value; }

    /// <summary>Signal that scripts have changed and need recompilation.</summary>
    /// <param name="isStartup"> When true, this skips the debounce (nothing is still being typed at
    /// startup) and runs whether or not the window has focus, since the first scene load is blocked
    /// behind it and alt-tabbing away must not strand the editor with no scene.</param>
    public static void RequestRecompile(bool isStartup = false)
    {
        s_recompileRequested = true;
        if (isStartup)
        {
            s_startupCompilePending = true;
            EditorNotices.Clear(CompileErrorsNotice); // it may be about the project that was open before
            s_startupRequestedWhileCompiling = s_isCompiling;
        }
        s_lastScriptChange = DateTime.UtcNow;
    }

    /// <summary>
    /// The compile a freshly-opened project waits on before its scene may load. True from
    /// <see cref="RequestStartupCompile"/> until that compile has been decided, whichever way it went.
    /// </summary>
    public static bool AwaitingStartupCompile => s_startupCompilePending;

    /// <summary>Release whatever is waiting on the startup compile. Idempotent.</summary>
    private static void SettleStartupCompile() => s_startupCompilePending = false;

    /// <summary>Call once per frame. Triggers compilation after debounce period.</summary>
    public static void Update()
    {
        if (ConsumeFinishedCompile()) return;

        if (!s_recompileRequested || s_isCompiling) return;
        if (Project.Current == null) { SettleStartupCompile(); return; }

        // Only compile when the editor window is focused (don't spam while user is editing externally).
        // A startup compile is exempt: the first scene load is waiting on it, so leaving the window
        // would otherwise leave the editor sitting on an empty scene until focus came back. So is a
        // compile while the CLI is driving the editor, since nobody is at the window to focus it.
        if (!s_startupCompilePending && !Window.IsFocused && !CliServer.IsActive) return;

        // Wait for debounce (nothing is mid-edit at startup, so that compile skips it)
        if (!s_startupCompilePending && DateTime.UtcNow - s_lastScriptChange < s_debounceDelay) return;

        // While the game plays, changed scripts follow the Play Mode preference. Hot reload just carries on.
        if (Application.IsPlaying && !s_startupCompilePending)
        {
            switch (Preferences.Get<GUI.Panels.PlayModePreferences>().ScriptChanges)
            {
                case GUI.Panels.ScriptChangesDuringPlay.WaitUntilStopped:
                    return;
                case GUI.Panels.ScriptChangesDuringPlay.StopPlaying:
                    EditorApplication.RequestExitPlayMode();
                    return;
            }
        }

        s_recompileRequested = false;

        Project project = Project.Current;
        bool hasScripts = ScriptCompiler.EnumerateScripts(project).Any();
        bool hasPackages = ScriptCompiler.ProjectDeclaresPackages(project);

        // Nothing to build and no packages to restore, so there is nothing to do - and nothing for a
        // waiting scene load to gain by waiting any longer.
        if (!hasScripts && !hasPackages)
        {
            s_deferred = null;
            SettleStartupCompile();
            UpdateErrorNotice(true, null);
            Finish(true, false, 0, null);
            return;
        }

        s_isCompiling = true;
        s_compileStartedUtc = DateTime.UtcNow;
        s_compileTask?.Finish();
        s_compileTask = new CompileTask();
        BackgroundTasks.Add(s_compileTask);

        // Compile on a background thread; the result is published to the main thread under _pendingLock.
        Task.Run(() =>
        {
            ScriptCompiler.CompileResult result;
            try
            {
                // Packages stay as they are while the compile reads them, so it never meets a folder mid-swap.
                using (Packages.PackageManager.Hold(project))
                    result = ScriptCompiler.CompileAll(project);
            }
            catch (Exception ex)
            {
                Runtime.Debug.LogError($"[ScriptAssemblyManager] Compilation exception: {ex.Message}");
                result = new ScriptCompiler.CompileResult { Success = false, Errors = ex.Message };
            }
            lock (s_pendingLock) s_pendingResult = result;
        });
    }

    /// <summary>
    /// If a background compile finished, act on it: hot-reload live (works in play mode too). A reload that
    /// fails is logged and toasted, and the previous code keeps running until the next successful reload, since
    /// nothing is unloaded and the editor never restarts. Returns true if a finished result was handled this
    /// frame.
    /// </summary>
    private static bool ConsumeFinishedCompile()
    {
        ScriptCompiler.CompileResult result;
        lock (s_pendingLock)
        {
            if (s_pendingResult == null) return false;
            result = s_pendingResult.Value;
            s_pendingResult = null;
        }
        s_isCompiling = false;

        // Decided, whichever way it went. A compile that failed leaves the scene no better off for
        // waiting, and the errors are in the console, so release the startup gate on every outcome.
        // A startup compile asked for while this one ran keeps it closed until that one is decided.
        if (s_startupRequestedWhileCompiling) s_startupRequestedWhileCompiling = false;
        else SettleStartupCompile();

        int elapsedMs = (int)(DateTime.UtcNow - s_compileStartedUtc).TotalMilliseconds;
        string cached = result.CachedAssemblies switch
        {
            0 => "",
            1 => " (loaded 1 cached assembly)",
            int n => $" (loaded {n} cached assemblies)",
        };

        UpdateErrorNotice(result.Success, result.Diagnostics);
        if (!result.Success)
        {
            // The per line compiler errors are already in the console (the "why"); summarise and toast.
            Runtime.Debug.LogError("[Scripts] Compilation failed. See the errors above.");
            EditorApplication.Instance?.NotifyCompileFailed();
            // Left unloaded for this compile to replace, the previous build is what runs until the errors are fixed.
            bool loadedPrevious = s_deferred is { Count: > 0 } previous && InitialLoad(Project.Current!, previous);
            Finish(false, loadedPrevious, elapsedMs, result.Diagnostics);
            return true;
        }
        // Nothing is loaded yet when the startup load was left to this compile, so even an unchanged build loads now.
        // The same goes for a build an earlier compile left unloaded, as it failed in part or was for a player.
        bool load = result.RequiresReload || s_deferred != null || !IsBuildLoaded(Project.Current!);
        if (!load && result.CachedAssemblies > 0)
        {
            Runtime.Debug.LogSuccess($"[Scripts] Compiled scripts in {elapsedMs}ms{cached}.");
            EditorApplication.Instance?.NotifyScriptsReloaded($"Compiled scripts in {elapsedMs}ms{cached}.");
            Finish(true, false, elapsedMs, result.Diagnostics);
            return true;
        }
        if (!load)
        {
            Runtime.Debug.LogSuccess($"[Scripts] Packages restored in {elapsedMs}ms.");
            Finish(true, false, elapsedMs, result.Diagnostics);
            return true;
        }

        // Guard the whole reload so nothing (a registry rebuild) can escape into the GUI frame.
        try
        {
            if (TryHotReload(Project.Current!))
            {
                // Continuations still queued would run the old code, so the async session ends with it.
                Runtime.Tasks.MainThreadContext.Restart();
                Runtime.Debug.LogSuccess($"[Scripts] Recompiled and hot reloaded in {elapsedMs}ms{cached}.");
                EditorApplication.Instance?.NotifyScriptsReloaded($"Recompiled and reloaded in {elapsedMs}ms{cached}.");
                Finish(true, true, elapsedMs, result.Diagnostics);
                return true;
            }
        }
        catch (Exception ex)
        {
            Debug.LogException($"[ScriptAssemblyManager] Hot-reload threw", ex);
        }

        // The migration failed. The old assemblies are still the active set (the commit only happens on
        // success), so the editor keeps running on the old code; the user fixes it and saves to retry.
        EditorApplication.Instance?.NotifyReloadFailed();
        Runtime.Debug.LogWarning("[ScriptAssemblyManager] Hot reload failed; keeping the old code. Fix and save to retry.");
        Finish(false, false, elapsedMs, result.Diagnostics);
        return true;
    }

    // ================================================================
    //  Assembly Enumeration
    // ================================================================

    /// <summary>
    /// Returns all assemblies that registries should scan:
    /// script assemblies first (so hot-reloaded types are found), then default context.
    /// </summary>
    public static IEnumerable<Assembly> GetAllRelevantAssemblies()
    {
        foreach (Assembly asm in ScriptAssemblySnapshot())
            yield return asm;
        foreach (Assembly asm in AssemblyLoadContext.Default.Assemblies)
            yield return asm;
    }

    /// <summary>
    /// Enumerates all types from all relevant assemblies (engine + scripts).
    /// Safely handles <see cref="ReflectionTypeLoadException"/>.
    /// </summary>
    public static IEnumerable<Type> GetAllTypes()
    {
        foreach (Assembly assembly in GetAllRelevantAssemblies())
            foreach (Type type in RuntimeUtils.GetLoadableTypes(assembly))
                yield return type;
    }

    // ================================================================
    //  Loading
    // ================================================================

    /// <summary>
    /// Loads the project's assemblies when the build on disk is current. Otherwise leaves them to the startup compile,
    /// which then loads a fresh build rather than hot reloading the stale one, and imports run against current importers.
    /// </summary>
    public static void LoadAssembliesOrDefer(Project project)
    {
        bool current;
        try { current = ScriptCompiler.IsUpToDate(project); }
        catch (Exception ex)
        {
            Debug.LogException("[ScriptAssemblyManager] Could not check the build on disk; loading it as it is", ex);
            current = true;
        }
        if (current)
        {
            LoadAssemblies(project);
            return;
        }
        s_deferred = [.. ScriptCompiler.GetEditorAssemblyPaths(project).Where(File.Exists).Select(p => (p, File.ReadAllBytes(p)))];
    }

    /// <summary>Load all pre-built user assemblies into a collectible AssemblyLoadContext.</summary>
    public static void LoadAssemblies(Project project) => LoadAssemblies(project, null);

    private static void LoadAssemblies(Project project, List<(string Path, byte[] Bytes)>? build)
    {
        s_deferred = null;
        RefreshPluginResolution(project);

        if (s_scriptContext == null)
        {
            s_scriptContext = new AssemblyLoadContext("ProwlScripts", isCollectible: true);
            // Resolve managed plugin dependencies of user assemblies (engine assemblies fall back
            // to the default context automatically; plugins are not in any context yet).
            s_scriptContext.Resolving += ResolveManagedPlugin;
            s_scriptContext.ResolvingUnmanagedDll += ResolveNativePlugin;
        }

        // Load every produced user assembly in dependency order.
        foreach ((string dll, byte[]? bytes) in build?.Select(b => (b.Path, (byte[]?)b.Bytes))
                     ?? ScriptCompiler.GetEditorAssemblyPaths(project).Select(p => (p, (byte[]?)null)))
            LoadAssembly(dll, Path.GetFileNameWithoutExtension(dll), bytes);

        foreach (Assembly assembly in ScriptAssemblySnapshot())
            EngineModules.Register(assembly);
    }

    /// <summary>Snapshot the project's plugins so the resolvers can satisfy user-assembly imports.</summary>
    private static void RefreshPluginResolution(Project project)
    {
        s_managedPlugins.Clear();
        s_nativePlugins.Clear();
        s_pluginLoadDir = Path.Combine(project.ScriptAssemblyPath, ".loaded");

        // The editor loads every plugin, editor only or not, so it needs no manifest.
        List<PluginInfo> plugins = PluginScanner.ScanAll(project, Packages.EditorOnlyPackages.None);
        // The one of each name the compile takes, so scripts run against what they were compiled against.
        foreach (PluginInfo plugin in PluginScanner.ChooseManaged(plugins).Chosen)
            s_managedPlugins.TryAdd(plugin.Identity, plugin.AbsolutePath);
        s_nativePlugins.AddRange(plugins.Where(p => p.IsNative));

        s_nativeResolver ??= ResolveNativePlugin;

        RetireChangedPlugins();
    }

    /// <summary>Starts a fresh plugin context when a loaded plugin was changed, moved or removed.</summary>
    private static void RetireChangedPlugins()
    {
        lock (s_pluginLock)
        {
            bool changed = s_loadedPlugins.Any(p => !s_managedPlugins.TryGetValue(p.Key, out string? path)
                || !string.Equals(path, p.Value.Path, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(path) || File.GetLastWriteTimeUtc(path) != p.Value.Stamp);

            if (changed)
            {
                // A reload that failed left the live scripts on the older retired context, so that one stays the source.
                if (s_retiredPluginContext == null)
                {
                    s_retiredPluginContext = s_pluginContext;
                    s_retiredPlugins = [.. s_loadedPlugins.Values.Select(p => p.Assembly)];
                }
                else
                {
                    try { s_pluginContext?.Unload(); } catch { }
                }

                s_pluginContext = null;
                s_loadedPlugins.Clear();
            }

            // Managed plugins are copied here to keep their source unlocked. Copies a live context still maps stay locked.
            if (s_loadedPlugins.Count == 0)
            {
                try
                {
                    if (Directory.Exists(s_pluginLoadDir))
                        foreach (string f in Directory.EnumerateFiles(s_pluginLoadDir))
                            try { File.Delete(f); } catch { }
                }
                catch { }
            }
        }
    }

    /// <summary>Unloads the plugin context a change replaced, once nothing live uses it.</summary>
    private static void ReleaseRetiredPlugins()
    {
        lock (s_pluginLock)
        {
            try { s_retiredPluginContext?.Unload(); } catch { }
            s_retiredPluginContext = null;
            s_retiredPlugins = [];
        }
    }

    /// <summary>Pairs each retired plugin with its current build, so a reload migrates objects of a changed plugin.</summary>
    private static IEnumerable<(Assembly Previous, Assembly Current)> ChangedPluginPairs()
    {
        foreach (Assembly previous in s_retiredPlugins)
            if (previous.GetName().Name is { } name && LoadPlugin(name) is { } current && current != previous)
                yield return (previous, current);
    }

    private static Assembly? ResolveManagedPlugin(AssemblyLoadContext context, AssemblyName name)
        => name.Name == null ? null : LoadPlugin(name.Name);

    /// <summary>The loaded build of a managed plugin, loading it into the plugin context the first time it is asked for.</summary>
    private static Assembly? LoadPlugin(string name)
    {
        if (!s_managedPlugins.TryGetValue(name, out string? path) || !File.Exists(path))
            return null;

        lock (s_pluginLock)
        {
            if (s_loadedPlugins.TryGetValue(name, out LoadedPlugin loaded))
                return loaded.Assembly;

            try
            {
                if (s_pluginContext == null)
                {
                    s_pluginContext = new AssemblyLoadContext("ProwlPlugins", isCollectible: true);
                    s_pluginContext.Resolving += ResolveManagedPlugin;
                    s_pluginContext.ResolvingUnmanagedDll += ResolveNativePlugin;
                }

                // Copy to the unlocked .loaded directory (under ScriptAssemblies, NOT under Assets, so it
                // is never rescanned as a plugin) so the source plugin stays writable.
                string tempDir = string.IsNullOrEmpty(s_pluginLoadDir)
                    ? Path.Combine(Path.GetDirectoryName(path)!, ".loaded")
                    : s_pluginLoadDir;
                Directory.CreateDirectory(tempDir);
                string tempPath = Path.Combine(tempDir, $"{name}_{Guid.NewGuid():N}.dll");
                DateTime stamp = File.GetLastWriteTimeUtc(path);
                File.Copy(path, tempPath, true);

                Assembly asm = s_pluginContext.LoadFromAssemblyPath(tempPath);
                s_assemblyBytes.AddOrUpdate(asm, File.ReadAllBytes(tempPath));
                s_loadedPlugins[name] = new LoadedPlugin(path, stamp, asm);
                return asm;
            }
            catch (Exception ex)
            {
                Runtime.Debug.LogError($"[ScriptAssemblyManager] Failed to resolve managed plugin '{name}': {ex.Message}");
                return null;
            }
        }
    }

    // Plugins' own imports, and NativeLibrary.Load, come here rather than to the script assemblies' resolver.
    private static IntPtr ResolveNativePlugin(Assembly assembly, string libraryName) => ResolveNativePlugin(libraryName, assembly, null);

    private static IntPtr ResolveNativePlugin(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        string requested = libraryName;
        foreach (PluginInfo plugin in s_nativePlugins)
        {
            string stem = Path.GetFileNameWithoutExtension(plugin.FileName);
            if (stem.StartsWith("lib", StringComparison.Ordinal)) stem = stem[3..];

            bool matches = plugin.FileName.Equals(requested, StringComparison.OrdinalIgnoreCase)
                || stem.Equals(requested, StringComparison.OrdinalIgnoreCase)
                || Path.GetFileNameWithoutExtension(plugin.FileName).Equals(requested, StringComparison.OrdinalIgnoreCase);

            if (matches && NativeLibrary.TryLoad(plugin.AbsolutePath, out IntPtr handle))
                return handle;
        }
        return IntPtr.Zero;
    }

    /// <summary>Load the user assemblies into a caller-owned context (not the active one) and return them.</summary>
    private static List<Assembly> LoadAssembliesInto(Project project, AssemblyLoadContext context)
    {
        var loaded = new List<Assembly>();
        foreach (string dll in ScriptCompiler.GetEditorAssemblyPaths(project))
        {
            if (!File.Exists(dll)) continue;

            byte[] bytes = File.ReadAllBytes(dll);
            using var stream = new MemoryStream(bytes);
            Assembly asm = context.LoadFromStream(stream);
            s_assemblyBytes.AddOrUpdate(asm, bytes);
            loaded.Add(asm);

            if (s_nativeResolver != null && s_nativePlugins.Count > 0)
                try { NativeLibrary.SetDllImportResolver(asm, s_nativeResolver); } catch { }
        }
        return loaded;
    }

    private static void LoadAssembly(string dllPath, string label, byte[]? bytes = null)
    {
        if (bytes == null && !File.Exists(dllPath) || s_scriptContext == null) return;

        try
        {
            // Load from the bytes, not the path, so the DLL on disk stays unlocked for the next
            // recompile (no on disk copy needed). The PDB is embedded in the image, so stack traces
            // still resolve to user source lines.
            bytes ??= File.ReadAllBytes(dllPath);
            using var stream = new MemoryStream(bytes);
            Assembly asm = s_scriptContext.LoadFromStream(stream);
            s_assemblyBytes.AddOrUpdate(asm, bytes);
            lock (s_scriptAssembliesLock) s_scriptAssemblies.Add(asm);

            // The load already cleared the misses, but one recorded before the assembly joined the live set would stick.
            RuntimeUtils.InvalidateTypeCaches();

            // Let this assembly's P/Invokes resolve against the project's native plugins.
            if (s_nativeResolver != null && s_nativePlugins.Count > 0)
                try { NativeLibrary.SetDllImportResolver(asm, s_nativeResolver); } catch { }
        }
        catch (Exception ex)
        {
            Runtime.Debug.LogError($"[ScriptAssemblyManager] Failed to load {label} assembly: {ex.Message}");
        }
    }

    // ================================================================
    //  Hot-Reload
    // ================================================================

    /// <summary>Check if compiled assemblies exist for this project.</summary>
    public static bool HasScriptAssemblies(Project project)
        => Directory.Exists(project.ScriptAssemblyPath)
           && Directory.EnumerateFiles(project.ScriptAssemblyPath, "*.dll").Any();

    /// <summary>
    /// Whether every assembly on disk is loaded. One that is loaded but no longer built doesn't count, since a reload
    /// without it would leave its live objects behind on the old types.
    /// </summary>
    private static bool IsBuildLoaded(Project project)
    {
        Assembly[] loaded = ScriptAssemblySnapshot();
        try
        {
            return ScriptCompiler.GetEditorAssemblyPaths(project).Where(File.Exists).All(path =>
            {
                byte[] bytes = File.ReadAllBytes(path);
                return loaded.Any(a => GetAssemblyBytes(a).AsSpan().SequenceEqual(bytes));
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// The single reload path: migrate the live graph onto the new types in place when there are loaded
    /// assemblies to swap away from, otherwise (first load) just load them and rebuild registries. Returns
    /// false on failure, leaving the old code active for the caller to toast and keep running.
    /// </summary>
    private static bool TryHotReload(Project project)
    {
        // Migration needs the currently loaded assemblies to swap away from.
        if (s_scriptContext != null && s_scriptAssemblies.Count > 0)
            return MigrateHotReload(project);

        return InitialLoad(project);
    }

    /// <summary>
    /// Load the new assemblies alongside the old, migrate the live scene and statics onto the new types, rebuild
    /// registries, then best-effort unload the old context. Never depends on that unload succeeding, so it
    /// reloads even when the old assemblies stay pinned. On failure returns false with the old code still active.
    /// </summary>
    private static bool MigrateHotReload(Project project)
    {
        try
        {
            List<Scene> worlds = [.. Scene.All];
            AssemblyLoadContext oldContext = s_scriptContext!;
            Assembly[] oldAssemblies = ScriptAssemblySnapshot();

            // Load the new assemblies into a fresh collectible context, keeping the old ones loaded.
            RefreshPluginResolution(project);
            var newContext = new AssemblyLoadContext("ProwlScripts", isCollectible: true);
            newContext.Resolving += ResolveManagedPlugin;
            newContext.ResolvingUnmanagedDll += ResolveNativePlugin;

            List<Assembly> newAssemblies = LoadAssembliesInto(project, newContext);
            if (newAssemblies.Count == 0)
            {
                try { newContext.Unload(); } catch { }
                return false;
            }

            // Undo history holds closures + references captured against the old code; a recompile is a natural
            // boundary, so drop it. Do this before the walk so watching the editor doesn't migrate it needlessly.
            try { Undo.ClearAll(); } catch { }

            // The status bar would show these after their code is gone.
            BackgroundTasks.RemoveFromScripts();
            EditorNotices.RemoveFromScripts();

            // The walk carries modules over too, so only ones it won't reach are dropped.
            EngineModules.StopForReload(oldAssemblies, type => worlds.Count > 0
                && newAssemblies.Find(a => a.GetName().Name == type.Assembly.GetName().Name)?.GetType(type.FullName!) != null);

            // Migrate every live world onto the new types (both assemblies loaded, no unload needed). Do this
            // BEFORE committing the new context as active, so a mid-migration throw leaves the old assemblies
            // as the active set - the editor then keeps running on the old code. The walk also migrates the
            // editor's own references into the scene (selection, inspector, hierarchy), so no repointing needed.
            if (worlds.Count > 0)
            {
                var pairs = new List<(Assembly, Assembly)>();
                foreach (Assembly? oldAsm in oldAssemblies)
                {
                    string? name = oldAsm.GetName().Name;
                    Assembly? match = newAssemblies.FirstOrDefault(a => a.GetName().Name == name);
                    if (match != null)
                        pairs.Add((oldAsm, match));
                }
                pairs.AddRange(ChangedPluginPairs());
                if (pairs.Count > 0)
                    SceneHotReload.Migrate(worlds, pairs);
            }

            // Migration succeeded: the new assemblies become the active set that registries scan.
            s_scriptContext = newContext;
            lock (s_scriptAssembliesLock)
            {
                s_scriptAssemblies.Clear();
                s_scriptAssemblies.AddRange(newAssemblies);
            }

            // The walk cleared the name lookups, but anything resolved between then and now searched the outgoing
            // build: a hit there is an outgoing type, and a miss may be a class only the new build has.
            RuntimeUtils.InvalidateTypeCaches();
            s_debounceDelay = TimeSpan.FromSeconds(1);

            foreach (Assembly assembly in newAssemblies)
                EngineModules.Register(assembly);

            // Rebuild the editor registries (custom editors, menu items, ...) against the new assemblies.
            EditorApplication.Instance?.ReinitializeAfterReload();

            // Other per-type caches (registries, ...) are ReloadCaches and clear themselves through the walk.

            // A walk spread over frames still holds objects of the old types, which would pin the old context
            AssetDatabase.AbandonWalk();

            // Best-effort unload the old context. No forced GC and no restart if it stays pinned.
            try { oldContext.Unload(); } catch { }
            ReleaseRetiredPlugins();

            return true;
        }
        catch (Exception ex)
        {
            Debug.LogException($"[ScriptAssemblyManager] Migration hot-reload failed", ex);
            foreach (Assembly assembly in ScriptAssemblySnapshot())
                EngineModules.Register(assembly);
            return false;
        }
    }

    /// <summary>
    /// First load (nothing loaded yet to migrate from): load the assemblies into the script context and rebuild
    /// registries. No unload and no scene reserialize, because there is no previous graph to migrate off; this
    /// path only loads and starts watching.
    /// </summary>
    private static bool InitialLoad(Project project, List<(string Path, byte[] Bytes)>? build = null)
    {
        try
        {
            s_debounceDelay = TimeSpan.FromSeconds(1);
            LoadAssemblies(project, build);
            ReleaseRetiredPlugins();

            // Echo negative-caches every type name it fails to resolve and never retries it, so any name
            // looked up before these assemblies existed is still remembered as missing.
            // The migrate path clears those through EchoCacheMigrator; this path runs no walk, so clear them here.
            // Matters when the startup compile failed and the scene loaded anyway - the retry after the user fixes
            // the errors comes back through here, and without this the types stay missing regardless.
            Prowl.Echo.Serializer.ClearCache();

            EditorApplication.Instance?.ReinitializeAfterReload();
            return true;
        }
        catch (Exception ex)
        {
            Debug.LogException($"[ScriptAssemblyManager] Initial script load failed", ex);
            return false;
        }
    }
}
