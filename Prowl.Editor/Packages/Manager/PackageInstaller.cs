// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Prowl.Editor.Packages;

/// <summary>Where a project keeps its packages and the scratch space the installer works in.</summary>
internal sealed record PackageLayout(string PackagesFolder, string AssetsFolder, string LibraryFolder)
{
    public string ManifestPath => Path.Combine(PackagesFolder, "manifest.json");
    public string LockPath => Path.Combine(PackagesFolder, "packages-lock.json");
    public string StagingFolder => Path.Combine(LibraryFolder, "PackageStaging");
    public string BackupFolder => Path.Combine(LibraryFolder, "PackageBackups");
    public string OperationLockPath => Path.Combine(LibraryFolder, "packages.lock");
    public string JournalPath => Path.Combine(LibraryFolder, "packages-journal.json");
    public string HoldLockPath => Path.Combine(LibraryFolder, "packages-hold.lock");
    public string FolderOf(string name) => Path.Combine(PackagesFolder, name);
    public string ProjectFolder => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(PackagesFolder)))!;

    /// <summary>Whether <paramref name="name"/> names a folder right inside Packages, however badly, and not a path out of it.</summary>
    public bool IsChildFolder(string name)
        => name.Length > 0 && name is not ("." or "..") && name.IndexOfAny(['/', '\\']) < 0 && !Path.IsPathRooted(name);
}

/// <summary>
/// Fetches packages into the cache, extracts them into staging folders, and moves finished ones into the project.
/// A package is built beside the project and renamed into place whole, so a failed install leaves nothing half done.
/// </summary>
internal sealed class PackageInstaller(PackageLayout layout, PackageCache cache, Func<string, (string Importer, int Version)> importerFor) : IPackageStager
{
    public PackageCache Cache => cache;

    /// <summary>Deletes staging folders an earlier run left behind.</summary>
    public void CleanStaging()
    {
        if (Directory.Exists(layout.StagingFolder)) PackageFiles.DeleteDirectory(layout.StagingFolder);
    }

    // ================================================================
    //  Staging
    // ================================================================

    public async Task<StagedPackage> StageAsync(string? name, string spec, string? pin, CancellationToken cancel)
    {
        IPackageSource source = PackageSources.For(spec);
        ResolvedPackage resolved = await source.ResolveAsync(spec, pin, cancel);
        return await StageResolvedAsync(name, source, resolved, null, null, cancel);
    }

    /// <summary>
    /// Stages exactly what the lock recorded, from the cache when it is there. Its files must hash to the lock's content
    /// hash; files made by another converter hash differently, so then the archive must be the lock's instead.
    /// </summary>
    public async Task<StagedPackage> StageLockedAsync(string name, PackageLockEntry entry, CancellationToken cancel)
    {
        IPackageSource source = PackageSources.For(entry.Spec);
        string? content = entry.Converter == source.ConverterVersion ? entry.ContentHash : null;
        if (content == null && entry.ArchiveHash == null)
            throw new PackageVerificationException(entry.Converter == source.ConverterVersion
                ? $"{entry.Spec} has no hash in the lock file, so what is fetched can't be checked. Add it again, or change its version, to install it anew."
                : $"{entry.Spec} was installed by another version of the editor and its lock entry has no archive hash, so what is fetched can't be checked. Add it again, or change its version, to install it anew.");
        StagedPackage staged = await StageResolvedAsync(name, source, Resolved(source, entry), content == null ? entry.ArchiveHash : null, content, cancel);
        return staged with { ArchiveHash = entry.ArchiveHash ?? staged.ArchiveHash };
    }

    /// <summary>Stages what an entry names without checking it, for a local copy going back to the version it came from.</summary>
    public Task<StagedPackage> StageUncheckedAsync(string name, PackageLockEntry entry, CancellationToken cancel)
    {
        IPackageSource source = PackageSources.For(entry.Spec);
        return StageResolvedAsync(name, source, Resolved(source, entry), null, null, cancel);
    }

    private static ResolvedPackage Resolved(IPackageSource source, PackageLockEntry entry) => new(source.Scheme, entry.Spec, entry.Resolved, entry.Version);

    // A cached archive that fails the check is forgotten and fetched once more; a fetched one that fails is final.
    private async Task<StagedPackage> StageResolvedAsync(string? name, IPackageSource source, ResolvedPackage resolved, string? archiveHash, string? contentHash,
        CancellationToken cancel)
    {
        for (bool fresh = false; ; fresh = true)
        {
            (string hash, string path, bool cached) = await AcquireAsync(source, resolved, fresh, cancel);
            if ((archiveHash == null || PackageCache.HashEquals(hash, archiveHash)) && Extract(name, source, resolved, hash, path, contentHash, cancel) is { } staged)
                return staged;
            try { cache.Forget(resolved, source.CacheScope); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (!cached) throw new PackageVerificationException($"{resolved.Spec} changed upstream: its content no longer matches the lock file.");
        }
    }

    // Null when the files don't hash to contentHash.
    private StagedPackage? Extract(string? name, IPackageSource source, ResolvedPackage resolved, string hash, string archivePath, string? contentHash, CancellationToken cancel)
    {
        string folder = Path.Combine(layout.StagingFolder, Guid.NewGuid().ToString("N"));
        try
        {
            using (FileStream file = File.OpenRead(archivePath))
            using (var zip = new ZipArchive(file, ZipArchiveMode.Read))
            {
                var paths = zip.Entries.Select(e => e.FullName.Replace('\\', '/').TrimStart('/')).ToList();
                PackageFiles.ExtractMapped(zip, folder, source.MapEntries(resolved, paths, p => ReadEntryText(zip, p)), cancel: cancel);
            }

            // Reading the manifest may change the folder (NuGet writes its package.json), and the lock hashed it after.
            PackageDescriptor meta = source.ReadManifest(folder, resolved);
            if (contentHash != null && PackageFiles.ContentHash(folder, cancel) != contentHash)
            {
                PackageFiles.DeleteDirectory(folder);
                return null;
            }
            if (!PackageDescriptor.IsValidName(meta.Name, out string nameError))
                throw new PackageException($"The package name '{meta.Name}' is not valid: {nameError}");
            if (name != null && !string.Equals(meta.Name, name, StringComparison.OrdinalIgnoreCase))
                throw new PackageException($"'{name}' was asked for, but the package at {resolved.Spec} is named '{meta.Name}'.");

            return new StagedPackage(meta.Name, resolved, hash, new FileInfo(archivePath).Length, folder, meta);
        }
        catch
        {
            if (Directory.Exists(folder)) PackageFiles.DeleteDirectory(folder);
            throw;
        }
    }

    // A small entry as text, for a source that needs to read the archive before it maps it.
    private static string? ReadEntryText(ZipArchive zip, string path)
    {
        ZipArchiveEntry? entry = zip.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/').TrimStart('/').Equals(path, StringComparison.OrdinalIgnoreCase));
        if (entry == null || entry.Length > 1024 * 1024) return null;
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    private async Task<(string Hash, string Path, bool Cached)> AcquireAsync(IPackageSource source, ResolvedPackage resolved, bool fresh, CancellationToken cancel)
    {
        // An archive cached before downloads were checked may be an error page.
        if (!fresh && TryCached(source, resolved) is { } cached && IsZip(cached)) return ("sha256:" + Path.GetFileNameWithoutExtension(cached), cached, true);

        Directory.CreateDirectory(cache.Root);
        string temp = Path.Combine(cache.Root, Guid.NewGuid().ToString("N") + ".download");
        try
        {
            await using (FileStream stream = File.Create(temp))
                await source.FetchAsync(resolved, stream, null, cancel);
            if (!IsZip(temp))
                throw new PackageException($"The download of {resolved.Spec} is not a package archive. The server may have sent an error page.");
            (string hash, string path) = cache.Add(resolved, temp, source.CacheScope);
            return (hash, path, false);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    // The cached archive, or null when the cache can't be read or tidied: it is then fetched again.
    private string? TryCached(IPackageSource source, ResolvedPackage resolved)
    {
        try { return cache.TryGet(resolved, source.CacheScope); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool IsZip(string path)
    {
        try
        {
            using ZipArchive zip = ZipFile.OpenRead(path);
            return true;
        }
        catch (InvalidDataException) { return false; }
    }

    public void Discard(StagedPackage package)
    {
        if (Directory.Exists(package.Folder)) PackageFiles.DeleteDirectory(package.Folder);
    }

    // ================================================================
    //  Committing
    // ================================================================

    public PackageLayout Layout => layout;
    public Func<string, (string Importer, int Version)> ImporterFor => importerFor;

    /// <summary>Readies staged packages to be moved in: .meta files seeded, marked as installed, GUIDs checked. Returns their content hashes.</summary>
    public Dictionary<string, string> Prepare(IReadOnlyList<PlannedPackage> plan, ProjectManifest manifest, CancellationToken cancel)
    {
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (PlannedPackage p in plan)
        {
            cancel.ThrowIfCancellationRequested();
            string stage = p.Staged.Folder;
            string dest = layout.FolderOf(p.Name);
            PackageFiles.SeedMetaFiles(stage, p.Name, Directory.Exists(dest) ? dest : null, importerFor);
            File.WriteAllText(Path.Combine(stage, ".gitignore"), "*\n");
            hashes[p.Name] = PackageFiles.ContentHash(stage, cancel);
        }

        CheckGuids(plan.Select(p => (p.Name, p.Staged.Folder)).ToList());

        foreach (PlannedPackage p in plan)
        {
            FolderLock.Write(p.Staged.Folder, !manifest.Editable.Contains(p.Name), $"Installed package {p.Name}. Unlock it in the Package Manager.", new JsonObject
            {
                ["source"] = p.Staged.Resolved.Scheme,
                ["spec"] = p.Spec,
                ["pin"] = p.Pin,
                ["resolved"] = p.Staged.Resolved.Resolved,
                ["converter"] = ConverterOf(p),
                ["contentHash"] = hashes[p.Name],
            });
        }
        return hashes;
    }

    internal static int ConverterOf(PlannedPackage p) => PackageSources.For(p.Spec).ConverterVersion;

    /// <summary>A package folder renamed to a hidden .old folder until the commit that replaces or removes it is done.</summary>
    public sealed record SetAside(string Name, bool Keep);

    /// <summary>What a commit is about to do, written before its first move so a crash can be finished or undone.</summary>
    public sealed class Journal
    {
        public bool Committed { get; set; }
        public List<SetAside> Aside { get; set; } = [];
        public List<string> Placed { get; set; } = [];

        /// <summary>The text of each file in Packages the commit writes, as it was before; null when there was none.</summary>
        public Dictionary<string, string?> Files { get; set; } = [];
    }

    private string AsideOf(string name) => Path.Combine(layout.PackagesFolder, $".{name}.old");

    /// <summary>Records <paramref name="journal"/>, once anything left aside under its names before is backed up.</summary>
    public void Begin(Journal journal, List<string> notes)
    {
        ClearAside(journal.Aside.Select(a => a.Name), notes);
        Directory.CreateDirectory(layout.PackagesFolder);
        Save(journal);
    }

    /// <summary>Backs up what was left aside under <paramref name="names"/> before, so a roll back never takes it for theirs.</summary>
    public void ClearAside(IEnumerable<string> names, List<string> notes)
    {
        foreach (string name in names)
            if (Directory.Exists(AsideOf(name)) && Retire(name, AsideOf(name), keep: true) is { } note) notes.Add(note);
    }

    public bool HasJournal => File.Exists(layout.JournalPath);

    private void Save(Journal journal) => PackageJson.WriteAtomic(layout.JournalPath, JsonSerializer.Serialize(journal));

    public void MoveAside(string name)
    {
        if (Directory.Exists(layout.FolderOf(name))) PackageFiles.MoveDirectory(layout.FolderOf(name), AsideOf(name));
    }

    public void PutBack(string name)
    {
        if (Directory.Exists(AsideOf(name)) && !Directory.Exists(layout.FolderOf(name))) PackageFiles.MoveDirectory(AsideOf(name), layout.FolderOf(name));
    }

    public void Place(string name, string folder) => PackageFiles.MoveDirectory(folder, layout.FolderOf(name), sourceMayStay: true);

    public void MarkCommitted(Journal journal)
    {
        journal.Committed = true;
        Save(journal);
    }

    /// <summary>
    /// Finishes or undoes the commit a journal left behind. Without one, folders an older editor left aside are backed
    /// up, unless <paramref name="leftovers"/> is false. Returns what was kept where.
    /// </summary>
    public List<string> Recover(bool leftovers = true)
    {
        var notes = new List<string>();
        Journal? journal;
        try { journal = File.Exists(layout.JournalPath) ? JsonSerializer.Deserialize<Journal>(File.ReadAllText(layout.JournalPath)) : null; }
        catch (JsonException) { journal = null; }
        if (journal != null)
        {
            if (journal.Committed) Finish(journal, notes);
            else RollBack(journal);
            return notes;
        }
        if (File.Exists(layout.JournalPath)) File.Delete(layout.JournalPath);
        if (!leftovers || !Directory.Exists(layout.PackagesFolder)) return notes;

        foreach (string old in Directory.EnumerateDirectories(layout.PackagesFolder, ".*.old").Concat(Directory.EnumerateDirectories(layout.PackagesFolder, ".*.removed")))
            if (Retire(Path.GetFileName(old)[1..Path.GetFileName(old).LastIndexOf('.')], old, keep: true) is { } note) notes.Add(note);
        foreach (string partial in Directory.EnumerateDirectories(layout.PackagesFolder, ".*.partial"))
            PackageFiles.DeleteDirectory(partial);
        return notes;
    }

    /// <summary>Undoes a commit so far: its new folders go, set aside ones come back, and its files get their old text.</summary>
    public void RollBack(Journal journal)
    {
        bool whole = true;
        foreach (string name in journal.Placed.Concat(journal.Aside.Select(a => a.Name)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string dest = layout.FolderOf(name);
            whole &= Try(() =>
            {
                DeletePartial(name);
                bool aside = journal.Aside.Any(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                // A folder to set aside whose .old folder is missing was never moved, so the one in place is still the old one.
                if (journal.Placed.Contains(name, StringComparer.OrdinalIgnoreCase) && Directory.Exists(dest) && (!aside || Directory.Exists(AsideOf(name))))
                    PackageFiles.DeleteDirectory(dest);
                if (aside) PutBack(name);
            });
        }
        foreach ((string file, string? text) in journal.Files)
        {
            string path = Path.Combine(layout.PackagesFolder, file);
            whole &= Try(() =>
            {
                if ((File.Exists(path) ? File.ReadAllText(path) : null) == text) return;
                if (text == null) File.Delete(path);
                else PackageJson.WriteAtomic(path, text);
            });
        }
        if (whole) File.Delete(layout.JournalPath);
    }

    /// <summary>Retires the folders a done commit set aside: deleted, or moved to the backup folder when they held changes.</summary>
    public void Finish(Journal journal, List<string> notes)
    {
        bool whole = true;
        foreach (string name in journal.Placed) whole &= Try(() => DeletePartial(name));
        foreach (SetAside a in journal.Aside)
        {
            if (!Directory.Exists(AsideOf(a.Name))) continue;
            try
            {
                if (Retire(a.Name, AsideOf(a.Name), a.Keep) is { } note) notes.Add(note);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                notes.Add($"The old files of {a.Name} could not be removed yet and are left in {AsideOf(a.Name)}.");
                whole = false;
            }
        }
        if (whole) File.Delete(layout.JournalPath);
    }

    private void DeletePartial(string name)
    {
        string partial = Path.Combine(layout.PackagesFolder, $".{name}.partial");
        if (Directory.Exists(partial)) PackageFiles.DeleteDirectory(partial);
    }

    private static bool Try(Action action)
    {
        try { action(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static bool KeepsOld(string folder)
        => InstalledHash(folder) is not { } hash || PackageFiles.ContentHash(folder) != hash;

    /// <summary>The content hash a folder was installed with, from its marker: the only record of what is on disk.</summary>
    internal static string? InstalledHash(string folder) => PackageMarker.Read(folder)?.ContentHash;

    private string? Retire(string name, string folder, bool keep)
    {
        if (!keep)
        {
            PackageFiles.DeleteDirectory(folder);
            return null;
        }

        string backup = Path.Combine(layout.BackupFolder, $"{name}-{DateTime.Now:yyyyMMdd-HHmmss}");
        for (int n = 2; Directory.Exists(backup); n++)
            backup = Path.Combine(layout.BackupFolder, $"{name}-{DateTime.Now:yyyyMMdd-HHmmss}-{n}");
        Directory.CreateDirectory(layout.BackupFolder);
        PackageFiles.MoveDirectory(folder, backup);
        return $"Kept the old files of {name} in {backup}.";
    }

    /// <summary>Stops the install when a GUID in a staged package is already used by the project or by another package.</summary>
    public void CheckGuids(IReadOnlyList<(string Name, string Folder)> staged)
    {
        var used = new Dictionary<Guid, string>();
        var replaced = staged.Select(p => layout.FolderOf(p.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (string root in new[] { layout.AssetsFolder, layout.PackagesFolder })
        {
            if (!Directory.Exists(root)) continue;
            foreach (string meta in Directory.EnumerateFiles(root, "*.meta", SearchOption.AllDirectories))
            {
                string? top = TopFolder(root, meta);
                if (top != null && (replaced.Contains(top) || Path.GetFileName(top).StartsWith('.'))) continue;
                if (TryReadGuid(meta) is { } guid) used.TryAdd(guid, Path.GetRelativePath(layout.PackagesFolder, meta));
            }
        }

        foreach ((string name, string folder) in staged)
        {
            foreach (string meta in Directory.EnumerateFiles(folder, "*.meta", SearchOption.AllDirectories))
            {
                if (TryReadGuid(meta) is not { } guid) continue;
                string here = Path.Combine(name, Path.GetRelativePath(folder, meta));
                if (used.TryGetValue(guid, out string? other))
                    throw new PackageException($"{name} could not be restored: {here} has the same GUID as {other}. This usually means a copy of the package is already in Assets/. Delete the copy and restore again.");
                used[guid] = here;
            }
        }
    }

    private string? TopFolder(string root, string file)
    {
        if (!root.Equals(layout.PackagesFolder, StringComparison.OrdinalIgnoreCase)) return null;
        string relative = Path.GetRelativePath(root, file);
        int sep = relative.IndexOfAny(['/', '\\']);
        return sep < 0 ? null : Path.Combine(root, relative[..sep]);
    }

    private static Guid? TryReadGuid(string metaFile)
    {
        try { return MetaFile.Read(metaFile).Guid; }
        catch (Exception) { return null; }
    }
}
