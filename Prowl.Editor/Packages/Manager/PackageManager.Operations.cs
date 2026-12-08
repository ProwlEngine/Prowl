// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Prowl.Editor.Packages;

public sealed partial class PackageManager
{
    // ================================================================
    //  Adding and changing
    // ================================================================

    /// <summary>Installs the package at <paramref name="source"/> ("git:...", "nuget:...") with its dependencies.</summary>
    public PackageOperation Add(string source, string? version = null, bool overwriteChanges = false)
    {
        source = source.Trim();
        version = Blank(version);
        string title = $"Add {source}";
        return Enqueue(title, null, async (op, cancel) =>
        {
            IPackageSource impl = PackageSources.For(source);
            string spec = impl.Normalize(source);
            version ??= impl.VersionIn(source);

            string identity = impl.Identity(spec);
            foreach (InstalledPackage other in _packages)
            {
                if (other.Spec.Length > 0 && SafeNormalize(other.Spec) != spec && SafeIdentity(other.Spec) == identity)
                    throw new PackageException($"'{other.Name}' is already installed as {other.Spec}, which is the same repository. Use {other.Spec} instead.");
            }

            op.Report("Looking up the package...");
            await RefuseIfNoPackageFileAsync(impl, spec, version, cancel);
            op.Report("Downloading the package...");
            StagedPackage probe = await _installer.StageAsync(null, spec, version, cancel);
            string name = probe.Name;
            _installer.Discard(probe);

            if (Find(name) is { } existing)
            {
                if (existing.Source == PackageSource.Local || existing.State == FolderState.Local)
                    throw new PackageException($"'{name}' is already a local package in this project.");
                if (existing.State == FolderState.Modified && !overwriteChanges)
                    throw new PackageException($"'{name}' has changes of its own. Review them first, or add it again to replace them.");
            }

            await InstallAsync(op, name, spec, version, writeManifest: true, cancel);
            op.InstalledName = name;
        });
    }

    // Saves downloading a whole repository to find out it is not a package. Anything unclear falls through to the download.
    private static async Task RefuseIfNoPackageFileAsync(IPackageSource source, string spec, string? version, CancellationToken cancel)
    {
        if (source is not IRepositoryIndex index || spec.Contains("?path=", StringComparison.Ordinal)) return;
        IReadOnlyList<string> folders;
        try { folders = await index.FindPackageFoldersAsync(spec, version, cancel); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return; }
        if (folders.Count == 0)
            throw new PackageException("This repo is not a Prowl package: it has no package.json.");
    }

    // A version box left empty, or only spaces, means the default rather than a version named "".
    private static string? Blank(string? version) => string.IsNullOrWhiteSpace(version) ? null : version.Trim();

    private static string? SafeIdentity(string spec)
    {
        try { return PackageSources.For(spec).Identity(spec); }
        catch (PackageException) { return null; }
    }

    private static string? SafeNormalize(string spec)
    {
        try { return PackageSources.For(spec).Normalize(spec); }
        catch (PackageException) { return null; }
    }

    /// <summary>Moves a package to another version, tag, branch or revision.</summary>
    public PackageOperation ChangeVersion(string name, string? reference, bool overwriteChanges = false)
    {
        reference = Blank(reference);
        if (Find(name) is not { Source: PackageSource.Remote } package || package.Spec.Length == 0)
            return Failed($"Change {name}", name, $"'{name}' is not a package installed from a source.");
        if (package.State == FolderState.Modified && !overwriteChanges)
            return Failed($"Change {name}", name, $"'{name}' has changes of its own. Review them first.");

        return Enqueue($"Change {package.Title} to {reference ?? "the default"}", package.Name, async (op, cancel) =>
        {
            await InstallAsync(op, package.Name, PackageSources.For(package.Spec).Normalize(package.Spec), reference, writeManifest: true, cancel);
        });
    }

    private async Task InstallAsync(PackageOperation op, string name, string spec, string? pin, bool writeManifest, CancellationToken cancel)
    {
        op.Report($"Resolving {name}...");
        IReadOnlyList<PlannedPackage> plan = await ResolveAsync(name, spec, pin, cancel);
        IReadOnlyList<PlannedPackage> staging = plan;
        try
        {
            (ProjectManifest manifest, PackageLock lockFile) = ReadState();
            bool bumped = MergeWithInstalled(ref plan, manifest, lockFile);
            op.Report($"Installing {name}...");
            op.BeginCommit();
            try
            {
                CommitPlan(op, plan, manifest, lockFile, writeManifest || bumped, cancel);
                DropUnneeded(op, plan);
            }
            finally { op.EndCommit(); }
        }
        finally
        {
            foreach (PlannedPackage p in staging) _installer.Discard(p.Staged);
        }
    }

    // A package moved to a version that no longer needs a dependency stops holding it, and with remove one nothing needs goes.
    private void DropUnneeded(PackageOperation op, IReadOnlyList<PlannedPackage> plan, bool remove = true)
    {
        try { DropUnneededNow(op, plan, remove); }
        catch (Exception ex) when (IsExpected(ex) && ex is not OperationCanceledException)
        {
            op.Warn($"Packages no longer needed could not be removed: {Describe(ex)}");
        }
    }

    private void DropUnneededNow(PackageOperation op, IReadOnlyList<PlannedPackage> plan, bool remove)
    {
        Reload();
        (ProjectManifest manifest, PackageLock lockFile) = ReadState();
        var unneeded = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool changed = false;
        foreach (PlannedPackage p in plan)
            foreach ((string other, PackageLockEntry entry) in lockFile.Packages)
            {
                if (entry.AddedFor == null || p.Staged.Metadata.Dependencies.ContainsKey(other)) continue;
                if (entry.AddedFor.RemoveAll(a => a.Equals(p.Name, StringComparison.OrdinalIgnoreCase)) == 0) continue;
                changed = true;
                if (entry.AddedFor.Count > 0 || manifest.Dependencies.ContainsKey(other) || unneeded.ContainsKey(other)) continue;
                List<string> stillNeeding = [.. DependentsOf(other).Select(d => d.Name)];
                if (stillNeeding.Count > 0) entry.AddedFor.AddRange(stillNeeding);
                else unneeded[other] = $"Also removed {other}, which {p.Name} {p.Staged.Metadata.Version} no longer needs.";
            }
        if (!changed) return;
        // Saved first, so a removal that fails still leaves the lock saying what needs what.
        _installer.SaveState(lockFile, manifest, writeManifest: false);
        if (unneeded.Count == 0) return;

        if (!remove) op.Note($"No longer needed, and left installed until removed: {string.Join(", ", unneeded.Keys)}.");
        else
        {
            try
            {
                RemoveNow(op, [.. unneeded.Keys], manifest, lockFile);
                foreach (string note in unneeded.Values) op.Note(note);
                return;
            }
            catch (Exception ex) when (IsExpected(ex) && ex is not OperationCanceledException)
            {
                op.Warn($"Packages no longer needed could not be removed ({string.Join(", ", unneeded.Keys)}): {Describe(ex)}");
            }
        }
        WarnOutOfRange(op, unneeded.Keys);
    }

    // A package left installed that nothing needs may no longer accept the versions now installed beside it.
    private void WarnOutOfRange(PackageOperation op, IEnumerable<string> names)
    {
        PackageLock lockFile = ReadState().Lock;
        foreach (string name in names)
        {
            if (!PackageDescriptor.IsValidName(name) || PackageDescriptor.TryRead(Layout.FolderOf(name), out _) is not { } descriptor) continue;
            foreach ((string dep, PackageDependency wanted) in descriptor.Dependencies)
            {
                if (wanted.Range == null || lockFile.Packages.GetValueOrDefault(dep) is not { Spec.Length: > 0, Resolved: { } resolved } installed) continue;
                bool satisfied;
                try { satisfied = PackageSources.For(installed.Spec).Satisfies(resolved, wanted.Range); }
                catch (PackageException) { continue; }
                if (!satisfied)
                    op.Warn($"{name} is still installed but only works with {dep} {wanted.Range}, and {dep} is now {resolved}. Remove {name}.");
            }
        }
    }

    private Task<IReadOnlyList<PlannedPackage>> ResolveAsync(string name, string spec, string? pin, CancellationToken cancel)
        => new PackageResolver(_installer).ResolveAsync(new Dictionary<string, PackageDependency> { [name] = new(spec, pin) }, cancel, ReadState().Lock.Packages);

    private void CommitPlan(PackageOperation op, IReadOnlyList<PlannedPackage> plan, ProjectManifest manifest, PackageLock lockFile, bool writeManifest, CancellationToken cancel)
    {
        op.BeginCommit();
        try
        {
            foreach (string note in _installer.Commit(plan, lockFile, manifest, writeManifest, cancel)) op.Note(note);
            RecordNeeds(manifest, lockFile);
        }
        finally { op.EndCommit(); }
        // The files were just written from the source, so they are not modified until a scan says otherwise.
        foreach (PlannedPackage p in plan)
            if (_status.TryGetValue(p.Name, out PackageStatus? status))
            {
                Interlocked.Increment(ref status._generation);
                status.Modified = null;
                status._hashedFingerprint = null;
            }
        Reconcile(plan.Select(p => p.Name));

        try { _installer.Cache.Evict(PackageCache.DefaultMaxBytes, ArchivesInUse(lockFile)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // The lock's record of what needs each dependency, from what the packages installed now depend on. Only read back
    // for a package whose files aren't on disk as the lock has them.
    private void RecordNeeds(ProjectManifest manifest, PackageLock lockFile)
    {
        PackageGraph graph = Graph(manifest, lockFile);
        if (SetNeeds(manifest, lockFile, graph)) _installer.SaveState(lockFile, manifest, writeManifest: false);
    }

    private static bool SetNeeds(ProjectManifest manifest, PackageLock lockFile, PackageGraph graph)
    {
        bool changed = false;
        foreach ((string name, PackageLockEntry entry) in lockFile.Packages)
        {
            if (entry.Spec.Length == 0) continue;
            List<string>? needs = manifest.Dependencies.ContainsKey(name) || graph.NeededBy(name) is not { Count: > 0 } by ? null : [.. by];
            if ((entry.AddedFor ?? []).SequenceEqual(needs ?? [], StringComparer.OrdinalIgnoreCase)) continue;
            entry.AddedFor = needs;
            changed = true;
        }
        return changed;
    }

    // The lock's archive hashes, and the archive actually cached for each entry: one whose bytes differ from the lock but
    // whose files match is what a restore uses.
    private HashSet<string> ArchivesInUse(PackageLock lockFile)
    {
        var keep = lockFile.Packages.Values.Select(e => e.ArchiveHash).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (PackageLockEntry entry in lockFile.Packages.Values.Where(e => e.Spec.Length > 0))
        {
            try
            {
                IPackageSource source = PackageSources.For(entry.Spec);
                if (_installer.Cache.CachedHash(new ResolvedPackage(source.Scheme, entry.Spec, entry.Resolved, entry.Version), source.CacheScope) is { } hash)
                    keep.Add(hash);
            }
            catch (PackageException) { }
        }
        return keep;
    }

    /// <summary>
    /// Checks a resolved plan against what is installed: the same repository under another name is refused, a package
    /// already installed at an equal pin is kept as it is, and one at a different pin that cannot be combined is an error.
    /// A package moved to a newer pin keeps its dependents, and a direct one stays direct with its manifest pin moved too.
    /// Returns whether the manifest changed.
    /// </summary>
    private bool MergeWithInstalled(ref IReadOnlyList<PlannedPackage> plan, ProjectManifest manifest, PackageLock lockFile)
    {
        var result = new List<PlannedPackage>();
        bool manifestChanged = false;
        foreach (PlannedPackage planned in plan)
        {
            PlannedPackage p = planned;
            string identity = PackageSources.For(p.Spec).Identity(p.Spec);
            foreach ((string other, PackageLockEntry entry) in lockFile.Packages)
                if (entry.Spec.Length > 0 && !other.Equals(p.Name, StringComparison.OrdinalIgnoreCase) && SafeIdentity(entry.Spec) == identity)
                    throw new PackageException($"'{p.Name}' is the same package as '{other}' ({entry.Spec}), which is already installed.");

            if (p.AddedFor.Count > 0 && Directory.Exists(Layout.FolderOf(p.Name)) && lockFile.Packages.GetValueOrDefault(p.Name) is not { Spec.Length: > 0 })
            {
                // A folder installed from a source but no longer in the lock is replaced when it came from the same place.
                PackageMarker? marker = PackageMarker.Read(Layout.FolderOf(p.Name));
                if (marker == null)
                    throw new PackageException($"'{p.Name}' is a local package in this project, but {string.Join(", ", p.AddedFor)} needs it from {p.Spec}. Remove or rename the local package first.");
                if (marker.Spec != p.Spec)
                    throw new PackageException($"'{p.Name}' is in this project from {marker.Spec}, but {string.Join(", ", p.AddedFor)} needs it from {p.Spec}. Remove it first.");
            }

            if (p.AddedFor.Count > 0 && lockFile.Packages.TryGetValue(p.Name, out PackageLockEntry? installed) && installed.Spec.Length > 0 && installed.Spec != p.Spec)
                throw new PackageException($"'{p.Name}' is installed from {installed.Spec}, but {string.Join(", ", p.AddedFor)} needs it from {p.Spec}.");

            if (p.AddedFor.Count > 0 && lockFile.Packages.TryGetValue(p.Name, out PackageLockEntry? have) && have.Spec == p.Spec)
            {
                string? combined = PackageSources.For(p.Spec).Reconcile(have.Pin, p.Pin);
                if (combined == null)
                    throw new PackageException($"'{p.Name}' is installed at {have.Pin ?? "the default"}, but {string.Join(", ", p.AddedFor)} needs {p.Pin ?? "the default"}.");
                if (combined == have.Pin)
                {
                    foreach ((string range, string chain) in p.Ranges ?? [])
                        if (!PackageSources.For(p.Spec).Satisfies(have.Resolved, range))
                            throw new PackageException($"'{p.Name}' is installed at {have.Resolved}, but {chain} only works with {range}.");
                    if (have.AddedFor != null || !manifest.Dependencies.ContainsKey(p.Name))
                        have.AddedFor = [.. (have.AddedFor ?? []).Union(p.AddedFor, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
                    if (Directory.Exists(Layout.FolderOf(p.Name))) continue;
                    // In the lock but missing from disk: installed again as what it was.
                    p = p with { AddedFor = have.AddedFor ?? [] };
                }

                // Direct only when the manifest lists it: a lock entry the manifest lost becomes the new dependent's.
                if (manifest.Dependencies.TryGetValue(p.Name, out PackageDependency? listed))
                {
                    p = p with { AddedFor = [] };
                    manifest.Dependencies[p.Name] = listed with { Version = p.Pin };
                    manifestChanged = true;
                }
                else
                {
                    p = p with { AddedFor = [.. (have.AddedFor ?? []).Union(p.AddedFor, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)] };
                }
            }
            result.Add(p);
        }
        CheckInstalledRanges(result, manifest, lockFile);
        plan = result;
        return manifestChanged;
    }

    // The packages staying installed must still accept the versions the plan puts in.
    private void CheckInstalledRanges(IReadOnlyList<PlannedPackage> plan, ProjectManifest manifest, PackageLock lockFile)
    {
        if (!Directory.Exists(Layout.PackagesFolder)) return;
        HashSet<string> dropped = DroppedBy(plan, manifest, lockFile);
        foreach (string folder in Directory.EnumerateDirectories(Layout.PackagesFolder))
        {
            string other = Path.GetFileName(folder);
            if (other.StartsWith('.') || plan.Any(p => p.Name.Equals(other, StringComparison.OrdinalIgnoreCase)) || dropped.Contains(other)) continue;
            if (IsLeftover(other, folder, manifest, lockFile) || PackageDescriptor.TryRead(folder, out _) is not { } descriptor) continue;
            foreach (PlannedPackage p in plan)
            {
                if (!descriptor.Dependencies.TryGetValue(p.Name, out PackageDependency? dep)) continue;
                IPackageSource source = PackageSources.For(p.Spec);
                if (dep.Range != null && !source.Satisfies(p.Staged.Resolved.Resolved, dep.Range))
                    throw new PackageException($"'{p.Name}' would be installed at {p.Staged.Resolved.Resolved}, but the installed '{other}' only works with {dep.Range}.");
                // A pin that can't be combined with the new one is the same conflict the resolver refuses within a plan.
                if (dep.Version != null && p.Pin != null && PackageSources.SchemeOf(dep.Source) == source.Scheme && source.Identity(dep.Source) == source.Identity(p.Spec) && source.Reconcile(dep.Version, p.Pin) == null)
                    throw new PackageException($"'{p.Name}' would be installed at {p.Pin}, but the installed '{other}' needs {dep.Version}.");
            }
        }
    }

    // A folder installed from a source that neither the manifest nor any package in the lock asks for.
    private static bool IsLeftover(string name, string folder, ProjectManifest manifest, PackageLock lockFile)
        => !manifest.Dependencies.ContainsKey(name) && lockFile.Packages.GetValueOrDefault(name)?.AddedFor is not { Count: > 0 }
            && PackageMarker.Read(folder) != null;

    // The installed dependencies only the planned packages added, and that nothing needs once the plan is in.
    private HashSet<string> DroppedBy(IReadOnlyList<PlannedPackage> plan, ProjectManifest manifest, PackageLock lockFile)
    {
        var planned = plan.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var needs = new Dictionary<string, IEnumerable<string>>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(Layout.PackagesFolder))
            foreach (string folder in Directory.EnumerateDirectories(Layout.PackagesFolder))
                if (!Path.GetFileName(folder).StartsWith('.') && PackageDescriptor.TryRead(folder, out _) is { } descriptor)
                    needs[Path.GetFileName(folder)] = descriptor.Dependencies.Keys;
        foreach (PlannedPackage p in plan) needs[p.Name] = p.Staged.Metadata.Dependencies.Keys;

        var dropped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (bool grew = true; grew;)
        {
            grew = false;
            foreach ((string name, PackageLockEntry entry) in lockFile.Packages)
            {
                if (dropped.Contains(name) || planned.Contains(name) || manifest.Dependencies.ContainsKey(name) || entry.AddedFor is not { Count: > 0 }) continue;
                if (!entry.AddedFor.All(a => planned.Contains(a) || dropped.Contains(a))) continue;
                if (needs.Any(n => !dropped.Contains(n.Key) && n.Value.Contains(name, StringComparer.OrdinalIgnoreCase))) continue;
                dropped.Add(name);
                grew = true;
            }
        }
        return dropped;
    }

    // ================================================================
    //  Restoring
    // ================================================================

    /// <summary>Brings back packages whose folder is missing or does not match the lock. <paramref name="only"/> or <paramref name="names"/> narrow it.</summary>
    public PackageOperation RestoreMissing(string? only = null, bool automatic = false, IReadOnlyCollection<string>? names = null)
    {
        List<InstalledPackage> targets = [.. _packages.Where(p => p.Source == PackageSource.Remote && p.State is FolderState.Missing or FolderState.NeedsRestore)
            .Where(p => only == null || p.Name.Equals(only, StringComparison.OrdinalIgnoreCase))
            .Where(p => names == null || names.Contains(p.Name, StringComparer.OrdinalIgnoreCase))
            .Where(p => !automatic || !_host.HasUnsavedEdits(Layout.FolderOf(p.Name)))];
        string[] covered = [.. targets.Select(t => t.Name)];

        return Enqueue(only != null ? $"Restore {only}" : "Restore packages", only, async (op, cancel) =>
        {
            // One the user did not ask for, as on opening, never opens a sign-in; a Restore pressed later may.
            using IDisposable? quiet = automatic ? PackageSources.Unattended() : null;
            var failures = new List<string>();
            var restored = new List<string>();
            for (int i = 0; i < targets.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                // Operations queued before this one, or an earlier restore in this one, may have changed the package.
                Reload();
                if (Find(targets[i].Name) is not { Source: PackageSource.Remote, State: FolderState.Missing or FolderState.NeedsRestore } target) continue;
                op.Report($"Restoring {target.Name} ({i + 1} of {targets.Count})", (float)i / targets.Count);
                try
                {
                    if (await RestoreOneAsync(op, target, automatic, cancel)) restored.Add(target.Name);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (IsExpected(ex) || ex is NotNowException)
                {
                    failures.Add($"{target.Name}: {Describe(ex)}");
                    op.Warn($"{target.Name} could not be restored: {Describe(ex)}");
                }
            }
            if (failures.Count > 0) throw new PackageException(string.Join(Environment.NewLine, failures));
        }, covered, stepwise: true);
    }

    private async Task<bool> RestoreOneAsync(PackageOperation op, InstalledPackage target, bool automatic, CancellationToken cancel)
    {
        (ProjectManifest manifest, PackageLock lockFile) = ReadState();
        string name = target.Name;
        string folder = Layout.FolderOf(name);
        IPackageSource impl = PackageSources.For(target.Spec);
        string spec = impl.Normalize(target.Spec);

        // Without its package.json there is no package left to keep, so it is replaced; what is left goes to the backup folder.
        if (Directory.Exists(folder) && File.Exists(Path.Combine(folder, PackageDescriptor.FileName))
            && PackageInstaller.InstalledHash(folder, lockFile.Packages.GetValueOrDefault(name)) is { } installedHash
            && PackageFiles.ContentHash(folder, cancel) != installedHash)
        {
            IReadOnlyList<string> changed;
            try { changed = await ChangedFilesAsync(name, cancel); }
            // What was installed here can't be fetched as it was any more, so the edits are asked about without a list.
            catch (PackageVerificationException) { changed = []; }
            ChangedFilesChoice choice = await _host.AskAboutChangedFilesAsync(name, changed, cancel);
            switch (choice)
            {
                case ChangedFilesChoice.Keep: SetEditableNow(name, true); return false;
                case ChangedFilesChoice.MakeLocalCopy: MakeLocalNow(name); return false;
                case ChangedFilesChoice.Later: return false;
            }
        }

        IReadOnlyList<PlannedPackage> plan;
        bool fromLock = lockFile.Packages.TryGetValue(name, out PackageLockEntry? entry) && entry.Spec == spec && entry.Pin == target.Pin;
        // A dependency restored, from the lock or resolved again, stays one: of the packages that need it now, else of
        // those the lock names.
        IReadOnlyList<string> neededBy = manifest.Dependencies.ContainsKey(name) ? []
            : target.AddedFor.Count > 0 ? target.AddedFor : entry?.AddedFor ?? [];
        if (fromLock)
        {
            StagedPackage staged = await _installer.StageLockedAsync(name, entry!, cancel);
            plan = [new PlannedPackage(name, spec, entry!.Pin, staged, [.. neededBy])];
        }
        else
        {
            plan = await ResolveAsync(name, spec, target.Pin, cancel);
            if (neededBy.Count > 0)
                plan = [.. plan.Select(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ? p with { AddedFor = [.. neededBy] } : p)];
        }

        IReadOnlyList<PlannedPackage> staging = plan;
        try
        {
            bool bumped = !fromLock && MergeWithInstalled(ref plan, manifest, lockFile);
            op.BeginCommit();
            try
            {
                CommitPlan(op, plan, manifest, lockFile, writeManifest: bumped, cancel);
                if (!fromLock) DropUnneeded(op, plan, remove: !automatic);
            }
            finally { op.EndCommit(); }
        }
        finally { foreach (PlannedPackage p in staging) _installer.Discard(p.Staged); }
        return true;
    }

    /// <summary>Puts a package back as the lock has it. Its changed files are kept in the backup folder.</summary>
    public PackageOperation DiscardChanges(string name)
    {
        if (Find(name) is not { Source: PackageSource.Remote } package)
            return Failed($"Discard changes to {name}", name, $"'{name}' is not a package installed from a source.");

        return Enqueue($"Discard changes to {package.Title}", package.Name, async (op, cancel) =>
        {
            (ProjectManifest manifest, PackageLock lockFile) = ReadState();
            PackageLockEntry entry = lockFile.Packages.GetValueOrDefault(package.Name)
                ?? throw new PackageException($"'{package.Name}' is not in the lock file, so there is nothing to put back.");
            StagedPackage staged = await _installer.StageLockedAsync(package.Name, entry, cancel);
            var plan = new[] { new PlannedPackage(package.Name, entry.Spec, entry.Pin, staged, entry.AddedFor ?? []) };
            try { CommitPlan(op, plan, manifest, lockFile, writeManifest: false, cancel); }
            finally { _installer.Discard(staged); }
        });
    }

    /// <summary>The files of a package that differ from what the lock installed, as relative paths.</summary>
    internal async Task<IReadOnlyList<string>> ChangedFilesAsync(string name, CancellationToken cancel)
    {
        (_, PackageLock lockFile) = ReadState();
        string folder = Layout.FolderOf(name);
        if (!lockFile.Packages.TryGetValue(name, out PackageLockEntry? entry)) return [];

        // The folder is compared with what it was installed as, which after a pull may not be what the lock now names.
        if (PackageMarker.Read(folder) is { } marker && (marker.Spec != entry.Spec || marker.Resolved != entry.Resolved))
            entry = new PackageLockEntry { Spec = marker.Spec, Pin = marker.Pin, Resolved = marker.Resolved, Converter = marker.Converter, ContentHash = marker.ContentHash };

        StagedPackage staged = await _installer.StageLockedAsync(name, entry, cancel);
        try
        {
            var original = PackageFiles.ContentFiles(staged.Folder).ToHashSet(StringComparer.Ordinal);
            var current = PackageFiles.ContentFiles(folder).ToHashSet(StringComparer.Ordinal);
            var changed = new List<string>();
            foreach (string file in original.Union(current).Order(StringComparer.Ordinal))
            {
                if (!original.Contains(file) || !current.Contains(file)) { changed.Add(file); continue; }
                if (!SameContent(Path.Combine(staged.Folder, file), Path.Combine(folder, file))) changed.Add(file);
            }
            return changed;
        }
        finally { _installer.Discard(staged); }
    }

    // Equal bytes, or equal as text once CRLF is read as LF, as the content hash does.
    private static bool SameContent(string a, string b)
    {
        byte[] x = File.ReadAllBytes(a), y = File.ReadAllBytes(b);
        if (x.AsSpan().SequenceEqual(y)) return true;
        if (x.AsSpan(0, Math.Min(x.Length, 8000)).IndexOf((byte)0) >= 0) return false;
        return WithoutCrlf(x).AsSpan().SequenceEqual(WithoutCrlf(y));
    }

    private static byte[] WithoutCrlf(byte[] bytes)
    {
        var result = new List<byte>(bytes.Length);
        for (int i = 0; i < bytes.Length; i++)
            if (bytes[i] != (byte)'\r' || i + 1 >= bytes.Length || bytes[i + 1] != (byte)'\n') result.Add(bytes[i]);
        return [.. result];
    }

    // ================================================================
    //  Removing
    // ================================================================

    /// <summary>
    /// Removes a package, and the dependencies only it brought in. The files of a local package, or of a package with
    /// changes of its own, are kept in the backup folder.
    /// </summary>
    public PackageOperation Remove(string name)
    {
        if (Find(name) is not { } package) return Failed($"Remove {name}", name, $"'{name}' is not installed.");
        if (DependentsOf(package.Name) is { Count: > 0 } dependents)
            return Failed($"Remove {package.Title}", package.Name, NeededMessage(package.Title, dependents));

        return Enqueue($"Remove {package.Title}", package.Name, (op, cancel) =>
        {
            // An operation queued before this one may have installed something that needs it.
            if (DependentsOf(package.Name) is { Count: > 0 } now) throw new PackageException(NeededMessage(package.Title, now));
            (ProjectManifest manifest, PackageLock lockFile) = ReadState();
            RemoveNow(op, [package.Name], manifest, lockFile);
            return Task.CompletedTask;
        });
    }

    // Removes the packages in remove and whatever only they needed, each folder set aside until the lock is saved.
    private void RemoveNow(PackageOperation op, List<string> remove, ProjectManifest manifest, PackageLock lockFile)
    {
        for (int i = 0; i < remove.Count; i++)
        {
            foreach ((string other, PackageLockEntry entry) in lockFile.Packages.ToList())
            {
                if (entry.AddedFor == null) continue;
                int at = entry.AddedFor.FindIndex(a => a.Equals(remove[i], StringComparison.OrdinalIgnoreCase));
                if (at < 0) continue;
                entry.AddedFor.RemoveAt(at);
                if (entry.AddedFor.Count > 0 || manifest.Dependencies.ContainsKey(other) || remove.Contains(other, StringComparer.OrdinalIgnoreCase)) continue;
                // Another package that lists it, a local one say, still needs it and becomes what it was added for.
                List<string> stillNeeding = [.. DependentsOf(other).Select(d => d.Name).Where(d => !remove.Contains(d, StringComparer.OrdinalIgnoreCase))];
                if (stillNeeding.Count > 0)
                {
                    entry.AddedFor.AddRange(stillNeeding);
                    continue;
                }
                remove.Add(other);
                op.Note($"Also removed {other}, which only {remove[i]} needed.");
            }
        }

        op.BeginCommit();
        try
        {
            List<PackageInstaller.SetAside> aside = _installer.MoveAside(remove.Where(Layout.IsChildFolder), lockFile, removing: true);
            try
            {
                foreach (string n in remove)
                {
                    manifest.Dependencies.Remove(n);
                    manifest.Editable.Remove(n);
                    manifest.EditorOnly.Remove(n);
                    lockFile.Packages.Remove(n);
                }
                _installer.SaveState(lockFile, manifest, writeManifest: true);
            }
            catch
            {
                PackageInstaller.PutBack(aside);
                throw;
            }
            PackageInstaller.MarkRemovalSaved(aside);
            var notes = new List<string>();
            _installer.Retire(aside, notes);
            foreach (string note in notes) op.Note(note);
        }
        finally { op.EndCommit(); }
        Reconcile(remove);
    }

    private static string NeededMessage(string title, IReadOnlyList<InstalledPackage> dependents)
        => $"{title} can't be removed: {string.Join(", ", dependents.Select(d => d.Title))} needs it.";

    // ================================================================
    //  Looking for changes
    // ================================================================

    private readonly object _modifiedScanLock = new();
    private Task? _modifiedScan;

    internal Func<string, CancellationToken, string> ContentHasher { get; set; } = PackageFiles.ContentHash;

    /// <summary>
    /// Compares each installed package's files with the lock, skipping folders whose quick fingerprint is unchanged. A call
    /// while a scan is running gets that scan.
    /// </summary>
    public Task RefreshModifiedAsync(CancellationToken cancel = default)
    {
        lock (_modifiedScanLock)
        {
            if (_modifiedScan is { IsCompleted: false } running) return running;
            return _modifiedScan = ScanModifiedAsync(cancel);
        }
    }

    private Task ScanModifiedAsync(CancellationToken cancel)
    {
        return Task.Run(() =>
        {
            bool changed = false;
            foreach (InstalledPackage p in _packages.Where(p => p.Source == PackageSource.Remote && p.State is FolderState.Ok or FolderState.Modified))
            {
                cancel.ThrowIfCancellationRequested();
                if (IsBusy || p.Folder == null || !Directory.Exists(p.Folder)) continue;
                if ((PackageMarker.Read(p.Folder)?.ContentHash ?? p.InstalledHash) is not { } installed) continue;
                PackageStatus status = _status.GetOrAdd(p.Name, _ => new PackageStatus());
                int generation = Volatile.Read(ref status._generation);
                string fingerprint = PackageFiles.QuickFingerprint(p.Folder);
                if (fingerprint == status._hashedFingerprint && status._hashedAgainst == installed) continue;

                bool modified = ContentHasher(p.Folder, cancel) != installed;
                // An operation that started meanwhile, or came and went, may have replaced the folder: its answer is stale.
                if (IsBusy) break;
                if (Volatile.Read(ref status._generation) != generation) continue;
                if (PackageMarker.Read(p.Folder)?.ContentHash is { } now && now != installed) continue;
                changed |= status.Modified != modified;
                status.Modified = modified;
                status._hashedFingerprint = fingerprint;
                status._hashedAgainst = installed;
            }
            if (changed) Reload();
        }, cancel);
    }

    /// <summary>
    /// Asks each source for newer versions of the installed packages. An <paramref name="unattended"/> check, one the
    /// user did not ask for, never prompts for a sign-in.
    /// </summary>
    public async Task CheckForUpdatesAsync(IEnumerable<string>? names = null, CancellationToken cancel = default, bool unattended = false)
    {
        Interlocked.Increment(ref _updateChecks);
        try
        {
            using (ForProject())
            using (unattended ? PackageSources.Unattended() : null)
                await CheckEachForUpdatesAsync(names, cancel);
        }
        finally { Interlocked.Decrement(ref _updateChecks); }
    }

    private async Task CheckEachForUpdatesAsync(IEnumerable<string>? names, CancellationToken cancel)
    {
        HashSet<string>? wanted = names == null ? null : new(names, StringComparer.OrdinalIgnoreCase);
        foreach (InstalledPackage p in _packages.Where(p => p.Source == PackageSource.Remote && p.Spec.Length > 0 && (wanted == null || wanted.Contains(p.Name))))
        {
            cancel.ThrowIfCancellationRequested();
            string? scheme = PackageSources.SchemeOf(p.Spec);
            if (scheme == null || !PackageSources.IsEnabled(scheme)) continue;
            PackageStatus status = _status.GetOrAdd(p.Name, _ => new PackageStatus());
            try
            {
                IPackageSource impl = PackageSources.For(p.Spec);
                string spec = impl.Normalize(p.Spec);
                IReadOnlyList<string> versions = await impl.ListVersionsAsync(spec, cancel);
                status.AvailableVersions = [.. PackageVersion.NewestFirst(versions)];
                status.LatestVersion = PackageVersion.Latest(await impl.UpdateCandidatesAsync(spec, versions, cancel));
                if (PackageVersion.ParseOrNull(p.Pin) is { } current && PackageVersion.ParseOrNull(status.LatestVersion) is { } latest)
                    status.UpdateAvailable = latest > current;
                else
                {
                    ResolvedPackage resolved = await impl.ResolveAsync(spec, p.Pin, cancel);
                    status.UpdateAvailable = p.Resolved != null && resolved.Resolved != p.Resolved;
                }
                status.UpdateCheckError = null;
            }
            catch (PackageRateLimitException ex)
            {
                status.UpdateCheckError = ex.Message;
                status.RetryAfter = ex.ResetsAt;
            }
            catch (Exception ex) when (!cancel.IsCancellationRequested)
            {
                if (!IsExpected(ex)) Runtime.Debug.LogException($"[Packages] Checking {p.Name} for updates failed unexpectedly", ex);
                status.UpdateCheckError = Describe(ex);
            }
            status.LastChecked = DateTime.Now;
        }
    }

    private int _updateChecks;

    public bool IsCheckingForUpdates => Volatile.Read(ref _updateChecks) > 0;

    // ================================================================
    //  Browsing
    // ================================================================

    public Task<IReadOnlyList<string>> VersionsAsync(string source, CancellationToken cancel = default)
    {
        using IDisposable project = ForProject();
        IPackageSource impl = PackageSources.For(source.Trim());
        return impl.ListVersionsAsync(impl.Normalize(source.Trim()), cancel);
    }

    public Task<IReadOnlyList<CatalogEntry>> SearchAsync(string scheme, string query, bool includePreRelease, int skip, int take, CancellationToken cancel = default)
        => PackageSources.For(scheme + ":") is IPackageCatalog catalog
            ? catalog.SearchAsync(query, includePreRelease, skip, take, cancel)
            : throw new PackageException($"The '{scheme}' source has no catalog to search.");

    /// <summary>Starts a restore when the setting is Automatic and something needs it; null otherwise.</summary>
    public PackageOperation? RestoreOnOpen()
    {
        if (RestoreMode == RestoreOnOpenMode.Manual) return null;
        return _packages.Any(p => p.Source == PackageSource.Remote && p.State is FolderState.Missing or FolderState.NeedsRestore)
            ? RestoreMissing(automatic: true)
            : null;
    }
}
