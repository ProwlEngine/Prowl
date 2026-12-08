// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Prowl.Editor.Packages;

/// <summary>The options of a new local package.</summary>
public sealed record NewPackageOptions(string Name, string DisplayName, string Description = "", string Author = "", bool WithAssemblies = true);

public sealed partial class PackageManager
{
    // ================================================================
    //  Locking
    // ================================================================

    /// <summary>Unlocks a package so its files may be edited, or locks it again.</summary>
    public PackageOperation SetEditable(string name, bool editable)
    {
        if (Find(name) is not { Source: PackageSource.Remote } package)
            return Failed($"Change {name}", name, $"'{name}' is not a package installed from a source.");
        return Enqueue(editable ? $"Unlock {package.Title}" : $"Lock {package.Title}", package.Name, (op, _) =>
        {
            SetEditableNow(op, package.Name, editable);
            op.Quiet = true;
            return Task.CompletedTask;
        });
    }

    private void SetEditableNow(PackageOperation op, string name, bool editable)
    {
        var tx = new PackageTransaction(this, _installer) { WritesManifest = true };
        if (editable) tx.Manifest.Editable.Add(name);
        else tx.Manifest.Editable.Remove(name);
        Commit(op, tx);

        string folder = Layout.FolderOf(name);
        if (PackageDescriptor.IsValidName(name) && Directory.Exists(folder) && PackageMarker.Read(folder) != null)
            PackageMarker.SetLocked(folder, !editable, LockReason(name));
    }

    // ================================================================
    //  Local copies
    // ================================================================

    /// <summary>Takes a package out of the manifest and keeps its folder as the project's own, remembering where it came from.</summary>
    public PackageOperation MakeLocalCopy(string name)
    {
        if (Find(name) is not { Source: PackageSource.Remote } package)
            return Failed($"Make {name} local", name, $"'{name}' is not a package installed from a source.");
        return Enqueue($"Make {package.Title} a local copy", package.Name, (op, _) =>
        {
            MakeLocalNow(op, package.Name);
            return Task.CompletedTask;
        });
    }

    /// <summary>Keeps an unlisted package's folder as a local package.</summary>
    public PackageOperation KeepAsLocal(string name) => MakeLocalCopy(name);

    private void MakeLocalNow(PackageOperation op, string name)
    {
        var tx = new PackageTransaction(this, _installer);
        (ProjectManifest manifest, PackageLock lockFile) = (tx.Manifest, tx.Lock);
        string folder = Layout.FolderOf(name);
        if (!Layout.IsChildFolder(name)) throw new PackageException($"'{name}' is not a package folder in this project.");
        if (!Directory.Exists(folder))
            throw new PackageException($"'{name}' is not on disk, so there is nothing to keep. Restore it first.");
        PackageMarker? marker = PackageMarker.Read(folder);

        lockFile.Packages.TryGetValue(name, out PackageLockEntry? entry);
        string? origin = entry?.Spec is { Length: > 0 } s ? s : marker?.Spec;
        lockFile.Packages[name] = new PackageLockEntry
        {
            Origin = origin,
            OriginPin = entry?.Pin ?? marker?.Pin,
            OriginResolved = entry?.Resolved ?? marker?.Resolved,
        };
        manifest.Dependencies.Remove(name);
        manifest.Editable.Remove(name);
        tx.WritesManifest = true;
        Commit(op, tx);
        StripInstallMarker(folder);
    }

    public static bool CanRevert(InstalledPackage package) => package.IsLocalCopy && package.Origin != null && package.OriginResolved != null;

    /// <summary>Replaces a local copy with the package it came from. The copy's files are kept in the backup folder.</summary>
    public PackageOperation RevertToOrigin(string name)
    {
        if (Find(name) is not { } package || !CanRevert(package))
            return Failed($"Revert {name}", name, $"'{name}' is not a copy of a package from a source.");

        return Enqueue($"Revert {package.Title} to its source", package.Name, async (op, cancel) =>
        {
            var tx = new PackageTransaction(this, _installer);
            PackageLockEntry copy = tx.Lock.Packages[package.Name];
            var origin = new PackageLockEntry { Spec = copy.Origin!, Pin = copy.OriginPin, Resolved = copy.OriginResolved! };
            await InstallLockedAsync(op, tx, package.Name, origin, listed: true, cancel, check: false);
        });
    }

    /// <summary>Asks what to do about a locked package's edits, then does it. Its success is told only when something was done.</summary>
    public PackageOperation ReviewChanges(string name, OperationOrigin origin = OperationOrigin.User)
    {
        if (Find(name) is not { Source: PackageSource.Remote } package)
            return Failed($"Review {name}", name, $"'{name}' is not a package installed from a source.");

        return Enqueue($"Review changes to {package.Title}", package.Name, async (op, cancel) =>
        {
            IReadOnlyList<string> files = await ChangedFilesAsync(package.Name, cancel);
            op.Quiet = true;
            if (files.Count == 0) return;
            ChangedFilesChoice choice = await _host.AskAboutChangedFilesAsync(package.Name, files, cancel);
            op.Quiet = choice == ChangedFilesChoice.Later;
            switch (choice)
            {
                case ChangedFilesChoice.Keep: SetEditableNow(op, package.Name, true); break;
                case ChangedFilesChoice.MakeLocalCopy: MakeLocalNow(op, package.Name); break;
                case ChangedFilesChoice.Discard:
                    op.Note("Discarding changes.");
                    await DiscardNow(op, package.Name, cancel);
                    break;
            }
        }, origin: origin);
    }

    private Task DiscardNow(PackageOperation op, string name, CancellationToken cancel)
    {
        var tx = new PackageTransaction(this, _installer);
        return InstallLockedAsync(op, tx, name, tx.Lock.Packages[name], listed: false, cancel);
    }

    // Installs what entry records, as the one change of tx; checked against its hashes unless check is false.
    private async Task InstallLockedAsync(PackageOperation op, PackageTransaction tx, string name, PackageLockEntry entry, bool listed, CancellationToken cancel,
        bool check = true)
    {
        StagedPackage staged = await (check ? _installer.StageLockedAsync(name, entry, cancel) : _installer.StageUncheckedAsync(name, entry, cancel));
        try
        {
            tx.Install([new PlannedPackage(name, entry.Spec, entry.Pin, staged, entry.AddedFor ?? [])], listed, cancel);
            Commit(op, tx);
        }
        finally { _installer.Discard(staged); }
    }

    // ================================================================
    //  Creating and adding local packages
    // ================================================================

    /// <summary>Copies a package folder from disk into the project as a local package.</summary>
    public PackageOperation AddFromDisk(string sourceFolder)
    {
        string source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceFolder));
        string project = Path.GetDirectoryName(Path.GetFullPath(Layout.PackagesFolder))!;
        if (string.Equals(source, project, PackageFiles.PathComparison))
            return Failed("Add from disk", null, "That folder is this project. Pick a package folder outside it, or one beside it.");
        PackageDescriptor? descriptor = PackageDescriptor.TryRead(source, out string? error);
        if (descriptor == null) return Failed("Add from disk", null, error ?? $"'{source}' has no package.json.");
        if (!PackageDescriptor.IsValidName(descriptor.Name, out string nameError)) return Failed("Add from disk", null, nameError);

        return Enqueue($"Add {descriptor.Title}", descriptor.Name, (op, cancel) =>
        {
            string name = descriptor.Name;
            EnsureNameFree(name);
            string staged = NewStaging();
            try
            {
                PackageFiles.CopyDirectory(source, staged, includeMeta: true, cancel, leaveOut: PackageFiles.IsGit, skipFolder: ProjectInside(source));
                StripInstallMarker(staged);
                PlaceLocal(op, name, staged);
            }
            finally { TryDelete(staged); }
            op.InstalledName = name;
            return Task.CompletedTask;
        });
    }

    /// <summary>Creates an empty local package: a package.json, a README, and optionally Runtime and Editor folders.</summary>
    public PackageOperation CreateLocal(NewPackageOptions options)
    {
        if (!PackageDescriptor.IsValidName(options.Name, out string nameError))
            return Failed("Create package", null, nameError);

        string name = options.Name;
        return Enqueue($"Create {(string.IsNullOrWhiteSpace(options.DisplayName) ? name : options.DisplayName)}", name, (op, _) =>
        {
            EnsureNameFree(name);
            string staged = NewStaging();
            try
            {
                var descriptor = new PackageDescriptor
                {
                    Name = name,
                    DisplayName = string.IsNullOrWhiteSpace(options.DisplayName) ? name : options.DisplayName.Trim(),
                    Version = "0.1.0",
                    Description = options.Description.Trim(),
                    Author = options.Author.Trim(),
                };
                File.WriteAllText(Path.Combine(staged, PackageDescriptor.FileName), descriptor.ToJson());
                File.WriteAllText(Path.Combine(staged, "README.md"), $"# {descriptor.Title}\n\n{(descriptor.Description.Length > 0 ? descriptor.Description : "Describe what this package does.")}\n");
                if (options.WithAssemblies)
                {
                    Directory.CreateDirectory(Path.Combine(staged, "Runtime"));
                    Directory.CreateDirectory(Path.Combine(staged, "Editor"));
                }
                PlaceLocal(op, name, staged);
            }
            finally { TryDelete(staged); }
            op.InstalledName = name;
            return Task.CompletedTask;
        });
    }

    private void PlaceLocal(PackageOperation op, string name, string staged)
    {
        PackageFiles.SeedMetaFiles(staged, name, null, _installer.ImporterFor);
        _installer.CheckGuids([(name, staged)]);

        var tx = new PackageTransaction(this, _installer);
        tx.Place(name, staged);
        tx.Lock.Packages.Remove(name);
        tx.WritesManifest = tx.Manifest.Editable.Remove(name);
        Commit(op, tx);
    }

    private void EnsureNameFree(string name)
    {
        if (Directory.Exists(Layout.FolderOf(name)) || Find(name) != null)
            throw new PackageException($"A package named '{name}' is already in this project.");
    }

    // This project when it sits inside folder, as a sample project in a package repository does.
    private string? ProjectInside(string folder)
    {
        string project = Path.GetDirectoryName(Path.GetFullPath(Layout.PackagesFolder))!;
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return project.StartsWith(root + Path.DirectorySeparatorChar, PackageFiles.PathComparison) ? project : null;
    }

    private string NewStaging()
    {
        string path = Path.Combine(Layout.StagingFolder, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>Removes the lock marker and the ignore-everything .gitignore an install puts in a package folder.</summary>
    private static void StripInstallMarker(string folder)
    {
        FolderLock.Clear(folder);
        string ignore = Path.Combine(folder, ".gitignore");
        if (File.Exists(ignore) && File.ReadAllText(ignore).Trim() == "*") File.Delete(ignore);
    }

    private static void TryDelete(string path)
    {
        try { if (Directory.Exists(path)) PackageFiles.DeleteDirectory(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Copies a package, .meta files included, to <c>&lt;destination&gt;/&lt;name&gt;</c>, for use in another project.</summary>
    public PackageOperation ExportCopy(string name, string destinationFolder)
    {
        if (Find(name) is not { State: not (FolderState.Missing or FolderState.Invalid), Folder: not null } found)
            return Failed($"Export {name}", name, $"'{name}' is not an installed package.");

        string target = Path.GetFullPath(Path.Combine(destinationFolder, found.Name));
        return Enqueue($"Export {found.Title}", found.Name, (op, cancel) =>
        {
            if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
                throw new PackageException($"'{target}' already exists and is not empty.");
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Layout.PackagesFolder));
            string projectRoot = Path.GetDirectoryName(root)!;
            if (target.StartsWith(projectRoot + Path.DirectorySeparatorChar, PackageFiles.PathComparison))
                throw new PackageException("A package cannot be exported into this project. Pick a folder outside it.");

            string partial = $"{target}.partial-{Guid.NewGuid().ToString("N")[..8]}";
            try
            {
                op.Report($"Copying {found.Title}...");
                PackageFiles.CopyDirectory(found.Folder!, partial, includeMeta: true, cancel, leaveOut: PackageFiles.IsGit);
                StripInstallMarker(partial);
                if (Directory.Exists(target)) Directory.Delete(target);
                Directory.Move(partial, target);
            }
            catch
            {
                TryDelete(partial);
                throw;
            }
            op.Note($"Exported to {target}.");
            return Task.CompletedTask;
        });
    }
}
