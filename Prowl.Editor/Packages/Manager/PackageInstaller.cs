// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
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
    public string FolderOf(string name) => Path.Combine(PackagesFolder, name);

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
    /// <summary>Written into a .removed folder once the removal is saved, so a leftover one without it is put back.</summary>
    internal const string RemovalSavedFile = ".removal-saved";

    public PackageCache Cache => cache;

    /// <summary>Deletes staging folders an earlier run left behind.</summary>
    public void CleanStaging()
    {
        if (Directory.Exists(layout.StagingFolder)) PackageFiles.DeleteDirectory(layout.StagingFolder);
    }

    /// <summary>
    /// Deals with the folders an interrupted change left behind. An .old folder whose package never got its new folder,
    /// and that the lock still has or the project owns, goes back in place, as does a .removed folder whose removal was
    /// never saved; the rest go to the backup folder. Returns what was kept where.
    /// </summary>
    public List<string> BackUpLeftovers()
    {
        var notes = new List<string>();
        if (!Directory.Exists(layout.PackagesFolder)) return notes;
        PackageLock? lockFile;
        try { lockFile = PackageLock.Load(layout.LockPath); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException) { lockFile = null; }
        ProjectManifest? manifest;
        try { manifest = ProjectManifest.Load(layout.ManifestPath); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException) { manifest = null; }

        foreach (string old in Directory.EnumerateDirectories(layout.PackagesFolder, ".*.old"))
        {
            string name = Path.GetFileName(old)[1..^".old".Length];
            bool ours = File.Exists(Path.Combine(old, PackageDescriptor.FileName))
                && (PackageMarker.Read(old) == null || lockFile?.Packages.ContainsKey(name) == true);
            PutBackOrRetire(name, old, ours, notes);
        }

        foreach (string removed in Directory.EnumerateDirectories(layout.PackagesFolder, ".*.removed"))
        {
            string name = Path.GetFileName(removed)[1..^".removed".Length];
            bool named = lockFile?.Packages.ContainsKey(name) == true || manifest?.Dependencies.ContainsKey(name) == true;
            bool unsaved = !File.Exists(Path.Combine(removed, RemovalSavedFile)) && (PackageMarker.Read(removed) == null || named);
            PutBackOrRetire(name, removed, unsaved && File.Exists(Path.Combine(removed, PackageDescriptor.FileName)), notes);
        }

        // A copy across drives cut short: its source was only removed once the copy was in place, so this is scratch.
        foreach (string partial in Directory.EnumerateDirectories(layout.PackagesFolder, ".*.partial"))
            PackageFiles.DeleteDirectory(partial);
        return notes;
    }

    private void PutBackOrRetire(string name, string folder, bool putBack, List<string> notes)
    {
        string dest = layout.FolderOf(name);
        if (putBack && !Directory.Exists(dest) && layout.IsChildFolder(name)) PackageFiles.MoveDirectory(folder, dest);
        else if (Retire(name, folder, keep: true) is { } note) notes.Add(note);
    }

    /// <summary>Marks each .removed folder as removed for good, once the removal is saved.</summary>
    public static void MarkRemovalSaved(IEnumerable<SetAside> aside)
    {
        foreach (SetAside a in aside)
        {
            try { File.WriteAllText(Path.Combine(a.Old, RemovalSavedFile), ""); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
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
            PackageMetadata meta = source.ReadManifest(folder, resolved);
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

    /// <summary>
    /// Moves staged packages into the project, then writes the lock (and the manifest, when <paramref name="writeManifest"/>).
    /// Old folders are renamed aside first and put back if any move fails, so a failure leaves every package as it was.
    /// Returns notes for the user.
    /// </summary>
    public IReadOnlyList<string> Commit(IReadOnlyList<PlannedPackage> plan, PackageLock lockFile, ProjectManifest manifest, bool writeManifest, CancellationToken cancel)
    {
        var notes = new List<string>();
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
            string stage = p.Staged.Folder;
            bool editable = manifest.Editable.Contains(p.Name);
            FolderLock.Write(stage, !editable, $"Installed package {p.Name}. Unlock it in the Package Manager.", new JsonObject
            {
                ["source"] = p.Staged.Resolved.Scheme,
                ["spec"] = p.Spec,
                ["pin"] = p.Pin,
                ["resolved"] = p.Staged.Resolved.Resolved,
                ["converter"] = ConverterOf(p),
                ["contentHash"] = hashes[p.Name],
            });
        }

        Directory.CreateDirectory(layout.PackagesFolder);
        List<SetAside> aside = MoveAside(plan.Select(p => p.Name), lockFile);
        var placed = new List<string>();
        try
        {
            foreach (PlannedPackage p in plan)
            {
                string dest = layout.FolderOf(p.Name);
                PackageFiles.MoveDirectory(p.Staged.Folder, dest, sourceMayStay: true);
                placed.Add(dest);
            }

            foreach (PlannedPackage p in plan)
            {
                lockFile.Packages[p.Name] = new PackageLockEntry
                {
                    Spec = p.Spec,
                    Pin = p.Pin,
                    Resolved = p.Staged.Resolved.Resolved,
                    Version = p.Staged.Metadata.Version,
                    Converter = ConverterOf(p),
                    ArchiveHash = p.Staged.ArchiveHash,
                    ContentHash = hashes[p.Name],
                    AddedFor = p.AddedFor.Count > 0 ? [.. p.AddedFor] : null,
                };
                // The entry the manifest already has keeps its spelling and range, with only its version moved, while the range admits it.
                if (writeManifest && p.AddedFor.Count == 0)
                    manifest.Dependencies[p.Name] = manifest.Dependencies.TryGetValue(p.Name, out PackageDependency? listed) && SameSource(listed.Source, p.Spec)
                        && (listed.Range == null || PackageSources.For(p.Spec).Satisfies(p.Staged.Resolved.Resolved, listed.Range))
                        ? listed with { Version = p.Pin }
                        : new PackageDependency(p.Spec, p.Pin);
            }
            SaveState(lockFile, manifest, writeManifest);
        }
        catch
        {
            foreach (string dest in placed)
            {
                try { PackageFiles.DeleteDirectory(dest); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            PutBack(aside);
            throw;
        }
        Retire(aside, notes);

        foreach (PlannedPackage p in plan.Where(p => p.AddedFor.Count > 0))
            notes.Add($"Also installed {p.Name} {p.Staged.Metadata.Version}, which {string.Join(", ", p.AddedFor)} needs.");
        return notes;
    }

    private static bool SameSource(string listed, string spec)
    {
        try { return PackageSources.For(spec).Normalize(listed) == spec; }
        catch (PackageException) { return false; }
    }

    private static int ConverterOf(PlannedPackage p) => PackageSources.For(p.Spec).ConverterVersion;

    /// <summary>Writes the lock, then the manifest when asked. A manifest that can't be written puts the lock back as it was.</summary>
    public void SaveState(PackageLock lockFile, ProjectManifest manifest, bool writeManifest)
    {
        string? oldLock = File.Exists(layout.LockPath) ? File.ReadAllText(layout.LockPath) : null;
        lockFile.Save(layout.LockPath);
        if (!writeManifest) return;
        try { manifest.Save(layout.ManifestPath); }
        catch
        {
            try
            {
                if (oldLock != null) PackageJson.WriteAtomic(layout.LockPath, oldLock);
                else File.Delete(layout.LockPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>A package folder renamed to a hidden .old or .removed folder until the change that replaces or removes it is saved.</summary>
    public sealed record SetAside(string Name, string Dest, string Old, bool Keep);

    /// <summary>
    /// Renames the folder of each of <paramref name="names"/> that exists aside, as .removed when <paramref name="removing"/>.
    /// A failure puts back what moved.
    /// </summary>
    public List<SetAside> MoveAside(IEnumerable<string> names, PackageLock lockFile, bool removing = false)
    {
        var aside = new List<SetAside>();
        try
        {
            foreach (string name in names)
            {
                string dest = layout.FolderOf(name);
                if (!Directory.Exists(dest)) continue;
                string old = Path.Combine(layout.PackagesFolder, $".{name}.{(removing ? "removed" : "old")}");
                bool keep = KeepsOld(dest);
                if (Directory.Exists(old)) Retire(name, old, keep: true);
                PackageFiles.MoveDirectory(dest, old);
                aside.Add(new SetAside(name, dest, old, keep));
            }
        }
        catch
        {
            PutBack(aside);
            throw;
        }
        return aside;
    }

    public static void PutBack(IEnumerable<SetAside> aside)
    {
        foreach (SetAside a in aside)
        {
            try { if (!Directory.Exists(a.Dest)) PackageFiles.MoveDirectory(a.Old, a.Dest); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Deletes each set aside folder, or moves it to the backup folder when it held changes or was not installed from a source.</summary>
    public void Retire(IEnumerable<SetAside> aside, List<string> notes)
    {
        foreach (SetAside a in aside)
        {
            try
            {
                if (Retire(a.Name, a.Old, a.Keep) is { } note) notes.Add(note);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                notes.Add($"The old files of {a.Name} could not be removed yet and are left in {a.Old}.");
            }
        }
    }

    private static bool KeepsOld(string folder)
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
        File.Delete(Path.Combine(backup, RemovalSavedFile));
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
