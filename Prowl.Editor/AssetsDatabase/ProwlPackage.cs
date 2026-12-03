using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using Prowl.Editor.GUI.Popups;
using Prowl.Editor.Packages;
using Prowl.Editor.Projects;
using Prowl.Editor.Thumbnails;
using Prowl.Editor.Utils;
using Prowl.Runtime;

namespace Prowl.Editor;

public class PackageAssetEntry
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    [JsonPropertyName("guid")]
    public string Guid { get; set; } = "";

    [JsonPropertyName("importerType")]
    public string ImporterType { get; set; } = "";

    [JsonPropertyName("fileSize")]
    public long FileSize { get; set; }

    [JsonPropertyName("mainAssetType")]
    public string MainAssetType { get; set; } = "";
}

public class PackageManifest
{
    [JsonPropertyName("engineVersion")]
    public string EngineVersion { get; set; } = "0.0.1";

    [JsonPropertyName("exportDate")]
    public string ExportDate { get; set; } = "";

    [JsonPropertyName("containsProjectSettings")]
    public bool ContainsProjectSettings { get; set; }

    [JsonPropertyName("assets")]
    public List<PackageAssetEntry> Assets { get; set; } = [];

    /// <summary>
    /// Packages installed from a repository whose files the exported assets use but were left out, by name, with where
    /// each is installed from: they're the repository's, so a project that wants them installs the package.
    /// </summary>
    [JsonPropertyName("packages")]
    public Dictionary<string, string> Packages { get; set; } = [];
}

public enum ImportAction
{
    Add,     // GUID not in project - new asset
    Replace, // GUID exists but content differs
    Skip,    // GUID exists and content is identical
    Unavailable, // part of a package the project doesn't have
}

public static partial class ProwlPackage
{
    [GeneratedRegex(@"""uri""\s*:\s*""([^""]+)""")]
    private static partial Regex UriField();

    [AssetDoubleClickHandler(".prowlpackage")]
    private static bool OnDoubleClickPackage(string relativePath, Guid guid)
    {
        Project? project = Project.Current;
        if (project == null) return false;
        string absPath = project.GetAbsolutePath(relativePath);
        if (File.Exists(absPath))
            PackageImportDialog.Open(absPath);
        return true;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Export selected assets (and optionally project settings) into a .prowlpackage ZIP file. Files of a package
    /// installed from a repository are left out and the package named instead (see <see cref="PackageManifest.Packages"/>).
    /// </summary>
    public static void Export(string outputPath, IEnumerable<string> assetRelativePaths, bool includeProjectSettings, bool includeDependencies)
    {
        Project? project = Project.Current ?? throw new InvalidOperationException("No project is open.");
        EditorAssetBackend? db = EditorAssetBackend.Instance ?? throw new InvalidOperationException("Asset database not initialized.");

        var manifest = new PackageManifest
        {
            ExportDate = DateTime.UtcNow.ToString("o"),
            ContainsProjectSettings = includeProjectSettings,
        };

        // The repository's, so not copied: a project that wants them installs the package, and a copy would sit there
        // with the package's GUIDs. Its name and where it's from go in the manifest instead.
        PackageManager? packages = PackageManager.Instance;
        int leftOut = 0;
        bool FromRepository(string assetPath)
        {
            if (packages?.FindContaining(assetPath) is not { } package || !(package.Source == PackageSource.GitHub || package.Orphaned)) return false;
            manifest.Packages[package.Name] = package.Spec;
            return true;
        }

        // Collect all asset paths (including dependencies if requested)
        var allPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>(assetRelativePaths);

        while (queue.Count > 0)
        {
            string path = queue.Dequeue();
            if (!seen.Add(path)) continue;
            if (FromRepository(path)) { leftOut++; continue; }
            allPaths.Add(path);

            if (includeDependencies)
            {
                AssetEntry? entry = db.GetEntry(path);
                if (entry?.Dependencies != null)
                {
                    foreach (Guid depGuid in entry.Dependencies)
                    {
                        // Use GuidToPathIncludingSubAssets so sub-asset dependencies
                        // resolve to their parent asset's file path
                        string? depPath = db.GuidToPathIncludingSubAssets(depGuid);
                        if (depPath != null && !seen.Contains(depPath))
                            queue.Enqueue(depPath);
                    }
                }
            }
        }

        using FileStream stream = File.Create(outputPath);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);

        foreach (string relPath in allPaths)
        {
            string absPath = project.GetAbsolutePath(relPath);
            if (!File.Exists(absPath)) continue;

            AssetEntry? entry = db.GetEntry(relPath);

            // Add asset file
            string zipRelPath = "Assets/" + relPath.Replace('\\', '/');
            archive.CreateEntryFromFile(absPath, zipRelPath);

            // Add .meta file
            string metaPath = MetaFile.GetMetaPath(absPath);
            if (File.Exists(metaPath))
                archive.CreateEntryFromFile(metaPath, zipRelPath + ".meta");

            // Add companion files (.bin for .gltf, .mtl for .obj, etc.)
            foreach (string companion in GetCompanionFiles(absPath))
            {
                if (!File.Exists(companion)) continue;
                string companionRel = project.ToAssetPath(companion);
                if (FromRepository(companionRel)) continue;
                string companionZip = "Assets/" + companionRel;
                // Avoid duplicates (companion might also be a tracked asset)
                if (archive.GetEntry(companionZip) == null)
                    archive.CreateEntryFromFile(companion, companionZip);
            }

            // Add thumbnail (with size header already baked in)
            if (entry != null)
            {
                string thumbPath = ThumbnailGenerator.GetThumbnailPath(entry.Guid, project.ThumbnailsPath);
                if (File.Exists(thumbPath))
                    archive.CreateEntryFromFile(thumbPath, zipRelPath + ".thumb");
            }

            // Add to manifest
            manifest.Assets.Add(new PackageAssetEntry
            {
                Path = relPath.Replace('\\', '/'),
                Guid = entry?.Guid.ToString() ?? "",
                ImporterType = entry?.ImporterType ?? "",
                FileSize = new FileInfo(absPath).Length,
                MainAssetType = entry?.MainAssetTypeName ?? ""
            });
        }

        // Project settings
        if (includeProjectSettings && Directory.Exists(project.ProjectSettingsPath))
        {
            foreach (string settingsFile in Directory.EnumerateFiles(project.ProjectSettingsPath, "*.yaml"))
            {
                string settingsRelPath = Path.GetFileName(settingsFile);
                archive.CreateEntryFromFile(settingsFile, "ProjectSettings/" + settingsRelPath);
            }
        }

        // Write manifest
        string manifestJson = JsonSerializer.Serialize(manifest, JsonOptions);
        ZipArchiveEntry manifestEntry = archive.CreateEntry("manifest.json");
        using (var writer = new StreamWriter(manifestEntry.Open()))
            writer.Write(manifestJson);

        Debug.Log($"[ProwlPackage] Exported {manifest.Assets.Count} assets to '{outputPath}'");
        if (leftOut > 0)
            Debug.LogWarning($"[ProwlPackage] Left out {leftOut} files of packages installed from repositories ({string.Join(", ", manifest.Packages.Keys.Order(StringComparer.Ordinal))}). " +
                "A project importing this needs those packages installed.");
    }

    /// <summary>
    /// Read the manifest from a .prowlpackage file without extracting.
    /// </summary>
    public static PackageManifest? ReadManifest(string packagePath)
    {
        using FileStream stream = File.OpenRead(packagePath);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        return ReadManifest(archive);
    }

    /// <summary>
    /// Read the manifest from an open ZipArchive.
    /// </summary>
    public static PackageManifest? ReadManifest(ZipArchive archive)
    {
        ZipArchiveEntry? entry = archive.GetEntry("manifest.json");
        if (entry == null) return null;

        using var reader = new StreamReader(entry.Open());
        string json = reader.ReadToEnd();
        return JsonSerializer.Deserialize<PackageManifest>(json, JsonOptions);
    }

    /// <summary>
    /// Read a thumbnail from a package. Returns raw .thumb file bytes (with size header).
    /// </summary>
    public static byte[]? ReadThumbnail(ZipArchive archive, string assetRelPath)
    {
        string entryPath = "Assets/" + assetRelPath.Replace('\\', '/') + ".thumb";
        ZipArchiveEntry? entry = archive.GetEntry(entryPath);
        if (entry == null) return null;

        using var ms = new MemoryStream();
        using (Stream entryStream = entry.Open())
            entryStream.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>
    /// Where the assets of one .prowlpackage go in a project. An asset path is the file it names in the project, so a
    /// package's file goes into that package's folder wherever it is (outside Assets, or in Assets/Packages). One of a
    /// package the project doesn't have goes nowhere: a copy would be a second package, with the first one's GUIDs,
    /// hiding it once it's installed. A package the archive carries whole, package.json and all, is the exception: it
    /// goes into the project's Packages folder, as a package of the project's own.
    /// </summary>
    public sealed class ImportTargets
    {
        private readonly Project _project;
        private readonly ZipArchive _archive;
        private readonly HashSet<string> _listed;
        private readonly Dictionary<string, string?> _roots = new(StringComparer.OrdinalIgnoreCase);

        public ImportTargets(Project project, ZipArchive archive)
        {
            _project = project;
            _archive = archive;
            project.PackageFolders.Refresh();
            // Listed but not on disk yet: its restore goes there, so nothing else does.
            _listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try { _listed.UnionWith(ProjectManifest.Load(Path.Combine(project.PackagesPath, "manifest.json")).Dependencies.Keys); }
            catch (Exception) { } // unreadable: the package manager says so, and a folder on disk still counts
        }

        /// <summary>The package an asset path is in (<c>Packages/&lt;name&gt;/…</c>), or null.</summary>
        public static string? PackageOf(string assetPath)
        {
            string path = assetPath.Replace('\\', '/');
            const string prefix = PackageFolders.FolderName + "/";
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
            int slash = path.IndexOf('/', prefix.Length);
            return slash > prefix.Length ? path[prefix.Length..slash] : null;
        }

        /// <summary>Whether the project has the package called <paramref name="name"/> on disk.</summary>
        public bool Has(string name)
            => _project.PackageFolders.IsOutside(name) || Directory.Exists(Path.Combine(_project.AssetPackagesPath, name));

        /// <summary>
        /// Where an asset of the archive is written, as its asset path in the project and that file: over the project's
        /// asset with its GUID, wherever that is now (a second file with the GUID would clash with it), or else at the
        /// path it was exported from. Null when that is in a package the project doesn't have.
        /// </summary>
        public (string AssetPath, string File)? Destination(PackageAssetEntry asset)
            => Existing(asset) ?? (FileOf(asset.Path) is { } file ? (asset.Path.Replace('\\', '/'), file) : null);

        /// <summary>The project's asset with <paramref name="asset"/>'s GUID, as its asset path and file, or null when it has none on disk.</summary>
        public (string AssetPath, string File)? Existing(PackageAssetEntry asset)
        {
            if (!EditorUtils.TryParseNonEmptyGuid(asset.Guid, out Guid guid) || EditorAssetBackend.Instance?.GetEntry(guid) is not { } entry) return null;
            string file = _project.GetAbsolutePath(entry.Path);
            return File.Exists(file) ? (entry.Path, file) : null;
        }

        /// <summary>The file an asset path of the archive is written to, or null when it's part of a package the project doesn't have.</summary>
        public string? FileOf(string assetPath)
        {
            assetPath = assetPath.Replace('\\', '/');
            if (PackageOf(assetPath) is not { } name) return _project.GetAbsolutePath(assetPath);
            if (!_roots.TryGetValue(name, out string? root)) _roots[name] = root = RootOf(name);
            return root == null ? null : Path.Combine(root, assetPath[(PackageFolders.FolderName.Length + 1)..].Replace('/', Path.DirectorySeparatorChar));
        }

        // The folder a package's files go under (the folder holding the package folders), or null for none.
        private string? RootOf(string name)
        {
            if (Has(name)) return _project.PackageFolders.IsOutside(name) ? _project.PackagesPath : _project.AssetPackagesPath;
            if (_listed.Contains(name) || Directory.Exists(Path.Combine(_project.PackagesPath, name))) return null;
            string descriptor = $"Assets/{PackageFolders.FolderName}/{name}/{PackageDescriptor.FileName}";
            return _archive.Entries.Any(e => e.FullName.Replace('\\', '/').Equals(descriptor, StringComparison.OrdinalIgnoreCase)) ? _project.PackagesPath : null;
        }
    }

    /// <summary>
    /// Extract a single asset (file + .meta) from a package into the project, where <paramref name="targets"/> puts it
    /// (see <see cref="ImportTargets.Destination"/>). Creates directories as needed. Returns true on success; false for
    /// one that goes nowhere or may not be written.
    /// </summary>
    public static bool ExtractAsset(ZipArchive archive, PackageAssetEntry asset, ImportTargets targets)
    {
        string zipAssetPath = "Assets/" + asset.Path.Replace('\\', '/');
        string zipMetaPath = zipAssetPath + ".meta";

        ZipArchiveEntry? assetEntry = archive.GetEntry(zipAssetPath);
        if (assetEntry == null) return false;
        if (targets.Destination(asset) is not (string destAssetPath, string destFile)) return false;
        // Nothing is imported into a locked package; its companions sit beside it, so this covers them too.
        if (AssetWriteGuard.Refuses(destAssetPath, "import")) return false;

        Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);

        // Extract the asset file
        using (Stream src = assetEntry.Open())
        using (FileStream dst = File.Create(destFile))
            src.CopyTo(dst);

        // Extract the .meta file
        ZipArchiveEntry? metaEntry = archive.GetEntry(zipMetaPath);
        if (metaEntry != null)
        {
            string destMeta = MetaFile.GetMetaPath(destFile);
            using Stream src = metaEntry.Open();
            using FileStream dst = File.Create(destMeta);
            src.CopyTo(dst);
        }

        // Extract any companion files (e.g., .bin for .gltf, .mtl for .obj)
        // They're stored in the zip at the same relative path under Assets/
        string assetDir = Path.GetDirectoryName(zipAssetPath)?.Replace('\\', '/') ?? "Assets";
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string entryPath = entry.FullName.Replace('\\', '/');
            // Skip the main asset, its meta, and its thumbnail
            if (entryPath == zipAssetPath || entryPath == zipMetaPath || entryPath.EndsWith(".thumb"))
                continue;
            // Check if this entry is a companion in the same directory
            string entryDir = Path.GetDirectoryName(entryPath)?.Replace('\\', '/') ?? "";
            if (entryDir != assetDir) continue;
            // Skip entries that are other tracked assets (they have their own .meta)
            string companionMetaPath = entryPath + ".meta";
            if (archive.GetEntry(companionMetaPath) != null) continue;

            // This is a companion file - extract it, beside its asset wherever that went
            string companionDest = Path.Combine(Path.GetDirectoryName(destFile)!, Path.GetFileName(entryPath));
            Directory.CreateDirectory(Path.GetDirectoryName(companionDest)!);
            using Stream csrc = entry.Open();
            using FileStream cdst = File.Create(companionDest);
            csrc.CopyTo(cdst);
        }

        return true;
    }

    /// <summary>
    /// Extract project settings files from the package.
    /// </summary>
    public static void ExtractProjectSettings(ZipArchive archive, string destProjectSettingsPath)
    {
        Directory.CreateDirectory(destProjectSettingsPath);

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (!entry.FullName.StartsWith("ProjectSettings/", StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.IsNullOrEmpty(entry.Name)) continue; // directory entry

            string destFile = Path.Combine(destProjectSettingsPath, entry.Name);
            using Stream src = entry.Open();
            using FileStream dst = File.Create(destFile);
            src.CopyTo(dst);
        }
    }

    /// <summary>
    /// Determine the import action for a package asset against the current project.
    /// </summary>
    public static ImportAction DetermineAction(ZipArchive archive, PackageAssetEntry packageAsset, ImportTargets targets)
    {
        // New to the project: added at its path, unless that is in a package the project doesn't have.
        if (targets.Existing(packageAsset) is not (_, string existingAbsPath))
            return targets.FileOf(packageAsset.Path) == null ? ImportAction.Unavailable : ImportAction.Add;

        // GUID exists in project, wherever it was moved to - compare file content. Quick size check first

        var existingInfo = new FileInfo(existingAbsPath);
        if (existingInfo.Length != packageAsset.FileSize)
            return ImportAction.Replace;

        // Size matches - compare hashes
        string zipAssetPath = "Assets/" + packageAsset.Path.Replace('\\', '/');
        ZipArchiveEntry? zipEntry = archive.GetEntry(zipAssetPath);
        if (zipEntry == null) return ImportAction.Add;

        byte[] existingHash;
        using (FileStream fs = File.OpenRead(existingAbsPath))
            existingHash = SHA256.HashData(fs);

        byte[] packageHash;
        using (Stream zipStream = zipEntry.Open())
        using (var ms = new MemoryStream())
        {
            zipStream.CopyTo(ms);
            ms.Position = 0;
            packageHash = SHA256.HashData(ms);
        }

        return existingHash.SequenceEqual(packageHash) ? ImportAction.Skip : ImportAction.Replace;
    }

    /// <summary>
    /// Collect all asset paths under a folder (recursive).
    /// Used when exporting a folder selection.
    /// </summary>
    /// <summary>
    /// Get companion/sidecar files that should be included alongside an asset.
    /// E.g., .gltf -> .bin, .obj -> .mtl, plus any texture files referenced by relative URI.
    /// </summary>
    private static List<string> GetCompanionFiles(string absAssetPath)
    {
        var results = new List<string>();
        string ext = Path.GetExtension(absAssetPath).ToLowerInvariant();
        string dir = Path.GetDirectoryName(absAssetPath) ?? "";
        string baseName = Path.GetFileNameWithoutExtension(absAssetPath);

        switch (ext)
        {
            case ".gltf":
                // GLTF text format can reference external .bin buffers and textures
                string gltfBin = Path.Combine(dir, baseName + ".bin");
                if (File.Exists(gltfBin)) results.Add(gltfBin);
                // Scan for URI references in the GLTF JSON
                try
                {
                    string gltfText = File.ReadAllText(absAssetPath);
                    results.AddRange(ExtractUriReferences(gltfText, dir));
                }
                catch { }
                break;

            case ".obj":
                // OBJ files reference .mtl material library files
                string mtl = Path.Combine(dir, baseName + ".mtl");
                if (File.Exists(mtl)) results.Add(mtl);
                // Scan the .obj for mtllib directive
                try
                {
                    foreach (string line in File.ReadLines(absAssetPath))
                    {
                        if (line.StartsWith("mtllib ", StringComparison.OrdinalIgnoreCase))
                        {
                            string mtlName = line["mtllib ".Length..].Trim();
                            string mtlPath = Path.Combine(dir, mtlName);
                            if (File.Exists(mtlPath)) results.Add(mtlPath);
                        }
                    }
                }
                catch { }
                break;
        }
        return results;
    }

    /// <summary>Extract relative file URIs from a GLTF JSON string (buffers and images).</summary>
    private static IEnumerable<string> ExtractUriReferences(string gltfJson, string baseDir)
    {
        // Simple regex to find "uri": "filename.ext" patterns (not data: URIs)
        MatchCollection matches = UriField().Matches(gltfJson);
        foreach (System.Text.RegularExpressions.Match match in matches)
        {
            string uri = match.Groups[1].Value;
            if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
            string fullPath = Path.GetFullPath(Path.Combine(baseDir, Uri.UnescapeDataString(uri)));
            if (File.Exists(fullPath)) yield return fullPath;
        }
    }

    /// <summary> Collect all asset paths under a folder, used when exporting a folder selection. </summary>
    public static List<string> CollectFolderAssets(string folderRelativePath)
    {
        Project? project = Project.Current;
        if (project == null) return [];
        EditorAssetBackend? db = EditorAssetBackend.Instance;
        if (db == null) return [];

        string prefix = string.IsNullOrEmpty(folderRelativePath) ? "" : folderRelativePath.Replace('\\', '/') + "/";

        return [.. db.GetAllAssetPaths().Where(p => string.IsNullOrEmpty(prefix) || p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))];
    }
}
