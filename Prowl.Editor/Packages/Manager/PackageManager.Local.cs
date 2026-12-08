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
            SetEditableNow(package.Name, editable);
            op.Quiet = true;
            return Task.CompletedTask;
        });
    }

    private void SetEditableNow(string name, bool editable)
    {
        ProjectManifest manifest = ProjectManifest.Load(Layout.ManifestPath);
        if (editable) manifest.Editable.Add(name);
        else manifest.Editable.Remove(name);
        manifest.Save(Layout.ManifestPath);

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
            MakeLocalNow(package.Name);
            return Task.CompletedTask;
        });
    }

    /// <summary>Keeps an unlisted package's folder as a local package.</summary>
    public PackageOperation KeepAsLocal(string name) => MakeLocalCopy(name);

    private void MakeLocalNow(string name)
    {
        (ProjectManifest manifest, PackageLock lockFile) = ReadState();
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
        lockFile.Save(Layout.LockPath);
        manifest.Save(Layout.ManifestPath);

        FolderLock.Clear(folder);
        string ignore = Path.Combine(folder, ".gitignore");
        if (File.Exists(ignore) && File.ReadAllText(ignore).Trim() == "*") File.Delete(ignore);
    }

    public static bool CanRevert(InstalledPackage package) => package.IsLocalCopy && package.Origin != null && package.OriginResolved != null;

    /// <summary>Replaces a local copy with the package it came from. The copy's files are kept in the backup folder.</summary>
    public PackageOperation RevertToOrigin(string name)
    {
        if (Find(name) is not { } package || !CanRevert(package))
            return Failed($"Revert {name}", name, $"'{name}' is not a copy of a package from a source.");

        return Enqueue($"Revert {package.Title} to its source", package.Name, async (op, cancel) =>
        {
            (ProjectManifest manifest, PackageLock lockFile) = ReadState();
            PackageLockEntry copy = lockFile.Packages[package.Name];
            var origin = new PackageLockEntry { Spec = copy.Origin!, Pin = copy.OriginPin, Resolved = copy.OriginResolved!, ArchiveHash = null };
            StagedPackage staged = await _installer.StageLockedAsync(package.Name, origin, cancel);
            var plan = new[] { new PlannedPackage(package.Name, origin.Spec, origin.Pin, staged, []) };
            try { CommitPlan(op, plan, manifest, lockFile, writeManifest: true, cancel); }
            finally { _installer.Discard(staged); }
        });
    }

    /// <summary>Asks what to do about a locked package's edits, then does it.</summary>
    public PackageOperation ReviewChanges(string name)
    {
        if (Find(name) is not { Source: PackageSource.Remote } package)
            return Failed($"Review {name}", name, $"'{name}' is not a package installed from a source.");

        return Enqueue($"Review changes to {package.Title}", package.Name, async (op, cancel) =>
        {
            IReadOnlyList<string> files = await ChangedFilesAsync(package.Name, cancel);
            if (files.Count == 0) return;
            switch (await _host.AskAboutChangedFilesAsync(package.Name, files, cancel))
            {
                case ChangedFilesChoice.Keep: SetEditableNow(package.Name, true); break;
                case ChangedFilesChoice.MakeLocalCopy: MakeLocalNow(package.Name); break;
                case ChangedFilesChoice.Discard:
                    op.Note("Discarding changes.");
                    await DiscardNow(op, package.Name, cancel);
                    break;
            }
        });
    }

    private async Task DiscardNow(PackageOperation op, string name, CancellationToken cancel)
    {
        (ProjectManifest manifest, PackageLock lockFile) = ReadState();
        PackageLockEntry entry = lockFile.Packages[name];
        StagedPackage staged = await _installer.StageLockedAsync(name, entry, cancel);
        var plan = new[] { new PlannedPackage(name, entry.Spec, entry.Pin, staged, entry.AddedFor ?? []) };
        try { CommitPlan(op, plan, manifest, lockFile, writeManifest: false, cancel); }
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
            string target = EnsureNameFree(name);
            string staged = NewStaging();
            try
            {
                PackageFiles.CopyDirectory(source, staged, includeMeta: true, cancel, leaveOut: PackageFiles.IsGit, skipFolder: ProjectInside(source));
                StripInstallMarker(staged);
                PlaceLocal(op, name, staged, target);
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
            string target = EnsureNameFree(name);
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
                PlaceLocal(op, name, staged, target);
            }
            finally { TryDelete(staged); }
            op.InstalledName = name;
            return Task.CompletedTask;
        });
    }

    private void PlaceLocal(PackageOperation op, string name, string staged, string target)
    {
        PackageFiles.SeedMetaFiles(staged, name, null, _installer.ImporterFor);
        _installer.CheckGuids([(name, staged)]);

        op.BeginCommit();
        try
        {
            Directory.CreateDirectory(Layout.PackagesFolder);
            PackageFiles.MoveDirectory(staged, target, sourceMayStay: true);
            (ProjectManifest manifest, PackageLock lockFile) = ReadState();
            if (lockFile.Packages.Remove(name)) lockFile.Save(Layout.LockPath);
            if (manifest.Editable.Remove(name)) manifest.Save(Layout.ManifestPath);
        }
        finally { op.EndCommit(); }
        Reconcile([name]);
    }

    private string EnsureNameFree(string name)
    {
        string target = Layout.FolderOf(name);
        if (Directory.Exists(target) || Find(name) != null)
            throw new PackageException($"A package named '{name}' is already in this project.");
        return target;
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
