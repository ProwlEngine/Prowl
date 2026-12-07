using System;
using System.Collections.Generic;
using System.Linq;

using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Scripting;
using Prowl.Runtime;

namespace Prowl.Editor.Build;

/// <summary>
/// Collects all assets needed for a build based on scene dependencies and Resources/ folders.
/// </summary>
public static class AssetCollector
{
    /// <summary> Holds the result of an asset collection: all discovered assets and the Resources entries in load priority order. </summary>
    public struct CollectionResult
    {
        /// <summary> All assets collected for the build, including scenes, dependencies, Resources assets, and sub-assets. </summary>
        public HashSet<Guid> AllAssets;
        /// <summary> Resources load paths (everything after the last "Resources/" segment, without extension) with their GUIDs and types, in load priority order. </summary>
        public List<ResourceEntry> ResourcesMap;
    }

    /// <summary>
    /// Collect all assets needed for a set of scenes.
    /// Walks dependencies transitively and includes all Resources/ folder assets. Throws InvalidOperationException
    /// when Packages/manifest.json can't be read, since then which packages stay out of the player is unknown.
    /// </summary>
    public static CollectionResult Collect(EditorAssetBackend db, List<Guid> sceneGuids, bool dependenciesOnly)
    {
        ArgumentNullException.ThrowIfNull(db);

        var allAssets = new HashSet<Guid>();
        var resourcesMap = new List<ResourceEntry>();

        // Enumerated once: the walk below revisits the set repeatedly, and re-reading the database each
        // pass is the difference between a linear collection and a quadratic one on a large project.
        var entries = db.GetAllEntries().ToList();

        if (dependenciesOnly)
        {
            allAssets = db.Dependencies.GetTransitiveDependencies(sceneGuids);
            foreach (Guid sg in sceneGuids)
                allAssets.Add(sg);
        }
        else
        {
            // All assets
            foreach (AssetEntry? entry in entries)
            {
                allAssets.Add(entry.Guid);
                foreach (SubAssetEntry sub in entry.SubAssets)
                    allAssets.Add(sub.Guid);
            }
        }

        // Always include Resources/ folder assets regardless of dependency mode
        var resourceGuids = new List<Guid>();
        foreach (AssetEntry? entry in entries.OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (!IsResourcesAsset(entry.Path)) continue;

            allAssets.Add(entry.Guid);
            resourceGuids.Add(entry.Guid);
            foreach (SubAssetEntry sub in entry.SubAssets)
                allAssets.Add(sub.Guid);

            EditorAssetBackend.AddResourcePaths(resourcesMap, entry);
        }

        // Resources assets are build entry points just like scenes - in DependenciesOnly mode their
        // own transitive dependencies must be collected too, or they ship with broken references.
        if (dependenciesOnly && resourceGuids.Count > 0)
            allAssets.UnionWith(db.Dependencies.GetTransitiveDependencies(resourceGuids));

        // Ensure sub-assets of all collected parents are included, and walk what those sub-assets
        // themselves reference too - not just their GUID. Repeats until nothing new turns up, since
        // a newly pulled-in dependency can itself be a parent with its own sub-assets.
        int previousCount;
        do
        {
            previousCount = allAssets.Count;

            var newSubAssetGuids = new List<Guid>();
            foreach (AssetEntry? entry in entries)
            {
                if (!allAssets.Contains(entry.Guid)) continue;
                foreach (SubAssetEntry sub in entry.SubAssets)
                    if (allAssets.Add(sub.Guid))
                        newSubAssetGuids.Add(sub.Guid);
            }

            if (newSubAssetGuids.Count > 0)
                allAssets.UnionWith(db.Dependencies.GetTransitiveDependencies(newSubAssetGuids));

        } while (allAssets.Count > previousCount);

        // Exclude editor-only assets (importers flag non-shippable types; plus anything under an
        // Editor/ folder) by default - UNLESS something that's actually shipping still depends on it,
        // in which case it ships anyway (a normal runtime asset can legitimately reference something
        // that happens to live under Editor/ tooling). Walked to a fixed point since the dependency
        // itself might also be editor-only (e.g. two files under Editor/ referencing each other, where
        // neither should ship unless something outside Editor/ needs the chain).
        var editorOnlyImporters = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> editorOnlyPackages = PluginScanner.EditorOnlyPackages(db.Project);
        var editorOnly = new HashSet<Guid>();
        foreach (AssetEntry? entry in entries)
        {
            if (!IsEditorOnly(entry, editorOnlyImporters) && !InEditorOnlyPackage(entry.Path, editorOnlyPackages)) continue;
            editorOnly.Add(entry.Guid);
            foreach (SubAssetEntry sub in entry.SubAssets)
                editorOnly.Add(sub.Guid);
        }

        var neededEditorOnly = new HashSet<Guid>();
        bool grew;
        do
        {
            grew = false;
            foreach (Guid guid in editorOnly)
            {
                if (!allAssets.Contains(guid) || neededEditorOnly.Contains(guid)) continue;
                foreach (Guid dependent in db.Dependencies.GetDependents(guid))
                {
                    if (!allAssets.Contains(dependent)) continue;
                    if (editorOnly.Contains(dependent) && !neededEditorOnly.Contains(dependent)) continue;
                    neededEditorOnly.Add(guid);
                    grew = true;
                    break;
                }
            }
        } while (grew);

        allAssets.ExceptWith(editorOnly.Where(g => !neededEditorOnly.Contains(g)));
        resourcesMap.RemoveAll(e => editorOnly.Contains(e.Guid) && !neededEditorOnly.Contains(e.Guid));

        return new CollectionResult { AllAssets = allAssets, ResourcesMap = resourcesMap };
    }

    /// <summary>
    /// An asset is editor-only (excluded from build packaging by default - see <see cref="Collect"/>'s
    /// "still needed" check for the dependency override) when it lives under an Editor/ folder, or when
    /// its importer declares <see cref="Importers.AssetImporter.IsEditorOnlyAsset"/> (scripts, plugins,
    /// assembly definitions - things that aren't real runtime data assets).
    /// </summary>
    private static bool InEditorOnlyPackage(string assetPath, HashSet<string> editorOnlyPackages)
    {
        if (editorOnlyPackages.Count == 0 || !assetPath.StartsWith(Project.PackagesPrefix + "/", StringComparison.OrdinalIgnoreCase)) return false;
        string rest = assetPath[(Project.PackagesPrefix.Length + 1)..];
        int slash = rest.IndexOf('/');
        return editorOnlyPackages.Contains(slash < 0 ? rest : rest[..slash]);
    }

    public static bool IsEditorOnly(AssetEntry entry, Dictionary<string, bool> importerCache)
    {
        string[] segments = entry.Path.Split('/', '\\');
        if (segments.Any(s => s.Equals("Editor", StringComparison.OrdinalIgnoreCase)))
            return true;

        if (string.IsNullOrEmpty(entry.ImporterType))
            return false;

        // Constructing an importer is not free and the same type answers for every asset it handles.
        if (!importerCache.TryGetValue(entry.ImporterType, out bool editorOnly))
        {
            editorOnly = EditorRegistries.CreateImporterByName(entry.ImporterType)?.IsEditorOnlyAsset ?? false;
            importerCache[entry.ImporterType] = editorOnly;
        }

        return editorOnly;
    }

    /// <summary>Check if an asset path is under a Resources/ folder.</summary>
    private static bool IsResourcesAsset(string relativePath) => Runtime.AssetDatabase.GetLoadPath(relativePath) != null;
}
