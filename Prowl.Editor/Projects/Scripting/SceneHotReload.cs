using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using Prowl.Editor.Core;
using Prowl.Ember;
using Prowl.OrigamiUI;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

namespace Prowl.Editor.Projects.Scripting;

/// <summary>
/// Migrates the live worlds onto recompiled user types with the <see cref="ReloadEngine"/>: the engine, the editor
/// and the scene are all in scope, so the walk migrates the whole graph in place (component fields, identity, and
/// delegates to user methods all carry over), then <see cref="Scene.OnHotReload"/> re-derives per-frame membership
/// from the new types. Both assemblies stay loaded, no unload required.
/// </summary>
public static class SceneHotReload
{
    /// <summary>Migrate a world across a single user-assembly swap.</summary>
    public static void Migrate(Scene scene, Assembly previousAssembly, Assembly currentAssembly)
        => Migrate([scene], new[] { (previousAssembly, currentAssembly) });

    /// <summary>
    /// Migrate every world across every previous to current swap in <paramref name="assemblyPairs"/>, as the roots of one
    /// walk, so previews and a dormant edit world never keep old types.
    /// </summary>
    public static void Migrate(IReadOnlyCollection<Scene> worlds, IReadOnlyCollection<(Assembly Previous, Assembly Current)> assemblyPairs)
    {
        if (assemblyPairs.Count == 0) return;
        var scripts = assemblyPairs.Select(p => p.Current.GetName().Name).ToHashSet();

        var engine = ReloadEngine.Create(options =>
        {
            // Cecil reads the swapped IL for closure matching and new-field defaults.
            options.AssemblyBytes = ScriptAssemblyManager.GetAssemblyBytes;
            options.Diagnostics = new DelegateDiagnosticSink(d => Log(d, scripts));

            // A handler that cannot be rebuilt throws where it is invoked rather than turning into a null that
            // fails somewhere unrelated. Worth the noise in an editor.
            options.BrokenDelegates = BrokenDelegatePolicy.Throwing;

            options.Migrators.Add(new EchoCacheMigrator()); // the engine handles System.Text.Json itself

            // A class renamed with [FormerlySerializedAs] carries over like any other, rather than every reference
            // to it becoming null. Saved data already reads the old name the same way.
            options.RenamedTypes = RenamedTypeResolver();

            // Keep the walk out of native and heavy third-party internals; they hold no user references.
            foreach (string prefix in s_excludedAssemblyPrefixes)
                options.Scope.ExcludePrefix(prefix);

            foreach (string name in s_excludedAssemblies)
                options.Scope.Exclude(name);

            // The engine and the editor: their statics and delegates hold user references, including the editor's
            // own into the scene (selection, inspector target, hierarchy). Walking the editor headless is covered
            // by RealRecompile_MigratesLiveScene_ToNewTypes_PreservingStateAndIdentity, so no separate repoint pass is needed.
            options.Scope.Include(typeof(GameObject).Assembly);     // Prowl.Runtime
            options.Scope.Include(typeof(SceneHotReload).Assembly); // Prowl.Editor

            foreach ((Assembly? previous, Assembly _) in assemblyPairs)
                options.Scope.Include(previous); // user statics live on the previous assembly
        });

        // The dock tree is in a skipped assembly, so open user panels are walked as roots and swapped in after.
        var previousAssemblies = assemblyPairs.Select(p => p.Previous).ToHashSet();
        EditorApplication? editor = EditorApplication.Instance;
        List<DockPanel> userPanels = editor == null ? [] : [.. editor.EnumerateAllPanels().Where(p => previousAssemblies.Contains(p.GetType().Assembly))];

        ReloadRequest.Builder request = ReloadRequest.Create().Roots(worlds).Roots(userPanels);
        foreach ((Assembly? previous, Assembly? current) in assemblyPairs)
            request.Replace(previous, current);

        ReloadReport report = engine.Apply(request.Build());

        if (userPanels.Count > 0) editor!.ReplacePanels(report.Replaced, report.Dropped);

        // Asset objects of a user type were replaced too. The walk repoints the registry with everything else,
        // and this makes sure of it, so a GUID never answers with an object nothing else still uses.
        foreach ((object? old, object? replacement) in report.Replaced)
            if (old is Asset { _registered: true } stale && replacement is Asset fresh)
                AssetDatabase.Replace(stale, fresh);

        // An asset whose type is gone was nulled in the registry along with every other reference to it. Clear the
        // entry, so the GUID makes a fresh object of whatever type the asset is now the next time it is asked for.
        foreach (object dropped in report.Dropped)
            if (dropped is Asset { _registered: true } asset)
                AssetDatabase.Forget(asset);

        Summarize(report);

        // Re-derive per-frame membership, registries and lookups from the new types.
        foreach (Scene world in worlds)
            if (!world.IsDisposed) world.OnHotReload();
    }

    /// <summary>
    /// A <see cref="ReloadOptions.RenamedTypes"/> resolver for one reload. It indexes each new build's
    /// <c>[FormerlySerializedAs]</c> names the first time it is asked about that build, so a reload that removes
    /// many types reads every type's attributes once rather than once per removed type.
    /// </summary>
    private static Func<Type, Assembly, Type?> RenamedTypeResolver()
    {
        var indexes = new Dictionary<Assembly, Dictionary<string, List<Type>>>();
        return (previous, current) =>
        {
            if (!indexes.TryGetValue(current, out Dictionary<string, List<Type>>? index))
                indexes[current] = index = IndexFormerNames(current);
            return FindRenamedType(previous, index);
        };
    }

    /// <summary>Maps each name an assembly's types give in <c>[FormerlySerializedAs]</c> to those types, in declaration order.</summary>
    private static Dictionary<string, List<Type>> IndexFormerNames(Assembly assembly)
    {
        var index = new Dictionary<string, List<Type>>(StringComparer.Ordinal);
        foreach (Type type in RuntimeUtils.GetLoadableTypes(assembly))
        {
            foreach (Echo.FormerlySerializedAsAttribute former in type.GetCustomAttributes<Echo.FormerlySerializedAsAttribute>(inherit: false))
            {
                if (!index.TryGetValue(former.OldName, out List<Type>? types))
                    index[former.OldName] = types = [];
                types.Add(type);
            }
        }
        return index;
    }

    /// <summary>
    /// The type in the new build whose <c>[FormerlySerializedAs]</c> names a type that is no longer there, by its
    /// namespace qualified name first and then its short name, or null when none does. A type the previous build
    /// already had is never the answer: it is its own successor, and an old attribute on it must not pull a deleted
    /// type's objects in.
    /// </summary>
    private static Type? FindRenamedType(Type previous, Dictionary<string, List<Type>> formerNames)
    {
        foreach (string name in (ReadOnlySpan<string>)[previous.FullName ?? previous.Name, previous.Name])
        {
            if (!formerNames.TryGetValue(name, out List<Type>? candidates)) continue;
            foreach (Type candidate in candidates)
                if (candidate.FullName == null || previous.Assembly.GetType(candidate.FullName) == null)
                    return candidate;
        }
        return null;
    }

    private static void Log(ReloadDiagnostic diagnostic, HashSet<string?> scripts)
    {
        // Engine assemblies are walked but never replaced, so their missing IL changes nothing.
        if (diagnostic.Code == ReloadCode.NoAssemblyBytes && !scripts.Contains(diagnostic.Subject)) return;

        string message = $"[Ember] {diagnostic}";

        switch (diagnostic.Severity)
        {
            case ReloadSeverity.Error: Debug.LogError(message); break;
            case ReloadSeverity.Warning: Debug.LogWarning(message); break;
            default: Debug.Log(message); break;
        }
    }

    private static void Summarize(ReloadReport report)
    {
        ReloadStatistics stats = report.Statistics;

        string summary =
            $"[Ember] Migrated {stats.ObjectsReplaced} object(s), preserved {stats.ObjectsPreserved}, " +
            $"dropped {stats.ObjectsDropped}, rebuilt {stats.DelegatesRebuilt} handler(s).";

        if (stats.DelegatesBroken > 0)
            summary += $" {stats.DelegatesBroken} handler(s) could not be rebuilt and will throw if invoked.";

        if (report.Succeeded) Debug.Log(summary);
        else Debug.LogError(summary + " The reload reported errors; see above.");
    }

    // Native and heavy third-party assembly families the walk must not cascade into.
    private static readonly string[] s_excludedAssemblyPrefixes =
    [
        "Silk.NET",
        "Jitter2",
        "Microsoft.CodeAnalysis",

        // The package manager's NuGet client holds settings objects whose read-only dictionaries Ember cannot
        // rebuild, and warns about, though they only ever hold strings.
        "NuGet.",
    ];

    // Immediate mode UI: elements and their handlers are rebuilt from scratch every frame, so migrating them is
    // work the next frame throws away. Matched exactly rather than by prefix, so a game assembly whose name
    // merely begins with one of these keeps migrating.
    private static readonly string[] s_excludedAssemblies =
    [
        "Paper", "Origami",
    ];
}
