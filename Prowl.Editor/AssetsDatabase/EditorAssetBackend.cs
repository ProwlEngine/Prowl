using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

using Prowl.Echo;
using Prowl.Editor.Importers;
using Prowl.Editor.Prefabs;
using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Scripting;
using Prowl.Editor.Thumbnails;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

namespace Prowl.Editor;

/// <summary>
/// Central asset database for the editor. Manages the full asset lifecycle: scanning, importing,
/// caching, file watching. The runtime's <see cref="AssetDatabase"/> owns the asset objects, and this
/// answers what a GUID is and reads its import cache when one loads.
/// </summary>
public class EditorAssetBackend : AssetBackend
{
    public static EditorAssetBackend? Instance { get; private set; }

    private readonly Project _project;
    // Concurrent so the loader and build threads can read entries while the main thread imports and scans.
    private readonly ConcurrentDictionary<Guid, AssetEntry> _guidToEntry = new();
    private readonly ConcurrentDictionary<string, Guid> _pathToGuid = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, (Guid parentGuid, int index)> _subAssetIndex = new();
    // GPU-uploaded thumbnail cache. Main-thread-only (texture creation isn't thread-safe), same
    // as _pathToGuid every UI that shows asset thumbnails shares this instead of keeping its own.
    private readonly Dictionary<Guid, Runtime.Resources.Texture2D?> _thumbnailTextures = [];
    // Held only around reading or replacing a cache file, so the loader never reads one mid-replace.
    private readonly Lock _cacheFileLock = new();
    private IReadOnlyList<ResourceEntry> _resources = [];
    private readonly DependencyGraph _dependencies = new();
    private AssetWatcher? _watcher;

    // Whether a scan or import has held a file back for an importer that is not registered yet.
    private bool _awaitingImporter;
    private FileSystemWatcher? _buildPropsWatcher;

    // Cached folder/file structure - the single source of truth the Project Panel reads instead of
    // hitting Directory.GetDirectories/GetFiles every frame. Rebuilt from one tree walk whenever the
    // watcher reports a structural change (see ProcessFileChanges), otherwise served from memory.
    // Main-thread-only (the panel and ProcessFileChanges both run there), so no locking is needed.
    private sealed class FolderContents
    {
        public readonly List<FolderRecord> SubFolders = [];
        public readonly List<FileRecord> Files = [];
    }
    private readonly Dictionary<string, FolderContents> _folderIndex = [with(StringComparer.OrdinalIgnoreCase)];
    private bool _folderIndexDirty = true;

    // Events
    /// <summary> Raised after one or more assets have been imported. The string array contains the relative paths of the imported assets. </summary>
    public event Action<string[]>? OnAssetsImported;
    /// <summary> Raised after one or more assets have been deleted. The string array contains the relative paths of the deleted assets. </summary>
    public event Action<string[]>? OnAssetsDeleted;
    /// <summary> Raised after an asset is moved or renamed, by any backend. Provides the old and new relative paths. </summary>
    public static event Action<string, string>? OnAssetMoved;

    public EditorAssetBackend(Project project)
    {
        _project = project;
    }

    // ================================================================
    //  Initialization
    // ================================================================

    /// <summary> Initialize the asset database: set up the instance, register event hooks, load the metadata cache, scan and import assets, start file watchers, and build the shader menu catalog. Idempotent. </summary>
    public void Initialize()
    {
        // A different database means a different project, whose GUIDs may repeat the last one's (a file without a
        // .meta has a GUID derived from its path), so nothing kept about the last one's prefabs can carry over.
        // Not on a second call for the same database, where a deleted prefab's cached tree is all its instances have.
        if (!ReferenceEquals(Instance, this)) PrefabUtility.ResetProjectState();

        Instance = this;
        AssetDatabase.Backend = this;
        AssetLoader.SetMainThread();

        AssetDatabase.Loaded -= EnqueueThumbnailIfMissing;
        AssetDatabase.Loaded += EnqueueThumbnailIfMissing;

        // Importers (and every other EditorRegistries scanner) must be ready before anything below
        // tries to import a file - idempotent, so this is cheap on every call after the first.
        EditorRegistries.Initialize();

        // A prefab that changed on disk - edited elsewhere, pulled from source control, or a model
        // whose import settings were changed - has to reach the instances already in the open scene.
        // Hooked here rather than at each construction site so every backend, including the ones
        // tests build, behaves the same. Detached first: Initialize is documented as idempotent, and
        // subscribing twice would refresh every instance twice per import.
        OnAssetsImported -= PrefabUtility.OnAssetsImported;
        OnAssetsImported += PrefabUtility.OnAssetsImported;
        AssetDatabase.Reloaded -= PrefabUtility.OnAssetReloaded;
        AssetDatabase.Reloaded += PrefabUtility.OnAssetReloaded;

        // A deleted prefab must stop being the baseline instances are compared against, or an edit to
        // an instance keeps recording overrides against contents that no longer exist anywhere.
        OnAssetsDeleted -= PrefabUtility.OnAssetsDeleted;
        OnAssetsDeleted += PrefabUtility.OnAssetsDeleted;

        // The notification above only reaches the scene that was open when the import happened, so a
        // scene opened afterwards has to catch up on whatever changed while it was closed.
        Runtime.Resources.Scene.Loaded -= PrefabUtility.OnSectionLoaded;
        Runtime.Resources.Scene.Loaded += PrefabUtility.OnSectionLoaded;

        // Remove any ".meta.tmp" files left behind by a crash/power-loss mid-write before
        // ScanAssets runs, so it doesn't pick them up and import them as real asset files.
        CleanupOrphanedMetaTempFiles();

        // Try loading cached index for fast startup
        Dictionary<Guid, AssetEntry> cached = MetadataCache.Load(_project.MetadataDbPath);
        if (cached.Count > 0)
        {
            foreach ((Guid guid, AssetEntry? entry) in cached)
            {
                _guidToEntry[guid] = entry;
                _pathToGuid[entry.Path] = guid;

                // Seed the dependency graph from persisted dependencies. Without this, unchanged
                // assets (not reimported on startup) have no graph edges after a reopen, so
                // GetDependents/GetDependencies return empty until something is reimported.
                if (entry.Dependencies.Length + entry.SoftDependencies.Length > 0)
                    _dependencies.SetDependencies(guid, entry.Dependencies.Concat(entry.SoftDependencies));

                // Sub-assets have their own dependency-graph entry too (see RunImport) - needs the
                // same seeding or a later DependenciesOnly build silently drops what they reference.
                if (entry.SubAssets is { Length: > 0 })
                {
                    foreach (SubAssetEntry sub in entry.SubAssets)
                        if (sub.Dependencies.Length + sub.SoftDependencies.Length > 0)
                            _dependencies.SetDependencies(sub.Guid, sub.Dependencies.Concat(sub.SoftDependencies));
                }
            }
            Runtime.Debug.Log($"Loaded {cached.Count} entries from metadata cache.");
        }

        // Rebuild sub-asset index
        RebuildSubAssetIndex();

        // Scan and reconcile with actual files
        ScanAssets();

        // Import anything that needs it
        ImportDirty();

        // Save updated cache
        MetadataCache.Save(_project.MetadataDbPath, _guidToEntry.Values);

        // Start file watching
        _watcher = new AssetWatcher();
        _watcher.Start(WatchedRoots);

        // Watch Directory.Build.props (project root, outside Assets) so adding a NuGet package there
        // triggers a recompile / package restore, the same as editing the Packages UI used to.
        StartBuildPropsWatcher();

        // Read every tracked shader's declared menu path now that the scan and import have settled,
        // so the material inspector's shader picker opens against a warm catalog.
        RebuildShaderMenuPaths();

        Runtime.Debug.Log($"Asset database initialized: {_guidToEntry.Count} assets tracked.");

        // What FindResource resolves in play mode.
        RefreshResourcesMap();

        // Files held back for an importer a script or package registers are looked at again once new code loads.
        ScriptAssemblyManager.CompileFinished -= OnCompileFinished;
        ScriptAssemblyManager.CompileFinished += OnCompileFinished;
    }

    /// <summary>Re-scans the files held back for an importer once new code has loaded, which may have registered it.</summary>
    private void OnCompileFinished(ScriptAssemblyManager.CompileReport report)
    {
        if (!report.Reloaded || !_awaitingImporter || Instance != this) return;
        _awaitingImporter = false;
        Refresh();
    }

    /// <summary>
    /// Watch the project's Directory.Build.props (which lives at the root, outside Assets/, so the
    /// AssetWatcher never sees it) and request a recompile when it changes. That is what makes an
    /// added NuGet PackageReference take effect without the user manually rebuilding.
    /// </summary>
    private void StartBuildPropsWatcher()
    {
        if (!Directory.Exists(_project.RootPath)) return;

        _buildPropsWatcher = new FileSystemWatcher(_project.RootPath, "Directory.Build.props")
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
        };
        static void OnPropsChanged(object? _, FileSystemEventArgs __)
            => ScriptAssemblyManager.RequestRecompile();

        _buildPropsWatcher.Changed += OnPropsChanged;
        _buildPropsWatcher.Created += OnPropsChanged;
        _buildPropsWatcher.Deleted += OnPropsChanged;
        _buildPropsWatcher.Renamed += OnPropsChanged;
        _buildPropsWatcher.EnableRaisingEvents = true;
    }

    /// <summary>
    /// Delete leftover temp files from a previous session's write that never got renamed into place
    /// (e.g. the editor crashed mid-write). These are always incomplete data never valid on their
    /// own so ScanAssets must not pick them up as real asset files.
    /// </summary>
    private void CleanupOrphanedMetaTempFiles()
    {
        foreach (string pattern in new[] { "*.meta.tmp", "*.prefab.tmp" })
            foreach (string tmp in _project.EnumerateContent(pattern))
            {
                try { File.Delete(tmp); }
                catch (Exception ex) { Runtime.Debug.LogWarning($"Failed to delete orphaned temp file '{tmp}': {ex.Message}"); }
            }
    }

    /// <summary>Every asset under a Resources folder, for <see cref="AssetDatabase.FindResource{T}"/>. Rebuilt after any change to the index.</summary>
    public override IReadOnlyList<ResourceEntry> Resources
    {
        get
        {
            // The index belongs to the main thread, so another thread reads the last map built.
            if (_resourcesIndexVersion != IndexVersion && AssetLoader.IsMainThread && !AssetLoader.IsLoaderThread) RefreshResourcesMap();
            return _resources;
        }
    }

    private int _resourcesIndexVersion = -1;

    /// <summary>Scan all assets under Resources/ folders and rebuild what <see cref="AssetDatabase.FindResource{T}"/> resolves.</summary>
    public void RefreshResourcesMap()
    {
        var resources = new List<ResourceEntry>();
        foreach (AssetEntry? entry in InResourceOrder(_guidToEntry.Values))
            AddResourcePaths(resources, entry);
        _resources = resources;
        _resourcesIndexVersion = IndexVersion;
    }

    /// <summary> Entries in the order their Resources load paths are claimed: the project's own before any package's, then by path. </summary>
    internal static IEnumerable<AssetEntry> InResourceOrder(IEnumerable<AssetEntry> entries)
        => entries.OrderBy(e => Project.IsPackagePath(e.Path)).ThenBy(e => e.Path, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Adds the load paths of <paramref name="entry"/> and its sub assets to <paramref name="resources"/> when it
    /// lives inside a Resources folder. Shared with the build so the editor and a player resolve alike.
    /// Callers add entries in asset path order, which decides who wins when load paths clash.
    /// </summary>
    internal static void AddResourcePaths(List<ResourceEntry> resources, AssetEntry entry)
    {
        string? loadPath = AssetDatabase.GetLoadPath(entry.Path);
        if (loadPath == null) return;

        resources.Add(new ResourceEntry(loadPath, entry.Guid, entry.MainAssetTypeName ?? ""));
        foreach (SubAssetEntry sub in entry.SubAssets)
            resources.Add(new ResourceEntry(AssetDatabase.GetLoadPath(entry.Path, sub.Name)!, sub.Guid, sub.TypeName));
    }

    // ================================================================
    //  Asset content
    // ================================================================

    public override Type? GetAssetType(Guid assetId)
    {
        if (_guidToEntry.TryGetValue(assetId, out AssetEntry? entry)) return entry.MainAssetType;
        if (_subAssetIndex.TryGetValue(assetId, out (Guid parentGuid, int index) sub) && _guidToEntry.TryGetValue(sub.parentGuid, out AssetEntry? parent)
            && sub.index < parent.SubAssets.Length)
            return parent.SubAssets[sub.index].Type;
        return null;
    }

    public override string? GetAssetPath(Guid assetId)
    {
        if (_guidToEntry.TryGetValue(assetId, out AssetEntry? entry)) return entry.Path;
        if (_subAssetIndex.TryGetValue(assetId, out (Guid parentGuid, int index) sub) && _guidToEntry.TryGetValue(sub.parentGuid, out AssetEntry? parent)
            && sub.index < parent.SubAssets.Length)
            return $"{parent.Path}#{parent.SubAssets[sub.index].Name}";
        return null;
    }

    public override IReadOnlyList<Guid> GetHardDependencies(Guid assetId) => GetManifestInfo(assetId).Hard;

    /// <summary>The type name, and the hard and soft dependencies, an asset ships with.</summary>
    public (string TypeName, Guid[] Hard, Guid[] Soft) GetManifestInfo(Guid assetId)
    {
        if (_guidToEntry.TryGetValue(assetId, out AssetEntry? entry))
            return (entry.MainAssetTypeName ?? "", entry.Dependencies, entry.SoftDependencies);
        if (_subAssetIndex.TryGetValue(assetId, out (Guid parentGuid, int index) sub) && _guidToEntry.TryGetValue(sub.parentGuid, out AssetEntry? parent)
            && sub.index < parent.SubAssets.Length)
        {
            SubAssetEntry subEntry = parent.SubAssets[sub.index];
            return (subEntry.TypeName, subEntry.Dependencies, subEntry.SoftDependencies);
        }
        return ("", [], []);
    }

    public override long GetEstimatedSize(Guid assetId)
    {
        try
        {
            var info = new FileInfo(GetCachePath(assetId));
            return info.Exists ? info.Length : 0;
        }
        catch { return 0; }
    }

    /// <summary>Stale or missing caches are imported first, which only the main thread may do.</summary>
    protected internal override bool NeedsMainThread(Guid assetId)
    {
        AssetEntry? entry = OwningEntry(assetId);
        if (entry == null || string.IsNullOrEmpty(entry.Path)) return false;
        // Nothing can import it until its importer is registered, so there is nothing for the main thread to do.
        if (HasUnregisteredImporter(entry)) return false;
        if (entry.NeedsReimport || !File.Exists(GetCachePath(assetId))) return true;

        AssetImporter? importer = ImporterOf(entry);
        return (importer != null && importer.Version != entry.ImporterVersion) || IsSourceNewerThanImport(entry);
    }

    protected internal override void PrepareOnMainThread(Guid assetId)
    {
        AssetEntry? entry = OwningEntry(assetId);
        if (entry == null) return;

        Runtime.Debug.Log($"Cache stale for '{entry.Path}'. Reimporting.");
        entry.NeedsReimport = true;
        RunImport(entry);
    }

    protected internal override bool ReadContent(Guid assetId, Asset staging, SerializationContext context)
    {
        byte[] bytes;
        lock (_cacheFileLock)
        {
            string cachePath = GetCachePath(assetId);
            if (!File.Exists(cachePath)) return false;
            bytes = File.ReadAllBytes(cachePath);
        }

        using var stream = new MemoryStream(bytes);
        return ReadInto(EchoBinaryFormat.ReadFromFile(stream), staging, context);
    }

    // The entry a GUID imports through: its own, or its parent's for a sub-asset.
    private AssetEntry? OwningEntry(Guid assetId)
        => _subAssetIndex.TryGetValue(assetId, out (Guid parentGuid, int index) sub) ? GetEntry(sub.parentGuid) : GetEntry(assetId);

    /// <summary>Lazily backfill a thumbnail the first time an asset is actually loaded, for one whose
    /// thumbnail is missing (a fresh checkout, or a deleted thumbnail file).</summary>
    private void EnqueueThumbnailIfMissing(Asset asset)
    {
        if (!_guidToEntry.ContainsKey(asset.AssetID) && !_subAssetIndex.ContainsKey(asset.AssetID)) return;
        if (File.Exists(ThumbnailGenerator.GetThumbnailPath(asset.AssetID, _project.ThumbnailsPath)))
            return;

        ThumbnailGenerator.Enqueue(asset.AssetID, asset);
    }

    /// <summary>
    /// Deletes every cached thumbnail and queues each asset that had one to be generated again, for when the
    /// thumbnail size changes or the editor cache is cleared. Assets that aren't loaded are loaded in the
    /// background, one at a time, as their turn comes.
    /// </summary>
    public void RegenerateThumbnails()
    {
        HashSet<Guid> guids = ThumbnailGenerator.DeleteAll();
        ClearThumbnailTextureCache();

        foreach (Guid guid in guids)
            if (AssetDatabase.Get(guid) is { } asset)
                ThumbnailGenerator.Enqueue(asset.AssetID, asset);
    }

    // ================================================================
    //  Scanning
    // ================================================================

    // A watcher on a folder does not see into the folder links inside it, so each linked package gets its own.
    private IEnumerable<string> WatchedRoots()
        => _project.AssetRoots().Select(r => r.Folder)
            .Concat(_project.PackageFolders().Where(p => new DirectoryInfo(p).LinkTarget != null));

    private static bool IsUnder(string assetPath, string prefix)
        => prefix.Length == 0
        || assetPath.Equals(prefix, StringComparison.OrdinalIgnoreCase)
        || assetPath.StartsWith(prefix.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase);

    private void ScanAssets(string prefix = "")
    {
        if (!Directory.Exists(_project.AssetsPath)) return;

        // Track which paths we find on disk
        var foundPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string file in _project.EnumerateContent())
        {
            if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;

            string relativePath = _project.GetAssetPath(file)!;
            if (!IsUnder(relativePath, prefix)) continue;
            foundPaths.Add(relativePath);

            // A single broken file (bad custom importer, corrupt .meta) must not abort scanning the
            // rest of the project - log it and move on, leaving that entry to retry on the next scan.
            try
            {
                ScanAssetFile(file, relativePath);
            }
            catch (Exception ex)
            {
                Runtime.Debug.LogError($"Failed to scan asset '{relativePath}': {ex.Message}");
            }
        }

        // Remove entries for files that no longer exist
        var toRemove = _guidToEntry.Where(kv => IsUnder(kv.Value.Path, prefix) && !foundPaths.Contains(kv.Value.Path))
            .Select(kv => kv.Key).ToList();

        bool removedCompiled = false;
        foreach (Guid guid in toRemove)
        {
            AssetEntry entry = _guidToEntry[guid];
            removedCompiled |= AffectsCompilation(entry.Path);

            // Missing rather than gone, so everything referencing them keeps the GUID.
            AssetDatabase.MarkMissing(guid);
            RemoveSubAssets(entry, includeThumbnails: false);

            _pathToGuid.TryRemove(entry.Path, out _);
            _guidToEntry.TryRemove(guid, out _);
            _dependencies.RemoveAsset(guid);

            // Clean main cache file
            string cachePath = GetCachePath(guid);
            if (File.Exists(cachePath))
                try { File.Delete(cachePath); } catch { }
        }

        if (toRemove.Count > 0)
            Runtime.Debug.Log($"Removed {toRemove.Count} stale entries.");
        if (removedCompiled)
            ScriptAssemblyManager.RequestRecompile();
    }

    /// <summary>Reconcile a single asset file against the index: register new assets, flag changed ones
    /// for reimport, and handle GUID collisions/regeneration. Isolated per-file so ScanAssets can skip a
    /// broken file without losing the rest of the scan.</summary>
    private void ScanAssetFile(string file, string relativePath)
    {
        // Determine importer
        string ext = Path.GetExtension(file);
        string importerName = EditorRegistries.GetImporterTypeName(ext);

        // Get default settings from the importer (for new meta files)
        AssetImporter? importer = EditorRegistries.CreateImporterByName(importerName);
        EchoObject? defaultSettings = importer?.DefaultSettings();

        // Read the .meta, or create one if the importer uses one
        MetaFileData meta = ResolveMeta(file, relativePath, importerName, importer, defaultSettings);

        if (_pathToGuid.TryGetValue(relativePath, out Guid existingGuid))
        {
            // Already tracked check if needs reimport
            AssetEntry entry = _guidToEntry[existingGuid];
            long currentTicks = File.GetLastWriteTimeUtc(file).Ticks;

            // Only assets that produce an object have a cache to go missing. A script produces none,
            // so testing for one marks every script dirty on every scan, and reimporting a script asks
            // for a recompile.
            bool cacheMissing = entry.MainAssetTypeName != null && !File.Exists(GetCachePath(existingGuid));

            // An entry whose importer is not registered waits for it: importing it any other way now would replace
            // its cache with the wrong asset. Its ticks are left alone, so a change made meanwhile still reads as one
            // once the importer is there.
            AssetImporter? entryImporter = ImporterOf(entry);
            if (entryImporter == null && !string.IsNullOrEmpty(entry.ImporterType))
            {
                _awaitingImporter = true;
            }
            else
            {
                // Reimport if the file changed, its cache is missing, OR the version of the importer it was imported
                // with was bumped (a new editor build or script change with changed import logic must re-run stale
                // caches). That is the entry's own importer, not its extension's: when nothing changed, an importer
                // that registers as the editor starts reads as the same one, at the same version.
                if (entry.LastModifiedTicks != currentTicks
                    || cacheMissing
                    || (entryImporter != null && entry.ImporterVersion != entryImporter.Version)
                    || AdoptExtensionImporter(entry))
                    entry.NeedsReimport = true;

                // Changed outside the editor, and the watcher hasn't reported it yet (or ever will - it is
                // best-effort). Zero ticks means a failed import cleared them, not that the file changed.
                if (entry.LastModifiedTicks != 0 && entry.LastModifiedTicks != currentTicks)
                    entry.SourceChangedOnDisk = true;
            }

            // Update GUID if meta was regenerated with different GUID
            if (meta.Guid != existingGuid)
            {
                // Every existing reference to this asset (and any of its sub-assets) by the old
                // GUID now silently resolves to null - warn so a lost/corrupted .meta doesn't
                // look like an unrelated mystery bug later.
                Runtime.Debug.LogWarning(
                    $"Asset '{relativePath}' has a new GUID ({existingGuid} -> {meta.Guid}), " +
                    "likely from a regenerated .meta file. Any existing references to the old " +
                    "GUID (including its sub-assets, if any) are now broken.");

                // Clean up old GUID references
                _guidToEntry.TryRemove(existingGuid, out _);
                _pathToGuid.TryRemove(relativePath, out _);
                AssetDatabase.MarkMissing(existingGuid);
                _dependencies.RemoveAsset(existingGuid);

                // Remove old sub-asset index entries
                if (entry.SubAssets != null)
                {
                    foreach (SubAssetEntry sub in entry.SubAssets)
                    {
                        _subAssetIndex.TryRemove(sub.Guid, out _);
                        AssetDatabase.MarkMissing(sub.Guid);
                        _dependencies.RemoveAsset(sub.Guid);
                    }
                }

                // Delete old cache file
                string oldCachePath = GetCachePath(existingGuid);
                if (File.Exists(oldCachePath))
                    try { File.Delete(oldCachePath); } catch { }

                entry.Guid = meta.Guid;
                entry.SubAssets = Array.Empty<SubAssetEntry>();
                _guidToEntry[meta.Guid] = entry;
                _pathToGuid[relativePath] = meta.Guid;
                entry.NeedsReimport = true;
            }
        }
        else if (_guidToEntry.TryGetValue(meta.Guid, out AssetEntry? moved))
        {
            AssetEntry entry = moved;
            string oldPath = entry.Path;
            bool originalStillExists = File.Exists(_project.GetAbsolutePath(oldPath))
                && !oldPath.Equals(relativePath, StringComparison.OrdinalIgnoreCase);

            if (originalStillExists)
            {
                // Two files share a GUID (the asset + its .meta were copied). A GUID must be unique, and
                // whichever file keeps it is what every existing reference in the project resolves to -
                // so the ORIGINAL has to keep it. Picking "whichever the directory walk reached second"
                // gets that backwards half the time, silently retargeting the whole project at the copy.
                // Older file wins, path as the tiebreak, so the outcome doesn't depend on walk order.
                // A locked package's files are never rewritten, so its copy keeps the GUID whatever its age.
                string claimedAbsolute = _project.GetAbsolutePath(oldPath);
                bool claimedLocked = FolderLock.IsLocked(_project, oldPath, out _);
                bool thisLocked = FolderLock.IsLocked(_project, relativePath, out _);
                if (claimedLocked != thisLocked ? claimedLocked : IsOriginalOf(claimedAbsolute, oldPath, file, relativePath))
                {
                    AssignFreshGuid(file, relativePath, importerName, meta);
                }
                else
                {
                    // The file already holding the GUID is the copy - move it off, then let this one take it.
                    MetaFileData displacedMeta = MetaFile.Read(MetaFile.GetMetaPath(claimedAbsolute));
                    AssignFreshGuid(claimedAbsolute, oldPath, entry.ImporterType, displacedMeta);

                    _guidToEntry.TryRemove(meta.Guid, out _);
                    AssetDatabase.MarkMissing(meta.Guid);
                    RemoveSubAssets(entry, includeThumbnails: true);

                    _guidToEntry[meta.Guid] = new AssetEntry
                    {
                        Guid = meta.Guid,
                        Path = relativePath,
                        ImporterType = importerName,
                        ImporterVersion = meta.ImporterVersion,
                        NeedsReimport = true
                    };
                    _pathToGuid[relativePath] = meta.Guid;
                }
            }
            else
            {
                // The original is gone: this is a move/rename - just repoint the entry.
                _pathToGuid.TryRemove(oldPath, out _);
                entry.Path = relativePath;
                _pathToGuid[relativePath] = meta.Guid;
            }
        }
        else
        {
            // New asset
            var entry = new AssetEntry
            {
                Guid = meta.Guid,
                Path = relativePath,
                ImporterType = importerName,
                ImporterVersion = meta.ImporterVersion,
                NeedsReimport = true
            };
            _guidToEntry[meta.Guid] = entry;
            _pathToGuid[relativePath] = meta.Guid;
        }
    }

    /// <summary>Of two files claiming one GUID, whether the first is the original that should keep it.
    /// Creation time decides; identical timestamps fall back to path order so the answer is stable.</summary>
    private static bool IsOriginalOf(string absoluteA, string relativeA, string absoluteB, string relativeB)
    {
        static DateTime Created(string path)
        {
            try { return File.GetCreationTimeUtc(path); }
            catch { return DateTime.MinValue; }
        }

        int byAge = Created(absoluteA).CompareTo(Created(absoluteB));
        return byAge != 0 ? byAge < 0 : string.CompareOrdinal(relativeA, relativeB) < 0;
    }

    /// <summary>
    /// Gets an asset file's identity. A .meta that exists is read. Otherwise the file keeps the GUID it is tracked
    /// under, so a rename, an importer that starts using a .meta or a .meta deleted by mistake keeps it, and a file not
    /// tracked yet gets one from <see cref="NewGuidFor"/>, so every machine gives it the same. A .meta is written only
    /// when the file's importer uses one.
    /// </summary>
    private MetaFileData ResolveMeta(string absolutePath, string relativePath, string importerName, AssetImporter? importer, EchoObject? defaultSettings = null)
    {
        int version = importer?.Version ?? 1;
        if (MetaFile.Exists(absolutePath))
            return MetaFile.EnsureMeta(absolutePath, importerName, version, defaultSettings);

        Guid guid = _pathToGuid.TryGetValue(relativePath, out Guid tracked) ? tracked : NewGuidFor(relativePath);
        var meta = new MetaFileData { Guid = guid, ImporterType = importerName, ImporterVersion = version };

        // An importer that cannot be made is still a real one, so it is not taken to go without a .meta.
        if (importer?.UsesMetaFile != false)
        {
            meta.Settings = defaultSettings;
            MetaFile.Write(MetaFile.GetMetaPath(absolutePath), meta);
        }
        return meta;
    }

    /// <summary>
    /// The GUID for a file that has none yet: the one installing its package gives it, or one derived from its path,
    /// so machines that each find the file without a .meta agree on it. A fresh GUID if another entry already holds it.
    /// </summary>
    private Guid NewGuidFor(string relativePath)
    {
        Guid derived = PackageGuid(relativePath) ?? MetaFile.PathGuid(relativePath);
        return _guidToEntry.ContainsKey(derived) ? Guid.NewGuid() : derived;
    }

    /// <summary>
    /// The GUID installing a package gives one of its files, which a file installed without a .meta gets when it is given
    /// one later, so every machine agrees whichever way it got it. Null for a file outside a package.
    /// </summary>
    private static Guid? PackageGuid(string relativePath)
    {
        if (Project.PackageNameOf(relativePath) is not { } package) return null;
        string inPackage = relativePath[Project.PackagesPrefix.Length..].TrimStart('/', '\\');
        return inPackage.Length > package.Length + 1 ? Packages.PackageFiles.StableGuid(package, inPackage[(package.Length + 1)..]) : null;
    }

    /// <summary>
    /// Moves an entry tracked under an importer that uses no .meta onto the importer its extension has now, such as one
    /// a script registered since. An entry under a real importer keeps it, since that importer may only be missing
    /// until scripts compile. Returns whether the entry moved.
    /// </summary>
    private static bool AdoptExtensionImporter(AssetEntry entry)
    {
        string current = EditorRegistries.GetImporterTypeName(Path.GetExtension(entry.Path));
        if (current == entry.ImporterType || ImporterOf(entry) is not { UsesMetaFile: false }) return false;

        Runtime.Debug.Log($"[AssetDatabase] '{entry.Path}': now imported by {current} instead of {entry.ImporterType}");
        entry.ImporterType = current;
        return true;
    }

    /// <summary>
    /// Whether the importer an entry was last imported with is not registered. It may only be missing until the
    /// project's scripts and packages load, or it may be gone; nothing here can tell which, so such an entry is left as
    /// it is until its importer comes back or the user reimports it.
    /// </summary>
    private static bool HasUnregisteredImporter(AssetEntry entry)
        => !string.IsNullOrEmpty(entry.ImporterType) && ImporterOf(entry) == null;

    /// <summary>
    /// Move a file onto a GUID of its own, rewriting its .meta and registering it. The GUID is the one
    /// <see cref="NewGuidFor"/> gives, so machines that find the same committed copy give it the same one.
    /// </summary>
    private void AssignFreshGuid(string absolutePath, string relativePath, string importerName, MetaFileData meta)
    {
        Guid newGuid = NewGuidFor(relativePath);
        meta.Guid = newGuid;
        MetaFile.Write(MetaFile.GetMetaPath(absolutePath), meta);

        _guidToEntry[newGuid] = new AssetEntry
        {
            Guid = newGuid,
            Path = relativePath,
            ImporterType = importerName,
            ImporterVersion = meta.ImporterVersion,
            NeedsReimport = true
        };
        _pathToGuid[relativePath] = newGuid;
    }

    // ================================================================
    //  Importing
    // ================================================================

    private void ImportDirty()
    {
        var dirty = _guidToEntry.Values.Where(e => e.NeedsReimport).ToList();
        if (dirty.Count == 0) return;

        Runtime.Debug.Log($"Importing {dirty.Count} assets...");
        // Collect successful paths directly RunImport also clears NeedsReimport on failed
        // imports (to avoid retrying every frame), so filtering dirty by !NeedsReimport
        // afterward would include failed imports too and fire OnAssetsImported for them.
        var succeeded = new List<string>();

        int sinceReclaim = 0;

        foreach (AssetEntry? entry in dirty)
        {
            bool ok = RunImport(entry);

            if (entry.SourceChangedOnDisk)
            {
                entry.SourceChangedOnDisk = false;
                DropUndoSteps(entry);
            }

            if (ok)
                succeeded.Add(entry.Path);

            // Importing keeps nothing loaded, but what it allocated on the way lingers until collected.
            // A full collection every few entries bounds peak memory across a big batch without paying
            // for one per asset.
            if (++sinceReclaim >= 5)
            {
                sinceReclaim = 0;
                ReclaimMemory();
            }
        }

        Runtime.Debug.Log($"Import complete: {succeeded.Count}/{dirty.Count} succeeded.");

        if (succeeded.Count > 0)
        {
            IndexVersion++;
            OnAssetsImported?.Invoke([.. succeeded]);
            ReclaimMemory();
        }
    }

    // Importing (especially models/textures) transiently allocates a lot - raw file bytes,
    // per-polygon-vertex mesh unpacking, texture decode buffers - none of which is reachable once
    // disposed, but the CLR doesn't eagerly decommit freed Large Object Heap segments back to the OS
    // on its own. Left alone, a heavy import batch's peak memory (and the page file backing it)
    // lingers for the rest of the session instead of shrinking back down once the garbage is
    // actually collectible. Force a compacting collection to reclaim it immediately instead of
    // waiting on the GC's own heuristics, which are tuned for throughput, not for promptly returning
    // memory after a one-off spike.
    private static void ReclaimMemory()
    {
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    /// <summary>
    /// Imports an entry. <paramref name="requested"/> marks an import the user asked for, which is the only kind that
    /// may move an entry whose importer is not registered onto its extension's importer.
    /// </summary>
    private bool RunImport(AssetEntry entry, bool requested = false)
    {
        // Main thread only. The loader reads cache files from its own thread, which _cacheFileLock keeps apart from the
        // import replacing them.
        bool imported = RunImportCore(entry, requested);

        // Every add and every reimport funnels through here, so this is the one place the shader
        // catalog has to react to a declaration having possibly changed.
        if (IsShaderPath(entry.Path))
            InvalidateShaderMenuPath(entry.Guid);

        // Scripts and plugins ask from their importers; a FodyWeavers.xml has none of its own.
        if (IsWeaverConfig(entry.Path))
            ScriptAssemblyManager.RequestRecompile();

        return imported;
    }

    private bool RunImportCore(AssetEntry entry, bool requested)
    {
        string absolutePath = _project.GetAbsolutePath(entry.Path);
        if (!File.Exists(absolutePath))
        {
            entry.NeedsReimport = false;
            return false;
        }

        // An importer that is not registered may only be missing until the scripts or packages that register it load,
        // so nothing decides on its own that it is gone. The entry keeps its cache and the source's ticks, so the next
        // scan once the importer is there still sees a change made meanwhile.
        if (!requested && HasUnregisteredImporter(entry))
        {
            _awaitingImporter = true;
            Runtime.Debug.Log($"[AssetDatabase] '{entry.Path}': not imported until {entry.ImporterType} is registered");
            entry.NeedsReimport = false;
            return false;
        }

        try
        {
            AdoptExtensionImporter(entry);

            // A reimport the user asked for, of an entry whose importer is not registered: fall back to the
            // extension-based lookup.
            AssetImporter? resolved = EditorRegistries.CreateImporterByName(entry.ImporterType);
            if (resolved == null)
            {
                string ext = Path.GetExtension(entry.Path);
                string freshName = EditorRegistries.GetImporterTypeName(ext);
                if (freshName != entry.ImporterType)
                {
                    Runtime.Debug.Log($"[AssetDatabase] '{entry.Path}': updating stale ImporterType '{entry.ImporterType}' -> '{freshName}'");
                    entry.ImporterType = freshName;
                    resolved = EditorRegistries.CreateImporterByName(freshName);
                }
            }

            AssetImporter importer = resolved ?? new DefaultImporter();
            Runtime.Debug.Log($"[AssetDatabase] Importing '{entry.Path}' via {importer.GetType().Name}");

            // Read settings from .meta, merge with importer defaults for any missing keys
            EchoObject? settings = null;
            string metaPath = MetaFile.GetMetaPath(absolutePath);
            if (File.Exists(metaPath))
            {
                try
                {
                    MetaFileData meta = MetaFile.Read(metaPath);
                    settings = meta.Settings;
                }
                catch { }
            }

            EchoObject? defaults = importer.DefaultSettings();
            if (defaults != null)
            {
                if (settings == null)
                    settings = defaults.Clone();
                else
                    MetaFile.MergeMissingDefaults(settings, defaults);
            }

            // Create context with entry GUID so sub-assets get correct deterministic IDs
            var ctx = new Importers.ImportContext(entry.Guid, absolutePath, settings);
            // Taken before reading, so a change made while the import runs still reads as newer than it.
            long sourceTicks = File.GetLastWriteTimeUtc(absolutePath).Ticks;
            bool success = importer.Import(ctx);

            if (!success || ctx.MainAsset.IsNotValid())
            {
                // Clearing the list alone would strand the sub-assets in the index and their caches on
                // disk, leaving GUIDs that resolve to a parent claiming it has no sub-assets.
                RemoveSubAssets(entry, includeThumbnails: true);
                entry.SubAssets = Array.Empty<SubAssetEntry>();
                entry.NeedsReimport = false;

                // An importer that succeeded without producing an object has still done its whole job,
                // so record it as imported. Left at zero the next scan reads the file as changed, which
                // for a script means asking for a recompile every time anything triggers a scan.
                if (success)
                {
                    entry.LastModifiedTicks = sourceTicks;
                    entry.ImporterVersion = importer.Version;
                }

                return false;
            }

            if (string.IsNullOrEmpty(ctx.MainAsset.Name))
                ctx.MainAsset.Name = Path.GetFileNameWithoutExtension(entry.Path);

            entry.MainAssetType = ctx.MainAsset.GetType();

            // Process sub-assets IDs already assigned by ctx.AddSubAsset. Remember the previous set so
            // sub-assets that disappear this import (renamed/removed) can be cleaned up below.
            HashSet<Guid> previousSubGuids = entry.SubAssets?.Select(s => s.Guid).ToHashSet() ?? [];
            var newSubGuids = new HashSet<Guid>();
            bool cachesWritten = true;

            if (ctx.SubAssets.Count > 0)
            {
                var subEntries = new List<SubAssetEntry>();
                for (int i = 0; i < ctx.SubAssets.Count; i++)
                {
                    Asset sub = ctx.SubAssets[i];
                    if (sub.IsNotValid()) continue;

                    // A sub-asset (e.g. a Sprite) can reference assets of its own - track those under its
                    // own GUID, or a DependenciesOnly build's walk stops at the sub-asset.
                    var subCtx = new DependencySerializationContext();
                    if (!SerializeToCache(sub.AssetID, sub, subCtx))
                        cachesWritten = false;
                    _dependencies.SetDependencies(sub.AssetID, ShippedEdges(subCtx));

                    _subAssetIndex[sub.AssetID] = (entry.Guid, subEntries.Count);
                    newSubGuids.Add(sub.AssetID);

                    subEntries.Add(new SubAssetEntry
                    {
                        Guid = sub.AssetID,
                        Name = sub.Name,
                        Type = sub.GetType(),
                        // Persisted so the graph can be re-seeded on next startup (see Initialize()).
                        Dependencies = [.. subCtx.Dependencies],
                        SoftDependencies = [.. subCtx.SoftDependencies],
                    });
                }
                entry.SubAssets = [.. subEntries];
            }
            else
            {
                entry.SubAssets = Array.Empty<SubAssetEntry>();
            }

            // Drop index entries, cached instances, caches and thumbnails for sub-assets that no
            // longer exist (their derived GUIDs change with their name, so they'd leak otherwise).
            foreach (Guid oldGuid in previousSubGuids)
            {
                if (newSubGuids.Contains(oldGuid)) continue;
                RemoveSubAsset(oldGuid, includeThumbnails: true);
            }

            // Serialize main asset. Whatever the write reaches is a dependency, as well as what the importer reported.
            var mainCtx = new DependencySerializationContext();
            if (!SerializeToCache(entry.Guid, ctx.MainAsset, mainCtx))
                cachesWritten = false;
            mainCtx.Dependencies.UnionWith(ctx.Dependencies);
            mainCtx.SoftDependencies.UnionWith(ctx.SoftDependencies);
            mainCtx.SoftDependencies.ExceptWith(mainCtx.Dependencies);

            // The cache file IS the imported asset - it's what loads later and what a build ships. An
            // import that couldn't write one has produced nothing, so it must not be recorded as done:
            // that would leave the previous cache in place while claiming to be current.
            if (!cachesWritten)
            {
                Runtime.Debug.LogError(
                    $"Import of '{entry.Path}' could not write its cache. Leaving it flagged for reimport.");
                entry.LastModifiedTicks = 0;
                return false;
            }

            // Update timestamps
            entry.LastModifiedTicks = sourceTicks;
            entry.ImporterVersion = importer.Version;
            entry.NeedsReimport = false;

            // Hard and soft edges both ship. Editor edges (prefab links) only drive refreshes.
            entry.Dependencies = [.. mainCtx.Dependencies];
            entry.SoftDependencies = [.. mainCtx.SoftDependencies];
            entry.EditorDependencies = [.. ctx.EditorDependencies];
            _dependencies.SetDependencies(entry.Guid, ShippedEdges(mainCtx));

            // Every object already standing for this file takes the new content, so whatever holds one keeps it.
            RefillFromCache(entry.Guid, entry.MainAssetType);
            foreach (SubAssetEntry sub in entry.SubAssets)
                RefillFromCache(sub.Guid, sub.Type);

            // Queue thumbnail generation (lazy, one per frame) and drop any cached GPU texture for
            // the old content so the next access rebuilds it from the freshly generated thumbnail.
            {
                ThumbnailGenerator.Enqueue(entry.Guid, ctx.MainAsset);
                InvalidateThumbnailTexture(entry.Guid);
            }

            // Only the caches needed the GUIDs. Left on, what the import built would be a second object claiming each one.
            foreach (Asset built in ctx.SubAssets.Append(ctx.MainAsset))
                if (built is { _registered: false }) built.SetIdentity(Guid.Empty, "");

            return true;
        }
        catch (Exception ex)
        {
            Runtime.Debug.LogException($"Import failed for '{entry.Path}'", ex);
            // Keep NeedsReimport true so file changes will trigger a retry.
            // Only clear the timestamp so next scan detects the file as changed.
            entry.LastModifiedTicks = 0;
            return false;
        }
    }

    private static HashSet<Guid> ShippedEdges(DependencySerializationContext context)
    {
        var edges = new HashSet<Guid>(context.Dependencies);
        edges.UnionWith(context.SoftDependencies);
        return edges;
    }

    /// <summary>
    /// Refills the stable object for a GUID from its new cache when it is loaded, brings one that was missing back,
    /// and retires one whose type the import changed.
    /// </summary>
    private void RefillFromCache(Guid guid, Type? type)
    {
        if (!AssetDatabase.TryGetExisting(guid, out Asset stable)) return;

        if (type != null && stable.GetType() != type)
        {
            AssetDatabase.Retire(guid);
            return;
        }
        AssetDatabase.Refill(stable, _refillReason);
    }

    /// <summary>Writes the asset's cache file, reporting whether it actually landed.</summary>
    private bool SerializeToCache(Guid guid, Asset obj, SerializationContext context)
    {
        string cachePath = GetCachePath(guid);
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);

        try
        {
            // With its base type, since a build does not know the type of what it loads.
            EchoObject echo = Serializer.Serialize(typeof(object), obj, context);
            if (echo == null)
            {
                Runtime.Debug.LogError($"Serializing asset {guid} produced nothing.");
                return false;
            }

            // Write to a temp file and rename into place (matching MetaFile.Write) so a
            // crash/power-loss mid-write can't leave a truncated cache file behind.
            string tempPath = cachePath + ".tmp";
            echo.WriteToBinary(new FileInfo(tempPath));
            lock (_cacheFileLock) File.Move(tempPath, cachePath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Runtime.Debug.LogError($"Failed to cache asset {guid}: {ex.Message}");
            return false;
        }
    }

    // ================================================================
    //  Query API
    // ================================================================

    /// <summary> Get the asset entry for a GUID, or null if not tracked. </summary>
    public AssetEntry? GetEntry(Guid guid)
        => _guidToEntry.GetValueOrDefault(guid);

    /// <summary> Get the asset entry for a relative path, or null if not tracked. </summary>
    public AssetEntry? GetEntry(string relativePath)
        => _pathToGuid.TryGetValue(relativePath, out Guid guid) ? _guidToEntry.GetValueOrDefault(guid) : null;

    /// <summary> Resolve a relative path to its asset GUID. Returns Guid.Empty when the path is not tracked. </summary>
    public Guid PathToGuid(string relativePath)
        => _pathToGuid.GetValueOrDefault(relativePath);

    /// <summary> Resolve a GUID to its relative asset path, or null if not tracked. </summary>
    public string? GuidToPath(Guid guid)
        => _guidToEntry.TryGetValue(guid, out AssetEntry? entry) ? entry.Path : null;

    /// <summary>
    /// Resolve a GUID to a file path, including sub-assets (returns the parent asset's path).
    /// </summary>
    public string? GuidToPathIncludingSubAssets(Guid guid)
    {
        // Try main asset first
        if (_guidToEntry.TryGetValue(guid, out AssetEntry? entry))
            return entry.Path;
        // Try sub-asset -> parent
        if (_subAssetIndex.TryGetValue(guid, out (Guid parentGuid, int index) subInfo))
            return _guidToEntry.TryGetValue(subInfo.parentGuid, out AssetEntry? parentEntry) ? parentEntry.Path : null;
        return null;
    }

    /// <summary>If <paramref name="guid"/> is a sub-asset, returns its parent's GUID. False for a
    /// main asset or an unknown GUID.</summary>
    public bool TryGetParentGuid(Guid guid, out Guid parentGuid)
    {
        if (_subAssetIndex.TryGetValue(guid, out (Guid parentGuid, int index) subInfo))
        {
            parentGuid = subInfo.parentGuid;
            return true;
        }
        parentGuid = Guid.Empty;
        return false;
    }

    /// <summary> Enumerate every tracked asset entry. </summary>
    public IEnumerable<AssetEntry> GetAllEntries() => _guidToEntry.Values;

    /// <summary> Find all main asset entries whose type is assignable to T. </summary>
    public IEnumerable<AssetEntry> FindAssetsOfType<T>() where T : EngineObject
        => FindAssetsOfType(typeof(T));

    /// <summary>
    /// Find all assets (main + sub) matching the given type via inheritance.
    /// Returns (Guid, Name, ParentPath) tuples for display.
    /// </summary>
    public IEnumerable<AssetEntry> FindAssetsOfType(Type type)
        => _guidToEntry.Values.Where(e => e.MainAssetType != null && type.IsAssignableFrom(e.MainAssetType));

    /// <summary>
    /// Find all assets AND sub-assets matching the given type.
    /// Includes built-in assets (embedded in runtime).
    /// Returns tuples of (guid, displayName, parentPath, type).
    /// </summary>
    public IEnumerable<(Guid guid, string name, string parentPath, Type assetType)> FindAllOfType(Type type)
    {
        // Built-in assets first
        foreach ((Guid guid, string name, string path, Type type) item in Runtime.BuiltInAssets.FindAllOfType(type))
            yield return item;

        // Main assets
        foreach (AssetEntry entry in _guidToEntry.Values)
        {
            if (entry.MainAssetType != null && type.IsAssignableFrom(entry.MainAssetType))
                yield return (entry.Guid, Path.GetFileNameWithoutExtension(entry.Path), entry.Path, entry.MainAssetType);
        }

        // Sub-assets
        foreach (AssetEntry entry in _guidToEntry.Values)
        {
            if (entry.SubAssets == null) continue;
            foreach (SubAssetEntry sub in entry.SubAssets)
            {
                Type? subType = sub.Type;
                if (subType != null && type.IsAssignableFrom(subType))
                    yield return (sub.Guid, sub.Name, entry.Path, subType);
            }
        }
    }

    /// <summary>Get sub-assets of a parent asset.</summary>
    public SubAssetEntry[] GetSubAssets(Guid parentGuid)
        => _guidToEntry.TryGetValue(parentGuid, out AssetEntry? entry) ? entry.SubAssets : Array.Empty<SubAssetEntry>();

    /// <summary> Get the relative path of every tracked asset. </summary>
    public string[] GetAllAssetPaths()
        => [.. _pathToGuid.Keys];

    // ================================================================
    //  Shader menu paths
    // ================================================================
    // A shader's menu path is the `Shader "Some/Path"` declaration at the top of its own source,
    // which is not something the importer records anywhere. The database reads it directly and
    // keeps it beside the entry index: the built-ins are compiled in and read once, project
    // shaders are re-read whenever they import and are validated against the live entries so a
    // deleted one stops being offered.

    /// <summary>
    /// Menu-path prefix for shaders the engine drives itself (post-process, gizmos, blits) rather
    /// than ones a material would be assigned. Excluded from <see cref="GetShaderCatalog"/> by default.
    /// </summary>
    public const string HiddenShaderPrefix = "Hidden/";

    // Kept apart from the project cache below: these are compiled into the runtime assembly, so
    // they are read once and never invalidated, and crucially they are never subject to the
    // liveness check (they have no asset entry to be live against).
    private readonly Dictionary<Guid, string> _builtInShaderPaths = [];
    private IReadOnlyDictionary<Guid, Runtime.BuiltInAssets.BuiltInEntry>? _builtInShaderPathsOf;

    // Written from the import path and read from the inspector, so this carries its own lock.
    private readonly Dictionary<Guid, string> _projectShaderPaths = [];
    private readonly Lock _shaderMenuLock = new();

    /// <summary>One assignable shader and the menu path it declares.</summary>
    public readonly struct ShaderMenuEntry
    {
        /// <summary>Asset GUID to assign, built-in or project.</summary>
        public Guid Guid { get; init; }
        /// <summary>The declared menu path, e.g. <c>"Default/Cutout/Standard"</c>.</summary>
        public string MenuPath { get; init; }
        /// <summary>True for the shaders embedded in the runtime assembly.</summary>
        public bool IsBuiltIn { get; init; }
    }

    /// <summary>
    /// Every shader the editor can assign, built-in and project, sorted by menu path.
    /// </summary>
    public List<ShaderMenuEntry> GetShaderCatalog(bool includeHidden = false)
    {
        var result = new List<ShaderMenuEntry>();

        lock (_shaderMenuLock)
        {
            SeedBuiltInShaderPaths();

            foreach ((Guid guid, string? path) in _builtInShaderPaths)
            {
                if (!includeHidden && path.StartsWith(HiddenShaderPrefix, StringComparison.Ordinal)) continue;
                result.Add(new ShaderMenuEntry { Guid = guid, MenuPath = path, IsBuiltIn = true });
            }

            // Driven off the live entries rather than the cache, so a shader whose entry has gone
            // stops being offered whether or not its cached path has been pruned yet.
            foreach (AssetEntry entry in _guidToEntry.Values)
            {
                if (!IsShaderPath(entry.Path)) continue;

                string path = GetOrReadProjectShaderPath(entry.Guid, entry.Path);
                if (!includeHidden && path.StartsWith(HiddenShaderPrefix, StringComparison.Ordinal)) continue;
                result.Add(new ShaderMenuEntry { Guid = entry.Guid, MenuPath = path, IsBuiltIn = false });
            }
        }

        result.Sort((a, b) => string.Compare(a.MenuPath, b.MenuPath, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    /// <summary>
    /// The menu path a shader GUID declares, or <paramref name="fallback"/> when it is not a shader
    /// this database knows about.
    /// </summary>
    public string GetShaderMenuPath(Guid guid, string fallback)
    {
        if (guid == Guid.Empty) return fallback;

        lock (_shaderMenuLock)
        {
            SeedBuiltInShaderPaths();
            if (_builtInShaderPaths.TryGetValue(guid, out string? builtIn)) return builtIn;

            if (_guidToEntry.TryGetValue(guid, out AssetEntry? entry) && IsShaderPath(entry.Path))
                return GetOrReadProjectShaderPath(guid, entry.Path);

            // Not a live shader any more (deleted, or never one). Drop whatever was cached so the
            // GUID does not keep reporting a path for an asset that is gone.
            _projectShaderPaths.Remove(guid);
            return fallback;
        }
    }

    private static bool IsShaderPath(string relativePath)
        => relativePath.EndsWith(".shader", StringComparison.OrdinalIgnoreCase);

    private void SeedBuiltInShaderPaths()
    {
        // Packages add shaders after start-up, which makes a new list.
        if (ReferenceEquals(_builtInShaderPathsOf, Runtime.BuiltInAssets.Entries)) return;
        _builtInShaderPathsOf = Runtime.BuiltInAssets.Entries;

        foreach (Runtime.BuiltInAssets.BuiltInEntry entry in _builtInShaderPathsOf.Values)
        {
            if (entry._shaderSource == null) continue;
            string path;
            try
            {
                path = Runtime.Resources.Shader.ReadDeclaredPath(entry._shaderSource())
                       ?? entry.Name;
            }
            catch (Exception ex)
            {
                Runtime.Debug.LogWarning($"Could not read the declared path of built-in shader '{entry.Name}': {ex.Message}");
                path = entry.Name;
            }

            _builtInShaderPaths[entry.Guid] = path;
        }
    }

    /// <summary>
    /// The cached menu path for a project shader, reading it off disk the first time. Import drops
    /// the cached value, so an edited declaration is picked up on the next read.
    /// </summary>
    private string GetOrReadProjectShaderPath(Guid guid, string relativePath)
    {
        if (_projectShaderPaths.TryGetValue(guid, out string? existing)) return existing;

        string path = ReadDeclaredShaderPath(_project.GetAbsolutePath(relativePath))
            ?? Path.GetFileNameWithoutExtension(relativePath);

        _projectShaderPaths[guid] = path;
        return path;
    }

    /// <summary>
    /// Called after a shader is imported so the next catalog read picks up an edited declaration.
    /// </summary>
    private void InvalidateShaderMenuPath(Guid guid)
    {
        lock (_shaderMenuLock)
            _projectShaderPaths.Remove(guid);
    }

    /// <summary>
    /// Reads every tracked shader's declaration and drops cached paths whose asset is gone. Run once
    /// the initial scan and import have settled, so the catalog is warm before anything asks for it.
    /// </summary>
    private void RebuildShaderMenuPaths()
    {
        lock (_shaderMenuLock)
        {
            SeedBuiltInShaderPaths();

            var live = new HashSet<Guid>();
            foreach (AssetEntry entry in _guidToEntry.Values)
            {
                if (!IsShaderPath(entry.Path)) continue;
                live.Add(entry.Guid);
                GetOrReadProjectShaderPath(entry.Guid, entry.Path);
            }

            foreach (Guid guid in _projectShaderPaths.Keys.ToList())
                if (!live.Contains(guid))
                    _projectShaderPaths.Remove(guid);
        }
    }

    // Only the head of the file matters - the declaration sits at the top and a shader can be tens
    // of kilobytes of GLSL below it.
    private static string? ReadDeclaredShaderPath(string absolutePath)
    {
        const int HeadChars = 8 * 1024;
        try
        {
            using var reader = new StreamReader(absolutePath);
            char[] buffer = new char[HeadChars];
            int read = reader.ReadBlock(buffer, 0, HeadChars);
            return Runtime.Resources.Shader.ReadDeclaredPath(new string(buffer, 0, read));
        }
        catch (Exception ex)
        {
            Runtime.Debug.LogWarning($"Could not read shader '{absolutePath}': {ex.Message}");
            return null;
        }
    }

    // ================================================================
    //  Folder / file structure (cached tree the Project Panel reads)
    // ================================================================

    /// <summary>An immediate child folder of some folder, relative to the Assets root.</summary>
    public readonly struct FolderRecord
    {
        public readonly string RelativePath;
        public readonly string Name;
        public FolderRecord(string relativePath, string name) { RelativePath = relativePath; Name = name; }
    }

    /// <summary>An asset file (non-.meta) within a folder, with its cached size and modified time.</summary>
    public readonly struct FileRecord
    {
        public readonly string RelativePath;
        public readonly string Name;
        public readonly long Size;
        public readonly DateTime Modified;
        public FileRecord(string relativePath, string name, long size, DateTime modified)
        { RelativePath = relativePath; Name = name; Size = size; Modified = modified; }
    }

    /// <summary>Immediate subfolders of the given folder (""=Assets root). Served from the cached index.</summary>
    public IReadOnlyList<FolderRecord> GetSubFolders(string folderRelativePath)
    {
        EnsureFolderIndex();
        return _folderIndex.TryGetValue(NormalizePath(folderRelativePath ?? ""), out FolderContents? c)
            ? c.SubFolders : Array.Empty<FolderRecord>();
    }

    /// <summary>Immediate asset files of the given folder (""=Assets root). Served from the cached index.</summary>
    public IReadOnlyList<FileRecord> GetFolderFiles(string folderRelativePath)
    {
        EnsureFolderIndex();
        return _folderIndex.TryGetValue(NormalizePath(folderRelativePath ?? ""), out FolderContents? c)
            ? c.Files : Array.Empty<FileRecord>();
    }

    /// <summary>
    /// Bumped every time the folder/file index is invalidated or an asset is imported, deleted or moved.
    /// Lets views that rebuild a model from the index cache it and rebuild only when this changes.
    /// </summary>
    public int IndexVersion { get; private set; }

    /// <summary>Force the folder/file index to rebuild on next query. Driven by the asset watcher.</summary>
    public void InvalidateFolderIndex()
    {
        _folderIndexDirty = true;
        IndexVersion++;
    }

    private void EnsureFolderIndex()
    {
        if (!_folderIndexDirty) return;
        _folderIndex.Clear();
        _folderIndexDirty = false;

        if (!Directory.Exists(_project.AssetsPath)) return;
        BuildFolderIndex(_project.AssetsPath, "");
        BuildPackagesIndex();
    }

    private void BuildPackagesIndex()
    {
        var root = new FolderContents();
        foreach (string package in _project.PackageFolders())
        {
            string name = Path.GetFileName(package);
            string rel = Project.PackagesPrefix + "/" + name;
            root.SubFolders.Add(new FolderRecord(rel, name));
            BuildFolderIndex(package, rel);
        }
        _folderIndex[Project.PackagesPrefix] = root;
    }

    private void BuildFolderIndex(string absolutePath, string relativePath)
    {
        var contents = new FolderContents();
        try
        {
            foreach (string dir in Directory.EnumerateDirectories(absolutePath))
            {
                string name = Path.GetFileName(dir);
                string childRel = relativePath.Length == 0 ? name : relativePath + "/" + name;
                contents.SubFolders.Add(new FolderRecord(childRel, name));

                // List hidden folders (so the content view can show them under "Show Hidden") but
                // don't descend into them - matches the folder tree's existing '.'-prefix skip and
                // avoids walking large hidden trees like .git.
                if (!name.StartsWith('.'))
                    BuildFolderIndex(dir, childRel);
            }

            foreach (string file in Directory.EnumerateFiles(absolutePath))
            {
                string name = Path.GetFileName(file);
                if (name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;

                string childRel = relativePath.Length == 0 ? name : relativePath + "/" + name;
                long size = 0; DateTime mod = DateTime.MinValue;
                try { var fi = new FileInfo(file); size = fi.Length; mod = fi.LastWriteTimeUtc; } catch { }
                contents.Files.Add(new FileRecord(childRel, name, size, mod));
            }
        }
        catch { }

        _folderIndex[relativePath] = contents;
    }

    /// <summary> Directed dependency graph tracking which assets reference which other assets. </summary>
    public DependencyGraph Dependencies => _dependencies;
    /// <summary> Absolute path to the folder where thumbnail cache files are stored. </summary>
    public string ThumbnailsPath => _project.ThumbnailsPath;
    internal Project Project => _project;

    /// <summary>Loads an asset's cached thumbnail as BC7 compressed blocks.</summary>
    /// <param name="guid">The asset whose thumbnail to load.</param>
    /// <returns>The thumbnail's size in pixels and its BC7 blocks, or <c>null</c> if there is no valid thumbnail.</returns>
    public (int width, int height, byte[] blocks)? LoadThumbnail(Guid guid) => ThumbnailGenerator.LoadThumbnail(guid, _project.ThumbnailsPath, out _);

    /// <summary>
    /// Resolve an asset GUID to its cached GPU thumbnail texture, building it from the on-disk
    /// BC7 cache (<see cref="LoadThumbnail"/>) on first use. Returns null when no thumbnail
    /// exists yet. Shared by every UI that shows asset thumbnails (Project panel, asset pickers,
    /// Terrain layer tiles, etc.) so there's one GPU copy per asset, invalidated automatically
    /// whenever this database reimports or deletes that asset.
    /// </summary>
    public Runtime.Resources.Texture2D? GetThumbnailTexture(Guid guid)
    {
        if (guid == Guid.Empty) return null;

        if (_thumbnailTextures.TryGetValue(guid, out Texture2D? cached))
            return cached;

        (int width, int height, byte[] blocks)? thumb = ThumbnailGenerator.LoadThumbnail(guid, _project.ThumbnailsPath, out bool discarded);
        if (thumb == null)
        {
            // An outdated file (such as one from before thumbnails were BC7) was deleted: make a new one now rather
            // than waiting for the asset to be loaded for some other reason.
            if (discarded && AssetDatabase.Get(guid) is { } asset)
                ThumbnailGenerator.Enqueue(asset.AssetID, asset);
            return null;
        }

        try
        {
            (int w, int h, byte[] blocks) = thumb.Value;
            var tex = new Runtime.Resources.Texture2D((uint)w, (uint)h, Runtime.TextureFormat.BC7) { IsPremultiplied = true };
            tex.SetMipChain([blocks]);
            _thumbnailTextures[guid] = tex;
            return tex;
        }
        catch
        {
            _thumbnailTextures[guid] = null;
            return null;
        }
    }

    /// <summary>Dispose and drop a single cached thumbnail texture so it's rebuilt from disk on next access.</summary>
    public void InvalidateThumbnailTexture(Guid guid)
    {
        if (_thumbnailTextures.TryGetValue(guid, out Texture2D? tex))
        {
            if (tex.IsValid()) tex.Dispose();
            _thumbnailTextures.Remove(guid);
        }
    }

    /// <summary>Dispose and clear every cached thumbnail texture (e.g. after the thumbnail size setting changes).</summary>
    public void ClearThumbnailTextureCache()
    {
        foreach (Texture2D? tex in _thumbnailTextures.Values)
            if (tex.IsValid()) tex.Dispose();
        _thumbnailTextures.Clear();
    }

    // ================================================================
    //  Asset CRUD
    // ================================================================

    /// <summary>
    /// Create a new asset file on disk from an asset built in memory, which becomes that asset's object: whatever
    /// already holds it holds the database asset.
    /// </summary>
    public void CreateAsset(Asset obj, string relativePath)
    {
        relativePath = NormalizePath(relativePath);
        if (!TryResolveAssetPath(relativePath, out string absolutePath) || Refuse(relativePath)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);

        string ext = Path.GetExtension(relativePath);
        string importerName = EditorRegistries.GetImporterTypeName(ext);
        AssetImporter? importer = EditorRegistries.CreateImporterByName(importerName);

        // Serialize to the file (typeof(object) forces $type inclusion)
        EchoObject echo = Serializer.Serialize(typeof(object), obj);
        if (echo != null)
            WriteEcho(echo, absolutePath, importer?.Source ?? EchoSource.None);

        // Create meta with correct importer version
        MetaFileData meta = MetaFile.CreateNew(importerName, importer?.Version ?? 1);
        MetaFile.Write(MetaFile.GetMetaPath(absolutePath), meta);

        // Add to index and import
        var entry = new AssetEntry
        {
            Guid = meta.Guid,
            Path = relativePath,
            ImporterType = importerName,
            NeedsReimport = true
        };
        _guidToEntry[meta.Guid] = entry;
        _pathToGuid[relativePath] = meta.Guid;
        InvalidateFolderIndex();

        RunImport(entry);
        MetadataCache.Save(_project.MetadataDbPath, _guidToEntry.Values);

        AssetDatabase.Register(obj, meta.Guid, relativePath);
        obj.Name = Path.GetFileNameWithoutExtension(relativePath);
    }

    /// <summary>
    /// Import a file that already exists on disk under Assets/ (e.g. a baked lightmap PNG written by
    /// the lightmapper), creating/refreshing its metadata + cache, and return its asset GUID. If the
    /// path is already tracked it's reimported in place (so a re-bake replaces the previous asset).
    /// </summary>
    public Guid ImportFile(string relativePath)
    {
        relativePath = NormalizePath(relativePath);
        if (!TryResolveAssetPath(relativePath, out string absolutePath)) return Guid.Empty;
        if (!File.Exists(absolutePath)) return Guid.Empty;

        string ext = Path.GetExtension(relativePath);
        string importerName = EditorRegistries.GetImporterTypeName(ext);
        AssetImporter? importer = EditorRegistries.CreateImporterByName(importerName);
        MetaFileData meta = ResolveMeta(absolutePath, relativePath, importerName, importer, importer?.DefaultSettings());

        // If we still track this path under a guid that no longer matches the on-disk .meta, the file
        // was replaced out-of-band (e.g. the lightmapper deletes + rewrites its whole folder via the
        // filesystem, bypassing the database, so EnsureMeta minted a fresh guid). The .meta is the
        // authoritative source after a restart, so drop the stale mapping and re-register under
        // meta.Guid. Otherwise the reimport-in-place branch below returns the old guid, which the
        // caller persists (e.g. into the scene's lightmap refs) yet nothing resolves to it on reload.
        if (_pathToGuid.TryGetValue(relativePath, out Guid staleGuid) && staleGuid != meta.Guid)
        {
            AssetDatabase.MarkMissing(staleGuid);
            _guidToEntry.TryRemove(staleGuid, out _);
            _pathToGuid.TryRemove(relativePath, out _);
        }

        // Already tracked at this path -> reimport in place (re-bake replacement).
        if (_pathToGuid.TryGetValue(relativePath, out Guid existingGuid) && _guidToEntry.TryGetValue(existingGuid, out AssetEntry? existing))
        {
            existing.NeedsReimport = true;
            RunImport(existing);
            MetadataCache.Save(_project.MetadataDbPath, _guidToEntry.Values);
            return existing.Guid;
        }

        var entry = new AssetEntry
        {
            Guid = meta.Guid,
            Path = relativePath,
            ImporterType = importerName,
            NeedsReimport = true,
        };
        _guidToEntry[meta.Guid] = entry;
        _pathToGuid[relativePath] = meta.Guid;
        InvalidateFolderIndex();
        RunImport(entry);
        MetadataCache.Save(_project.MetadataDbPath, _guidToEntry.Values);
        return meta.Guid;
    }

    /// <summary>
    /// Write a sub-asset out as a standalone asset in a folder, under its type's Assets/Create extension, and import it. Null, and logged, when its type has no such entry.
    /// </summary>
    public string? ExtractSubAsset(Guid subAsset, string destinationFolder)
    {
        if (AssetDatabase.Load<Asset>(subAsset) is not { IsLoaded: true } asset) return null;

        AssetMenuEntry menuEntry = EditorRegistries.AssetMenuEntries.FirstOrDefault(e => e.Type == asset.GetType());
        if (menuEntry.Type == null)
        {
            Runtime.Debug.LogError($"Can't extract '{asset.Name}': a {asset.GetType().Name} can't be a file of its own.");
            return null;
        }

        destinationFolder = NormalizePath(destinationFolder);
        string fileName = Utils.UniqueNames.ForCopy(
            _project.GetAbsolutePath(destinationFolder),
            Utils.EditorUtils.SafeFileName(asset.Name, "Extracted"),
            menuEntry.Extension);
        string relativePath = destinationFolder.Length == 0 ? fileName : $"{destinationFolder}/{fileName}";
        if (!TryResolveAssetPath(relativePath, out string absolutePath) || Refuse(relativePath)) return null;

        // Written as the root, so in full, with whatever it references kept as references.
        EchoObject echo = Serializer.Serialize(typeof(object), asset);
        WriteEcho(echo, absolutePath, EditorRegistries.GetImporter(menuEntry.Extension)?.Source ?? EchoSource.None);
        ImportFile(relativePath);
        return relativePath;
    }

    /// <summary>Saves an edited sub-asset produced by a non-Echo importer (e.g. an imported model's animation clip).</summary>
    public delegate bool ImportedSubAssetSaver(EditorAssetBackend backend, Asset subAsset, AssetEntry parentEntry);

    private static readonly ConcurrentDictionary<Type, ImportedSubAssetSaver> s_importedSubAssetSavers = new();

    /// <summary>Registers a custom saver for sub-assets of <paramref name="subAssetType"/> whose parent file is non-Echo.</summary>
    public static void RegisterImportedSubAssetSaver(Type subAssetType, ImportedSubAssetSaver saver)
    {
        ArgumentNullException.ThrowIfNull(subAssetType);
        ArgumentNullException.ThrowIfNull(saver);
        s_importedSubAssetSavers[subAssetType] = saver;
    }

    /// <summary>
    /// True when <paramref name="assetId"/> is a sub-asset of <paramref name="subAssetType"/> produced by an importer
    /// whose source file is non-Echo (e.g. <c>.glb</c>, <c>.gltf</c>, <c>.fbx</c>).
    /// </summary>
    public bool TryGetImportedSubAssetParent(Guid assetId, Type subAssetType, out AssetEntry? parentEntry)
    {
        if (_subAssetIndex.TryGetValue(assetId, out (Guid parentGuid, int index) sub)
            && _guidToEntry.TryGetValue(sub.parentGuid, out AssetEntry? parent)
            && (uint)sub.index < (uint)parent.SubAssets.Length
            && parent.SubAssets[sub.index].Type is { } type
            && subAssetType.IsAssignableFrom(type)
            && SourceOf(parent) == EchoSource.None)
        {
            parentEntry = parent;
            return true;
        }
        parentEntry = null;
        return false;
    }

    private bool TryFindImportedSubAssetSaver(Guid assetId, out AssetEntry? parentEntry, out ImportedSubAssetSaver? saver)
    {
        if (_subAssetIndex.TryGetValue(assetId, out (Guid parentGuid, int index) sub)
            && _guidToEntry.TryGetValue(sub.parentGuid, out AssetEntry? parent)
            && (uint)sub.index < (uint)parent.SubAssets.Length
            && parent.SubAssets[sub.index].Type is { } subType
            && SourceOf(parent) == EchoSource.None)
        {
            foreach ((Type registeredType, ImportedSubAssetSaver registeredSaver) in s_importedSubAssetSavers)
            {
                if (registeredType.IsAssignableFrom(subType))
                {
                    parentEntry = parent;
                    saver = registeredSaver;
                    return true;
                }
            }
        }
        parentEntry = null;
        saver = null;
        return false;
    }

    /// <summary>
    /// Updates a sub-asset's <c>Library/</c> cache entry and dependency metadata in place, then refills the live object.
    /// </summary>
    public bool UpdateSubAssetCache(Asset subAsset, AssetEntry parentEntry)
    {
        if (Refuse(parentEntry.Path)) return false;

        var subCtx = new DependencySerializationContext();
        if (!SerializeToCache(subAsset.AssetID, subAsset, subCtx))
            return false;

        _dependencies.SetDependencies(subAsset.AssetID, ShippedEdges(subCtx));
        if (_subAssetIndex.TryGetValue(subAsset.AssetID, out (Guid parentGuid, int index) subInfo) && subInfo.index >= 0 && subInfo.index < parentEntry.SubAssets.Length)
        {
            parentEntry.SubAssets[subInfo.index].Dependencies = [.. subCtx.Dependencies];
            parentEntry.SubAssets[subInfo.index].SoftDependencies = [.. subCtx.SoftDependencies];
        }

        MetadataCache.Save(_project.MetadataDbPath, _guidToEntry.Values);
        AssetDatabase.Refill(subAsset, ReloadReason.Save);
        return true;
    }

    /// <summary>
    /// Re-serialize an in-memory asset back to its source file, or its parent's for a sub-asset. The asset is refilled
    /// from what was written, so everything holding it sees the saved content. False when it could not be saved.
    /// </summary>
    public bool SaveAsset(Asset obj)
    {
        if (!obj.IsFromDatabase) return false;

        if (TryFindImportedSubAssetSaver(obj.AssetID, out AssetEntry? importedParent, out ImportedSubAssetSaver? saver) && importedParent != null && saver != null)
        {
            if (Refuse(importedParent.Path)) return false;
            return saver(this, obj, importedParent);
        }

        Asset owner = TryGetParentGuid(obj.AssetID, out Guid parentGuid) && AssetDatabase.Get(parentGuid) is { } parent ? parent : obj;
        return SerializeForSave(owner) is { } serialized && SaveAsset(owner.AssetID, serialized);
    }

    /// <summary> True, after logging why, when the path is in a locked folder or under Packages: outside every package. </summary>
    public static bool RefusesWrite(string assetPath, bool removal = false)
        => Project.Current is { } project && Refuse(project, NormalizePath(assetPath), removal);

    private bool Refuse(string assetPath, bool removal = false) => Refuse(_project, assetPath, removal);

    private static bool Refuse(Project project, string assetPath, bool removal)
    {
        string reason;
        bool blocked;
        if (project.IsOutsidePackage(assetPath))
        {
            blocked = true;
            reason = "Only the files inside a package can be changed under Packages:.";
        }
        else blocked = removal ? FolderLock.BlocksRemoval(project, assetPath, out reason) : FolderLock.IsLocked(project, assetPath, out reason);
        if (blocked) Runtime.Debug.LogWarning($"Refused a change to '{assetPath}': {reason}");
        return blocked;
    }

    /// <summary>Whether edits to this asset can be saved: its source file, or its parent's, is the asset written by Echo, or a registered imported sub-asset saver handles it.</summary>
    public bool CanSave(Guid assetId)
        => (OwningEntry(assetId) is { } entry && SourceOf(entry) != EchoSource.None && !FolderLock.IsLocked(entry.Path, out _))
        || (TryFindImportedSubAssetSaver(assetId, out AssetEntry? importedParent, out _) && importedParent != null && !FolderLock.IsLocked(importedParent.Path, out _));

    private static EchoSource SourceOf(AssetEntry? entry) => entry != null && ImporterOf(entry) is { } importer ? importer.Source : EchoSource.None;

    // One per importer type, for reading what it declares. Importing makes its own.
    private static readonly ConcurrentDictionary<string, AssetImporter> s_importers = new();

    internal static void ClearImporterCache() => s_importers.Clear();

    /// <summary>The importer an entry was last imported with, or null if it is not registered.</summary>
    private static AssetImporter? ImporterOf(AssetEntry entry)
    {
        if (string.IsNullOrEmpty(entry.ImporterType)) return null;
        if (s_importers.TryGetValue(entry.ImporterType, out AssetImporter? cached)) return cached;

        // Only an importer that was found is kept. The loader asks from its own thread, and one that asks while a
        // reload is rescanning the registries finds nothing, which must not outlast the rescan: the entry would read
        // as waiting for its importer, and not import, until the next reload.
        AssetImporter? importer = EditorRegistries.CreateImporterByName(entry.ImporterType);
        return importer == null ? null : s_importers.GetOrAdd(entry.ImporterType, importer);
    }

    /// <summary>
    /// An asset written the way its source file holds it: the asset itself and the sub-assets it carries in full,
    /// everything else it references by GUID. Null when a sub-asset could not be loaded, since writing it would
    /// replace its data with an empty one.
    /// </summary>
    public EchoObject? SerializeForSave(Asset asset)
    {
        asset.Load();
        if (!asset.IsLoaded)
        {
            Runtime.Debug.LogError($"Not saving '{asset.AssetPath}', it could not be loaded and would be written empty.");
            return null;
        }

        var inline = new HashSet<Asset>(ReferenceEqualityComparer.Instance);
        foreach (SubAssetEntry sub in GetSubAssets(asset.AssetID))
            if (AssetDatabase.TryGetExisting(sub.Guid, out Asset existing))
            {
                existing.Load();
                if (!existing.IsLoaded)
                {
                    Runtime.Debug.LogError($"Not saving '{asset.AssetPath}', its sub-asset '{existing.Name}' could not be loaded and would be written empty.");
                    return null;
                }
                inline.Add(existing);
            }

        return Serializer.Serialize(typeof(object), asset, new DependencySerializationContext { Inline = inline });
    }

    /// <summary>Puts an asset and its sub-assets back to what was last imported, discarding edits made in memory.</summary>
    public void RevertToSaved(Asset asset)
    {
        AssetDatabase.Refill(asset, ReloadReason.Revert);
        foreach (SubAssetEntry sub in GetSubAssets(asset.AssetID))
            if (AssetDatabase.TryGetExisting(sub.Guid, out Asset subAsset))
                AssetDatabase.Refill(subAsset, ReloadReason.Revert);
    }

    /// <summary>
    /// Writes an asset's serialized form over its source file and reimports it, refilling the loaded asset in
    /// place. False, and logged, when the write fails.
    /// </summary>
    public bool SaveAsset(Guid guid, EchoObject serialized)
    {
        if (!_guidToEntry.TryGetValue(guid, out AssetEntry? entry) || Refuse(entry.Path)) return false;

        EchoSource source = SourceOf(entry);
        if (source == EchoSource.None)
        {
            Runtime.Debug.LogError($"Not saving '{entry.Path}', its file is not the asset written by Echo and would be overwritten.");
            return false;
        }

        try
        {
            WriteEcho(serialized, _project.GetAbsolutePath(entry.Path), source);
        }
        catch (Exception ex)
        {
            Runtime.Debug.LogError($"Failed to save '{entry.Path}': {ex.Message}");
            return false;
        }

        Reimport(guid, ReloadReason.Save);
        return true;
    }

    private static void WriteEcho(EchoObject echo, string absolutePath, EchoSource source)
    {
        if (source == EchoSource.Binary) echo.WriteToBinary(new FileInfo(absolutePath));
        else File.WriteAllText(absolutePath, echo.WriteToString());
    }

    /// <summary>
    /// Delete an asset and its .meta file.
    /// </summary>
    public void DeleteAsset(string relativePath)
    {
        relativePath = NormalizePath(relativePath);
        if (Refuse(relativePath, removal: true)) return;
        string absolutePath = _project.GetAbsolutePath(relativePath);

        if (_pathToGuid.TryGetValue(relativePath, out Guid guid))
        {
            // Missing rather than gone, so everything referencing them keeps the GUID and comes back
            // in place if the file is restored.
            AssetEntry? entry = _guidToEntry.TryGetValue(guid, out AssetEntry? e) ? e : null;
            AssetDatabase.MarkMissing(guid);
            ThumbnailGenerator.DeleteThumbnail(guid, _project.ThumbnailsPath);
            InvalidateThumbnailTexture(guid);
            if (entry != null)
                RemoveSubAssets(entry, includeThumbnails: true);

            _guidToEntry.TryRemove(guid, out _);
            _pathToGuid.TryRemove(relativePath, out _);
            _dependencies.RemoveAsset(guid);

            // Clean main cache file
            string cachePath = GetCachePath(guid);
            if (File.Exists(cachePath))
                try { File.Delete(cachePath); } catch { }
        }

        RemoveCacheFile(relativePath);

        // Delete files. The index/dispose state above has already been cleared, so an
        // unhandled exception here (e.g. the file is locked by an external app) would leave
        // the database thinking the asset is gone while it still exists on disk. Catch and
        // warn instead of throwing, matching the best-effort cache/thumbnail cleanup above.
        try
        {
            if (File.Exists(absolutePath))
                File.Delete(absolutePath);
            string metaPath = MetaFile.GetMetaPath(absolutePath);
            if (File.Exists(metaPath))
                File.Delete(metaPath);
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"Failed to delete asset file '{relativePath}': {ex.Message}");
        }

        MetadataCache.Save(_project.MetadataDbPath, _guidToEntry.Values);
        OnAssetsDeleted?.Invoke(new[] { relativePath });
        InvalidateFolderIndex();

        if (AffectsCompilation(relativePath))
            ScriptAssemblyManager.RequestRecompile();
    }

    private void RemoveCacheFile(string relativePath)
    {
        if (_pathToGuid.TryGetValue(relativePath, out Guid guid))
        {
            // Missing rather than gone, so everything referencing them keeps the GUID and comes back
            // in place if the file is restored.
            AssetEntry? entry = _guidToEntry.TryGetValue(guid, out AssetEntry? e) ? e : null;
            AssetDatabase.MarkMissing(guid);
            ThumbnailGenerator.DeleteThumbnail(guid, _project.ThumbnailsPath);
            InvalidateThumbnailTexture(guid);
            if (entry != null)
                RemoveSubAssets(entry, includeThumbnails: true);

            _guidToEntry.TryRemove(guid, out _);
            _pathToGuid.TryRemove(relativePath, out _);
            _dependencies.RemoveAsset(guid);

            // Clean main cache file
            string cachePath = GetCachePath(guid);
            if (File.Exists(cachePath))
                try { File.Delete(cachePath); } catch { }
        }
    }

    /// <summary>
    /// Delete an folder, it's assets, and its .meta files.
    /// </summary>
    public void DeleteAssetFolder(string relativePath)
    {
        relativePath = NormalizePath(relativePath);
        if (Refuse(relativePath, removal: true)) return;
        string absolutePath = _project.GetAbsolutePath(relativePath);
        string prefix = relativePath + "/";
        var toDelete = GetAllAssetPaths()
            .Where(p => p.Equals(relativePath, StringComparison.OrdinalIgnoreCase)
                        || p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToList();

        bool affectsCompilation = false;
        foreach (string? path in toDelete)
        {
            if (!affectsCompilation && AffectsCompilation(path))
                affectsCompilation = true;
            RemoveCacheFile(path);
        }

        try
        {
            if (Directory.Exists(absolutePath))
                Directory.Delete(absolutePath, true);
            string metaPath = MetaFile.GetMetaPath(absolutePath);
            if (File.Exists(metaPath))
                File.Delete(metaPath);
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"Failed to delete asset folder '{relativePath}': {ex.Message}");
        }

        MetadataCache.Save(_project.MetadataDbPath, _guidToEntry.Values);
        OnAssetsDeleted?.Invoke(new[] { relativePath });
        OnAssetsDeleted?.Invoke(toDelete.ToArray());
        InvalidateFolderIndex();

        if (affectsCompilation)
            ScriptAssemblyManager.RequestRecompile();
    }

    /// <summary>
    /// True for files whose path feeds script compilation: sources, assembly definitions (they own
    /// scripts by folder) and managed plugins. Moving one changes the generated csproj and which
    /// assembly a script lands in, so it has to recompile even though no file content changed.
    /// </summary>
    private static bool AffectsCompilation(string path)
    {
        string ext = Path.GetExtension(path);
        string name = Path.GetFileName(path);
        // A package's package.json decides whether its scripts compile at all.
        return ext.Equals(".cs", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(AssemblyDefinitionDatabase.Extension, StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)
            || IsWeaverConfig(path)
            || name.Equals(Packages.PackageDescriptor.FileName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWeaverConfig(string assetPath)
        => Path.GetFileName(assetPath).Equals(Packages.Weaving.FodyWeaver.ConfigFile, StringComparison.OrdinalIgnoreCase);

    private static bool ContainsCompilationInput(string directory)
    {
        try { return Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Any(AffectsCompilation); }
        catch { return false; }
    }

    /// <summary>
    /// Move/rename an asset. The GUID stays the same.
    /// </summary>
    public bool MoveAsset(string oldRelativePath, string newRelativePath)
    {
        oldRelativePath = NormalizePath(oldRelativePath);
        newRelativePath = NormalizePath(newRelativePath);
        if (!TryResolveAssetPath(oldRelativePath, out string oldAbsolute)) return false;
        if (!TryResolveAssetPath(newRelativePath, out string newAbsolute)) return false;
        if (Refuse(oldRelativePath, removal: true) || Refuse(newRelativePath)) return false;

        if (!File.Exists(oldAbsolute)) return false;

        // On a case-insensitive filesystem, a case-only rename's target path File.Exists-matches the
        // source file itself - that's not a collision with a different file.
        bool isCaseOnlyRename = string.Equals(oldRelativePath, newRelativePath, StringComparison.OrdinalIgnoreCase);

        if (!isCaseOnlyRename && File.Exists(newAbsolute))
        {
            Runtime.Debug.LogWarning($"Cannot rename: a file already exists at '{newRelativePath}'.");
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(newAbsolute)!);

        // Move asset file + .meta atomically (with rollback on failure)
        string oldMeta = MetaFile.GetMetaPath(oldAbsolute);
        string newMeta = MetaFile.GetMetaPath(newAbsolute);
        bool assetMoved = false;

        try
        {
            File.Move(oldAbsolute, newAbsolute);
            assetMoved = true;

            if (File.Exists(oldMeta))
                File.Move(oldMeta, newMeta);
        }
        catch (Exception ex)
        {
            // Rollback: if asset moved but meta didn't, move asset back
            if (assetMoved && File.Exists(newAbsolute) && !File.Exists(oldAbsolute))
            {
                try { File.Move(newAbsolute, oldAbsolute); }
                catch { /* best effort rollback */ }
            }
            Runtime.Debug.LogError($"Failed to move asset '{oldRelativePath}' -> '{newRelativePath}': {ex.Message}");
            return false;
        }

        // Update index
        if (_pathToGuid.TryGetValue(oldRelativePath, out Guid guid))
        {
            _pathToGuid.TryRemove(oldRelativePath, out _);
            _pathToGuid[newRelativePath] = guid;
            _guidToEntry[guid].Path = newRelativePath;
            UpdateAssetPaths(_guidToEntry[guid]);
        }

        MetadataCache.Save(_project.MetadataDbPath, _guidToEntry.Values);
        OnAssetMoved?.Invoke(oldRelativePath, newRelativePath);
        InvalidateFolderIndex();

        if (AffectsCompilation(oldRelativePath) || AffectsCompilation(newRelativePath))
            ScriptAssemblyManager.RequestRecompile();
        return true;
    }

    /// <summary>
    /// Move a folder and everything inside it. GUIDs are preserved the metadata index is
    /// remapped in-place, and <see cref="OnAssetMoved"/> fires for every relocated file.
    /// </summary>
    public bool MoveFolder(string oldRelativeFolder, string newRelativeFolder)
    {
        oldRelativeFolder = NormalizePath(oldRelativeFolder);
        newRelativeFolder = NormalizePath(newRelativeFolder);
        if (oldRelativeFolder == newRelativeFolder) return true;

        if (!TryResolveAssetPath(oldRelativeFolder, out string oldAbs)) return false;
        if (!TryResolveAssetPath(newRelativeFolder, out string newAbs)) return false;
        if (Refuse(oldRelativeFolder, removal: true) || Refuse(newRelativeFolder)) return false;

        if (!Directory.Exists(oldAbs)) return false;
        if (Directory.Exists(newAbs) || File.Exists(newAbs))
        {
            Runtime.Debug.LogWarning($"Cannot move folder: '{newRelativeFolder}' already exists.");
            return false;
        }

        // Guard against moving a folder into itself or a descendant that would delete the
        // parent while its children were still mid-copy on Windows.
        string oldWithSlash = oldRelativeFolder + "/";
        if (newRelativeFolder.Equals(oldRelativeFolder, StringComparison.OrdinalIgnoreCase)
            || newRelativeFolder.StartsWith(oldWithSlash, StringComparison.OrdinalIgnoreCase))
        {
            Runtime.Debug.LogWarning($"Cannot move folder '{oldRelativeFolder}' into itself.");
            return false;
        }

        // Snapshot the set of tracked paths inside the folder before the move the files on
        // disk move atomically via Directory.Move, but the in-memory index needs per-entry
        // path rewrites afterward.
        var toRemap = new List<(string oldPath, string newPath, Guid guid)>();
        foreach (KeyValuePair<string, Guid> kv in _pathToGuid)
        {
            string p = kv.Key;
            if (p.Equals(oldRelativeFolder, StringComparison.OrdinalIgnoreCase)
                || p.StartsWith(oldWithSlash, StringComparison.OrdinalIgnoreCase))
            {
                string suffix = p.Substring(oldRelativeFolder.Length);
                string newPath = newRelativeFolder + suffix;
                toRemap.Add((p, newPath, kv.Value));
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(newAbs)!);

        // The folder's .meta sits beside it, not inside, so it has to move on its own.
        string oldMeta = MetaFile.GetMetaPath(oldAbs);
        string newMeta = MetaFile.GetMetaPath(newAbs);
        bool folderMoved = false;

        try
        {
            Directory.Move(oldAbs, newAbs);
            folderMoved = true;

            // Nothing exists at the new path, so a .meta already there is an orphan and can be replaced.
            if (File.Exists(oldMeta))
                File.Move(oldMeta, newMeta, overwrite: true);
        }
        catch (Exception ex)
        {
            if (folderMoved && Directory.Exists(newAbs) && !Directory.Exists(oldAbs))
            {
                try { Directory.Move(newAbs, oldAbs); }
                catch { /* best effort rollback */ }
            }
            Runtime.Debug.LogError($"Failed to move folder '{oldRelativeFolder}' -> '{newRelativeFolder}': {ex.Message}");
            return false;
        }

        bool recompile = false;
        foreach ((string? oldPath, string? newPath, Guid guid) in toRemap)
        {
            recompile |= AffectsCompilation(oldPath);
            _pathToGuid.TryRemove(oldPath, out _);
            _pathToGuid[newPath] = guid;
            if (_guidToEntry.TryGetValue(guid, out AssetEntry? entry))
            {
                entry.Path = newPath;
                UpdateAssetPaths(entry);
            }

            OnAssetMoved?.Invoke(oldPath, newPath);
        }

        MetadataCache.Save(_project.MetadataDbPath, _guidToEntry.Values);
        InvalidateFolderIndex();

        if (recompile)
            ScriptAssemblyManager.RequestRecompile();
        return true;
    }

    /// <summary>
    /// Move files and folders into a folder, keeping their GUIDs. A name already taken there gets a " (N)" suffix, and a folder is never moved into itself. Returns where each one now lives, including any already in the folder.
    /// </summary>
    public List<string> MoveAssets(IReadOnlyList<string> sourcePaths, string destinationFolder)
    {
        var moved = new List<string>();

        destinationFolder = NormalizePath(destinationFolder);
        string destinationAbsolute = _project.GetAbsolutePath(destinationFolder);
        if (!Directory.Exists(destinationAbsolute) || Refuse(destinationFolder)) return moved;

        int movedCount = 0;
        foreach (string rawSource in sourcePaths)
        {
            if (string.IsNullOrEmpty(rawSource)) continue;
            string source = NormalizePath(rawSource);
            string sourceName = Path.GetFileName(source);
            string sourceFolder = Path.GetDirectoryName(source)?.Replace('\\', '/') ?? "";
            if (Refuse(source, removal: true)) continue;

            if (sourceFolder.Equals(destinationFolder, StringComparison.OrdinalIgnoreCase))
            {
                moved.Add(source);
                continue;
            }

            string sourceAbsolute = _project.GetAbsolutePath(source);
            bool isFolder = Directory.Exists(sourceAbsolute) && !File.Exists(sourceAbsolute);
            if (!isFolder && !File.Exists(sourceAbsolute)) continue;

            // Moving a folder into itself or a descendant would delete it mid-move
            if (isFolder
                && (destinationFolder.Equals(source, StringComparison.OrdinalIgnoreCase)
                    || destinationFolder.StartsWith(source + "/", StringComparison.OrdinalIgnoreCase)))
            {
                Runtime.Debug.LogWarning($"Skipped: can't move folder '{source}' into itself.");
                continue;
            }

            string unique = Utils.UniqueNames.ForFile(destinationAbsolute,
                isFolder ? sourceName : Path.GetFileNameWithoutExtension(sourceName),
                isFolder ? "" : Path.GetExtension(sourceName));
            string newPath = destinationFolder.Length == 0 ? unique : destinationFolder + "/" + unique;
            if (isFolder ? MoveFolder(source, newPath) : MoveAsset(source, newPath))
            {
                moved.Add(newPath);
                movedCount++;
            }
        }

        if (movedCount > 0)
            Runtime.Debug.Log($"Moved {movedCount} item(s) to '{(destinationFolder.Length == 0 ? "Assets" : destinationFolder)}'.");

        return moved;
    }

    /// <summary>
    /// Copy files and folders into folders under fresh GUIDs, each keeping its import settings and what it references, then import the whole batch together so a copied model finds its copied textures. A loaded asset that Echo writes is copied as it is in memory, unsaved edits included. Returns the new paths, skipping what could not be copied.
    /// </summary>
    public List<string> CopyAssets(IReadOnlyList<(string SourcePath, string DestinationFolder)> copies)
    {
        var copied = new List<string>();
        var files = new List<string>();

        // One at a time, so two sources with the same name in a batch can't claim the same name
        foreach ((string rawSource, string rawFolder) in copies)
        {
            string source = NormalizePath(rawSource);
            string destinationFolder = NormalizePath(rawFolder);
            if (Refuse(destinationFolder)) continue;
            bool isFolder = Directory.Exists(_project.GetAbsolutePath(source));

            string name = Utils.UniqueNames.ForCopy(
                _project.GetAbsolutePath(destinationFolder),
                isFolder ? Path.GetFileName(source) : Path.GetFileNameWithoutExtension(source),
                isFolder ? "" : Path.GetExtension(source));
            string newPath = destinationFolder.Length == 0 ? name : $"{destinationFolder}/{name}";
            if (CopyOne(source, newPath, files)) copied.Add(newPath);
        }

        ImportCopies(files);
        return copied;
    }

    /// <summary>
    /// Copy one file or folder to an exact path under fresh GUIDs, keeping its import settings and what it references, and import it. False, and logged, when it could not be copied or the path is taken.
    /// </summary>
    public bool CopyAsset(string sourcePath, string destinationPath)
    {
        string destination = NormalizePath(destinationPath);
        if (!TryResolveAssetPath(destination, out string destinationAbsolute) || Refuse(destination)) return false;
        if (File.Exists(destinationAbsolute) || Directory.Exists(destinationAbsolute))
        {
            Runtime.Debug.LogWarning($"Skipped: '{destination}' already exists.");
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destinationAbsolute)!);
        var files = new List<string>();
        bool copied = CopyOne(NormalizePath(sourcePath), destination, files);
        ImportCopies(files);
        return copied;
    }

    private bool CopyOne(string source, string newPath, List<string> files)
    {
        if (!TryResolveAssetPath(source, out string sourceAbsolute) || !TryResolveAssetPath(newPath, out string newAbsolute)) return false;

        bool isFolder = Directory.Exists(sourceAbsolute);
        if (!isFolder && !File.Exists(sourceAbsolute))
        {
            Runtime.Debug.LogWarning($"Skipped: '{source}' no longer exists.");
            return false;
        }

        // Resolved paths, so a "./" or ".." in either can't slip a folder into itself
        if (isFolder && (newAbsolute.Equals(sourceAbsolute, StringComparison.OrdinalIgnoreCase)
                         || newAbsolute.StartsWith(sourceAbsolute + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
        {
            Runtime.Debug.LogWarning($"Skipped: can't copy folder '{source}' into itself.");
            return false;
        }

        try
        {
            if (isFolder) CopyFolder(sourceAbsolute, newAbsolute, files);
            else CopyFile(sourceAbsolute, newAbsolute, files);
            return true;
        }
        catch (Exception ex)
        {
            Runtime.Debug.LogError($"Failed to copy '{source}' to '{newPath}': {ex.Message}");
            return false;
        }
    }

    // Every file is registered before any is imported, so a copied model finds its copied textures
    private void ImportCopies(List<string> files)
    {
        var toImport = new List<AssetEntry>();
        foreach (string file in files)
        {
            try { RegisterFileChange(file, ToRelativePath(file), toImport); }
            catch (Exception ex) { Runtime.Debug.LogError($"Failed to register copy '{file}': {ex.Message}"); }
        }

        ImportRegistered(toImport, []);
        InvalidateFolderIndex();
    }

    private void CopyFile(string sourceAbsolute, string destinationAbsolute, List<string> files)
    {
        AssetEntry? entry = GetEntry(ToRelativePath(sourceAbsolute));
        EchoSource source = SourceOf(entry);

        if (entry != null && source != EchoSource.None
            && AssetDatabase.TryGetExisting(entry.Guid, out Asset loaded) && loaded.IsLoaded
            && SerializeForSave(loaded) is { } echo)
            WriteEcho(echo, destinationAbsolute, source);
        else
            File.Copy(sourceAbsolute, destinationAbsolute);
        files.Add(destinationAbsolute);

        string sourceMeta = MetaFile.GetMetaPath(sourceAbsolute);
        if (File.Exists(sourceMeta) && EditorRegistries.UsesMetaFile(Path.GetExtension(destinationAbsolute)))
        {
            MetaFileData meta = MetaFile.Read(sourceMeta);
            meta.Guid = Guid.NewGuid();
            MetaFile.Write(MetaFile.GetMetaPath(destinationAbsolute), meta);
        }
    }

    private void CopyFolder(string sourceAbsolute, string destinationAbsolute, List<string> files)
    {
        Directory.CreateDirectory(destinationAbsolute);

        foreach (string file in Directory.EnumerateFiles(sourceAbsolute))
        {
            string fileName = Path.GetFileName(file);
            if (fileName.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) || fileName.StartsWith('.')) continue;

            CopyFile(file, Path.Combine(destinationAbsolute, fileName), files);
        }

        foreach (string directory in Directory.EnumerateDirectories(sourceAbsolute))
        {
            string directoryName = Path.GetFileName(directory);
            if (directoryName.StartsWith('.')) continue;
            // Junctions and symlinks can cycle back into an ancestor
            if (FileLinks.IsLinkedFolder(directory)) continue;

            CopyFolder(directory, Path.Combine(destinationAbsolute, directoryName), files);
        }
    }

    /// <summary>
    /// Reimport an asset by GUID: clear thumbnails, run the importer, which refills every loaded object from it, and
    /// regenerate thumbnails. An asset whose importer is not registered, such as one a script that has not compiled
    /// registers, is left as it is.
    /// </summary>
    /// <param name="guid">The asset to reimport.</param>
    public void Reimport(Guid guid) => Reimport(guid, ReloadReason.Reimport, replaceMissingImporter: false);

    /// <summary>
    /// Reimport an asset by GUID, as <see cref="Reimport(Guid)"/> does, but always import it: an asset whose importer
    /// is not registered moves onto the importer its extension maps to. Only a reimport the user asks for should do
    /// that, since the importer may only be missing until the project's scripts compile.
    /// </summary>
    /// <param name="guid">The asset to reimport.</param>
    public void ForceReimport(Guid guid) => Reimport(guid, ReloadReason.Reimport, replaceMissingImporter: true);

    /// <summary>Reimports an asset, reporting the refill of its loaded objects with the given reason.</summary>
    private void Reimport(Guid guid, ReloadReason reason, bool replaceMissingImporter = false)
    {
        if (_guidToEntry.TryGetValue(guid, out AssetEntry? entry))
        {
            // Clear old thumbnails and invalidate the cached GPU texture
            ThumbnailGenerator.DeleteThumbnail(guid, _project.ThumbnailsPath);
            InvalidateThumbnailTexture(guid);
            if (entry.SubAssets != null)
                foreach (SubAssetEntry sub in entry.SubAssets)
                {
                    ThumbnailGenerator.DeleteThumbnail(sub.Guid, _project.ThumbnailsPath);
                    InvalidateThumbnailTexture(sub.Guid);
                }

            entry.NeedsReimport = true;
            _refillReason = reason;
            try { RunImport(entry, requested: replaceMissingImporter); }
            finally { _refillReason = ReloadReason.Reimport; }
            MetadataCache.Save(_project.MetadataDbPath, _guidToEntry.Values);
            IndexVersion++;
            OnAssetsImported?.Invoke([entry.Path]);

            // Sub-asset thumbnails regenerate from their objects. One not loaded now is queued when it next loads.
            foreach (SubAssetEntry sub in entry.SubAssets)
                if (AssetDatabase.TryGetExisting(sub.Guid, out Asset subAsset) && subAsset.IsLoaded)
                    ThumbnailGenerator.Enqueue(sub.Guid, subAsset);
        }
    }

    // What a refill during the running import is reported as: a save is a reimport the user asked for by saving.
    private ReloadReason _refillReason = ReloadReason.Reimport;

    // ================================================================
    //  File Watching (per-frame update)
    // ================================================================

    /// <summary>Import a newly created or modified file, tracking it if it isn't already.</summary>
    /// <summary>
    /// Give a changed file its .meta and its entry, and queue it for import. Registration only:
    /// an importer that resolves a sibling by path (a model looking up its textures) must find every
    /// file in the batch already tracked, whatever order the watcher delivered the events in.
    /// </summary>
    private void RegisterFileChange(string absolutePath, string relativePath, List<AssetEntry> toImport)
    {
        string ext = Path.GetExtension(absolutePath);
        string importerName = EditorRegistries.GetImporterTypeName(ext);
        AssetImporter? importer = EditorRegistries.CreateImporterByName(importerName);
        MetaFileData meta = ResolveMeta(absolutePath, relativePath, importerName, importer, importer?.DefaultSettings());

        if (_guidToEntry.TryGetValue(meta.Guid, out AssetEntry? existingEntry))
        {
            existingEntry.NeedsReimport = true;
        }
        else
        {
            existingEntry = new AssetEntry
            {
                Guid = meta.Guid,
                Path = relativePath,
                ImporterType = importerName,
                NeedsReimport = true
            };
            _guidToEntry[meta.Guid] = existingEntry;
            _pathToGuid[relativePath] = meta.Guid;
        }

        if (!toImport.Contains(existingEntry))
            toImport.Add(existingEntry);
    }

    /// <summary>Import a file that was registered earlier in this batch. The import refills whatever is loaded from it.</summary>
    private void ImportRegisteredChange(AssetEntry entry, List<string> imported)
    {
        RunImport(entry);
        imported.Add(entry.Path);
        entry.SourceChangedOnDisk = false;
        DropUndoSteps(entry);
    }

    /// <summary>
    /// Forget the undo steps of an asset and its sub-assets after its file changed outside the editor,
    /// since undoing an earlier edit would refill the old state over the change.
    /// </summary>
    private static void DropUndoSteps(AssetEntry entry)
    {
        Core.Undo.DropAsset(entry.Guid);
        if (entry.SubAssets != null)
            foreach (SubAssetEntry sub in entry.SubAssets) Core.Undo.DropAsset(sub.Guid);
    }

    /// <param name="force">Drain the watcher immediately instead of waiting out its debounce window.</param>
    public void ProcessFileChanges(bool force = false)
    {
        if (_watcher == null) return;

        List<FileEvent> events = _watcher.DrainEvents(force);
        if (events.Count == 0) return;

        var deleted = new List<string>();
        var toImport = new List<AssetEntry>();

        // Two passes, matching what startup already does (ScanAssets before ImportDirty). Registering
        // the whole batch first means a file's importer sees every other file in the batch as a
        // tracked asset it can reference, instead of depending on which watcher event arrived first.
        foreach (FileEvent evt in events)
        {
            // One bad file (unreadable .meta, broken importer) must not drop the rest of this batch of
            // events on the floor - those changes would never be seen again until a full rescan.
            try { ProcessFileEvent(evt, toImport, deleted); }
            catch (Exception ex) { Runtime.Debug.LogError($"Failed to process change to '{evt.Path}': {ex.Message}"); }
        }

        ImportRegistered(toImport, deleted);
    }

    private void ImportRegistered(List<AssetEntry> toImport, List<string> deleted)
    {
        var imported = new List<string>();

        foreach (AssetEntry entry in toImport)
        {
            try { ImportRegisteredChange(entry, imported); }
            catch (Exception ex) { Runtime.Debug.LogError($"Failed to import '{entry.Path}': {ex.Message}"); }
        }

        if (imported.Count > 0 || deleted.Count > 0)
        {
            MetadataCache.Save(_project.MetadataDbPath, _guidToEntry.Values);
            IndexVersion++;
            if (imported.Count > 0) OnAssetsImported?.Invoke([.. imported]);
            if (deleted.Count > 0) OnAssetsDeleted?.Invoke([.. deleted]);
        }
    }

    // Files straight under Packages/ (manifest, lock, exported .prowlpackage) are not assets.
    private bool IsInsideAssetFolder(string absolutePath, string assetPath)
    {
        if (!Project.IsPackagePath(assetPath)) return true;
        string? folder = Path.GetDirectoryName(Path.GetRelativePath(_project.PackagesPath, absolutePath));
        if (string.IsNullOrEmpty(folder)) return false;
        string package = Path.Combine(_project.PackagesPath, folder.Split(Path.DirectorySeparatorChar)[0]);
        return Project.IsPackageFolder(package) || !Directory.Exists(package);
    }

    internal void ProcessFileEvent(FileEvent evt, List<AssetEntry> toImport, List<string> deleted)
    {
        // Any change to a real (non-.meta) file or folder can add/remove/rename an entry or
        // change a file's size/date, so the cached folder index the Project Panel reads is stale.
        // .meta files are ours and don't affect the displayed structure.
        if (!evt.Path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
            InvalidateFolderIndex();

        // Skip directory events - folders have no entry or .meta
        if (Directory.Exists(evt.Path))
        {
            // A renamed folder relocates everything under it without any per-file event.
            if (evt.Type == FileEventType.Renamed && ContainsCompilationInput(evt.Path))
                ScriptAssemblyManager.RequestRecompile();
            return;
        }

        if (_project.GetAssetPath(evt.Path) is not { } assetPath) return;
        string relativePath = NormalizePath(assetPath);
        if (Project.IsHidden(relativePath) || !IsInsideAssetFolder(evt.Path, relativePath)) return;

        if (_project.IsEmbedded(evt.Path))
        {
            ScriptAssemblyManager.RequestRecompile();
            return;
        }

        // Skip .meta files we manage them
        if (relativePath.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) return;

        // A file deleted and put back since, as when a package update swaps its folder, is checked as a change.
        FileEventType type = evt.Type == FileEventType.Deleted && File.Exists(evt.Path) ? FileEventType.Modified : evt.Type;
        switch (type)
        {
            // Moved or deleted since, so its own Renamed or Deleted event does the bookkeeping.
            case FileEventType.Created or FileEventType.Modified when !File.Exists(evt.Path):
                break;

            // Already imported as it now is, as after the editor's own save or import.
            case FileEventType.Created or FileEventType.Modified
                when _pathToGuid.TryGetValue(relativePath, out Guid known)
                     && _guidToEntry.TryGetValue(known, out AssetEntry? current)
                     && !current.NeedsReimport && !IsSourceNewerThanImport(current):
                break;

            case FileEventType.Created:
            case FileEventType.Modified:
                RegisterFileChange(evt.Path, relativePath, toImport);
                // Scripts, plugins and assembly definitions ask for it as they import; these files have no importer that does.
                if (Project.IsPackagePath(relativePath) && AffectsCompilation(relativePath) && Path.GetExtension(relativePath).Equals(".json", StringComparison.OrdinalIgnoreCase))
                    ScriptAssemblyManager.RequestRecompile();
                break;

            case FileEventType.Deleted:
                {
                    if (_pathToGuid.TryGetValue(relativePath, out Guid guid))
                    {
                        AssetEntry? deletedEntry = _guidToEntry.GetValueOrDefault(guid);

                        AssetDatabase.MarkMissing(guid);
                        if (deletedEntry != null)
                            RemoveSubAssets(deletedEntry, includeThumbnails: false);

                        _guidToEntry.TryRemove(guid, out _);
                        _pathToGuid.TryRemove(relativePath, out _);
                        _dependencies.RemoveAsset(guid);

                        // Clean main cache file
                        string cachePath = GetCachePath(guid);
                        if (File.Exists(cachePath))
                            try { File.Delete(cachePath); } catch { }

                        deleted.Add(relativePath);

                        if (AffectsCompilation(relativePath))
                            ScriptAssemblyManager.RequestRecompile();
                    }
                    break;
                }

            case FileEventType.Renamed:
                {
                    if (evt.OldPath != null)
                    {
                        string oldRelative = ToRelativePath(evt.OldPath);

                        // A move keeps the file's timestamp and content, so nothing else here asks for a
                        // recompile, yet the csproj still lists the old path and asmdef ownership may
                        // have changed.
                        if (AffectsCompilation(oldRelative) || AffectsCompilation(relativePath))
                            ScriptAssemblyManager.RequestRecompile();

                        if (!_pathToGuid.TryGetValue(oldRelative, out Guid guid))
                        {
                            // The old path was never tracked e.g. the "write-to-temp-then-rename-
                            // into-place" atomic-save pattern collapses Created+Renamed within the
                            // debounce window before the temp file is ever imported. Treat the
                            // destination as a brand-new file instead of silently dropping it until
                            // the next full rescan.
                            RegisterFileChange(evt.Path, relativePath, toImport);
                        }
                        else
                        {
                            _pathToGuid.TryRemove(oldRelative, out _);
                            _pathToGuid[relativePath] = guid;
                            AssetEntry renamedEntry = _guidToEntry[guid];
                            renamedEntry.Path = relativePath;

                            // Move .meta
                            string oldMeta = MetaFile.GetMetaPath(evt.OldPath);
                            string newMeta = MetaFile.GetMetaPath(evt.Path);
                            if (File.Exists(oldMeta) && !File.Exists(newMeta))
                                try { File.Move(oldMeta, newMeta); } catch { }

                            UpdateAssetPaths(renamedEntry);

                            // If extension changed, update importer and trigger reimport
                            string oldExt = Path.GetExtension(evt.OldPath);
                            string newExt = Path.GetExtension(evt.Path);
                            if (!string.Equals(oldExt, newExt, StringComparison.OrdinalIgnoreCase))
                            {
                                string newImporterName = EditorRegistries.GetImporterTypeName(newExt);
                                // A file that had no .meta gets one if its new importer uses one, keeping its GUID.
                                AssetImporter? newImporter = EditorRegistries.CreateImporterByName(newImporterName);
                                try { ResolveMeta(evt.Path, relativePath, newImporterName, newImporter, newImporter?.DefaultSettings()); }
                                catch (Exception ex) { Runtime.Debug.LogError($"Failed to read the .meta of '{relativePath}': {ex.Message}"); }
                                renamedEntry.ImporterType = newImporterName;
                                renamedEntry.NeedsReimport = true;

                                if (!toImport.Contains(renamedEntry))
                                    toImport.Add(renamedEntry);
                            }

                            OnAssetMoved?.Invoke(oldRelative, relativePath);
                        }
                    }
                    break;
                }
        }
    }

    /// <summary>
    /// Reconcile the whole database against what is actually on disk: pending watcher events first, then a
    /// full scan that picks up anything added, removed, or modified since the last import.
    /// <para>
    /// The watcher is best-effort - it debounces, it can drop events on buffer overflow, and it is gated
    /// behind window focus by default - so anything that must not act on stale state calls this first.
    /// Main-thread only, since it imports.
    /// </para>
    /// </summary>
    public void Refresh()
    {
        if (!AssetLoader.IsMainThread)
        {
            Runtime.Debug.LogWarning("AssetDatabase.Refresh must run on the main thread; ignoring.");
            return;
        }
        Reconcile("");
    }

    /// <summary> Imports what changed under an asset path prefix. Entries for files that are gone become missing. </summary>
    public void Reconcile(string assetPathPrefix)
    {
        if (!AssetLoader.IsMainThread) return;

        _watcher?.WatchNewRoots();
        ProcessFileChanges(force: true);
        ScanAssets(NormalizePath(assetPathPrefix));
        ImportDirty();
        MetadataCache.Save(_project.MetadataDbPath, _guidToEntry.Values);
        RefreshResourcesMap();
        InvalidateFolderIndex();
    }

    // ================================================================
    //  Helpers
    // ================================================================

    private string GetCachePath(Guid guid)
        => Path.Combine(_project.CachePath, $"{guid}.asset");

    /// <summary>
    /// The asset exactly as it was imported, straight from the cache, or null when it has never been
    /// cached or cannot be read. This is what the loaded instance was built from.
	///
	/// This was added to allow the Inspectors to track modified assets to show Apply/Revert.
	/// Comparing a live object against it reveals any change made to that object since last import, including ones made outside the
    /// inspector, which nothing else can detect. Like a user mutating a asset directly rather then copying or instantiating it.
    /// </summary>
    public EchoObject? ReadCachedEcho(Guid guid)
    {
        string cachePath = GetCachePath(guid);
        if (!File.Exists(cachePath)) return null;

        try
        {
            return EchoObject.ReadFromBinary(new FileInfo(cachePath));
        }
        catch (Exception ex)
        {
            Runtime.Debug.LogWarning($"Could not read the cached form of {guid}: {ex.Message}");
            return null;
        }
    }

    /// <summary>True when the source file has been written since the entry was last imported, i.e. the
    /// cached import no longer represents what's on disk.</summary>
    private bool IsSourceNewerThanImport(AssetEntry entry)
    {
        string absolutePath = _project.GetAbsolutePath(entry.Path);
        if (!File.Exists(absolutePath)) return false;
        return File.GetLastWriteTimeUtc(absolutePath).Ticks != entry.LastModifiedTicks;
    }

    /// <summary>
    /// Reimport <paramref name="guid"/> if its cache file is missing or its source file has changed since
    /// the last import, and report whether it did. Sub-asset GUIDs resolve to their parent, since only the
    /// parent can be imported.
    /// <para>
    /// The file watcher normally keeps caches current, but it debounces and can miss changes outright
    /// (buffer overflow, a save immediately before the work that reads the cache), and until now nothing
    /// but a full editor restart reconciled that. Anything that reads caches straight off disk rather than
    /// through the asset database - a build, above all - has to check first or it ships whatever the
    /// asset used to be.
    /// </para>
    /// </summary>
    public bool EnsureCacheUpToDate(Guid guid)
    {
        Guid parentGuid = _subAssetIndex.TryGetValue(guid, out (Guid parentGuid, int index) subInfo) ? subInfo.parentGuid : guid;

        AssetEntry? entry = GetEntry(parentGuid);
        if (entry == null) return false;

        bool cacheMissing = !File.Exists(GetCachePath(guid)) || !File.Exists(GetCachePath(parentGuid));
        if (!cacheMissing && !IsSourceNewerThanImport(entry)) return false;

        Core.EditorApplication.RunOnMainThread(() => Reimport(parentGuid));
        return true;
    }

    private void RemoveSubAsset(Guid subGuid, bool includeThumbnails)
    {
        AssetDatabase.MarkMissing(subGuid);
        _subAssetIndex.TryRemove(subGuid, out _);
        _dependencies.RemoveAsset(subGuid);
        if (includeThumbnails)
        {
            ThumbnailGenerator.DeleteThumbnail(subGuid, _project.ThumbnailsPath);
            InvalidateThumbnailTexture(subGuid);
        }
        string subCachePath = GetCachePath(subGuid);
        if (File.Exists(subCachePath))
            try { File.Delete(subCachePath); } catch { }
    }

    private void RemoveSubAssets(AssetEntry entry, bool includeThumbnails)
    {
        if (entry.SubAssets == null) return;
        foreach (SubAssetEntry sub in entry.SubAssets)
            RemoveSubAsset(sub.Guid, includeThumbnails);
    }

    // A rename changes the path and the name of the asset and its sub-assets, loaded or not.
    private static void UpdateAssetPaths(AssetEntry entry)
    {
        if (AssetDatabase.TryGetExisting(entry.Guid, out Asset main))
        {
            main.SetPath(entry.Path);
            main.Name = Path.GetFileNameWithoutExtension(entry.Path);
        }

        foreach (SubAssetEntry sub in entry.SubAssets)
            if (AssetDatabase.TryGetExisting(sub.Guid, out Asset subAsset))
                subAsset.SetPath($"{entry.Path}#{sub.Name}");
    }

    private void RebuildSubAssetIndex()
    {
        _subAssetIndex.Clear();
        foreach (AssetEntry entry in _guidToEntry.Values)
        {
            if (entry.SubAssets == null) continue;
            for (int i = 0; i < entry.SubAssets.Length; i++)
                _subAssetIndex[entry.SubAssets[i].Guid] = (entry.Guid, i);
        }
    }

    /// <summary>Normalize a path to use forward slashes, relative to Assets/, with no trailing slash.</summary>
    public static string NormalizePath(string path)
        => Project.ResolveDots(Project.NormalizePrefix(path.Replace('\\', '/').TrimEnd('/')));

    /// <summary>Resolve a relative path to its absolute form, rejecting any that escape the Assets
    /// folder via ".." segments or a rooted path.</summary>
    private bool TryResolveAssetPath(string relativePath, out string absolutePath)
    {
        string rootFolder = Project.IsPackagePath(relativePath) ? _project.PackagesPath : _project.AssetsPath;
        absolutePath = Path.GetFullPath(_project.GetAbsolutePath(relativePath));
        string root = Path.GetFullPath(rootFolder) + Path.DirectorySeparatorChar;
        string inRoot = Project.IsPackagePath(relativePath) ? relativePath[Project.PackagesPrefix.Length..] : relativePath;
        if (!absolutePath.StartsWith(root, StringComparison.OrdinalIgnoreCase) || inRoot.Contains(':'))
        {
            Runtime.Debug.LogWarning($"Rejected path '{relativePath}': it resolves outside the asset folders.");
            return false;
        }
        return true;
    }

    /// <summary>Get the asset path of an absolute path, normalized. Paths outside both roots come back relative to Assets/.</summary>
    public string ToRelativePath(string absolutePath)
        => NormalizePath(_project.GetAssetPath(absolutePath) ?? Path.GetRelativePath(_project.AssetsPath, absolutePath));

    /// <summary> Dispose the asset watcher, clear thumbnail textures, and unregister this instance from the global AssetDatabase.Current. </summary>
    public void Dispose()
    {
        _watcher?.Dispose();
        _watcher = null;

        _buildPropsWatcher?.Dispose();
        _buildPropsWatcher = null;

        ClearThumbnailTextureCache();
        AssetDatabase.Loaded -= EnqueueThumbnailIfMissing;
        ScriptAssemblyManager.CompileFinished -= OnCompileFinished;
        AssetDatabase.Reloaded -= PrefabUtility.OnAssetReloaded;

        // Clear the global registrations if they still point at this instance, so a torn-down
        // database (e.g. between tests) doesn't leave dangling statics behind.
        if (Instance == this) Instance = null;
        if (AssetDatabase.Backend == this) AssetDatabase.Backend = null;
    }
}
