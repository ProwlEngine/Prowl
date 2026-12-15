// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Prowl.Editor.Packages;

/// <summary>One step of a package operation, committed whole. A crash is finished or undone on the next start from the journal.</summary>
internal sealed class PackageTransaction
{
    private readonly PackageManager _manager;
    private readonly PackageInstaller _installer;
    private readonly string? _manifestText;
    private readonly string? _lockText;
    private readonly List<PackageInstaller.SetAside> _aside = [];
    private readonly List<PackageInstaller.SetAside> _dropAside = [];
    private readonly List<(string Name, string From)> _placed = [];
    private readonly List<PlannedPackage> _installs = [];
    private readonly List<string> _removed = [];
    private readonly List<string> _dropped = [];
    private readonly List<string> _dropNotes = [];
    private PackageGraph? _before;

    public PackageTransaction(PackageManager manager, PackageInstaller installer)
    {
        _manager = manager;
        _installer = installer;
        Notes.AddRange(installer.Recover(leftovers: false));
        if (installer.HasJournal)
            throw new PackageException("An earlier package change could not be finished or undone. Close programs using the Packages folder, then try again.");
        (_manifestText, _lockText) = manager.ReadStateText();
        (Manifest, Lock) = manager.ParseState(_manifestText, _lockText);
    }

    public ProjectManifest Manifest { get; }
    public PackageLock Lock { get; }

    public bool WritesManifest { get; set; }

    public List<string> Notes { get; } = [];

    public Exception? DropFailure { get; private set; }

    public IReadOnlyList<PlannedPackage> Installed => _installs;
    public IReadOnlyList<string> Dropped => _dropped;

    public List<string> KeptUnneeded { get; } = [];

    public IEnumerable<string> Changed => _placed.Select(p => p.Name).Concat(_removed).Concat(DropFailure == null ? _dropped : []);

    public PackageGraph Before => _before ??= Graph(_manager.ParseState(_manifestText, _lockText));

    private PackageGraph Graph((ProjectManifest Manifest, PackageLock Lock) state) => _manager.Graph(state.Manifest, state.Lock);

    public void Install(IReadOnlyList<PlannedPackage> plan, bool listed, CancellationToken cancel)
    {
        Dictionary<string, string> hashes = _installer.Prepare(plan, Manifest, cancel);
        foreach (PlannedPackage p in plan)
        {
            SetAside(_aside, p.Name);
            _placed.Add((p.Name, p.Staged.Folder));
            _installs.Add(p);
            // The lock keeps what everyone else installs.
            bool standIn = Lock.Packages.TryGetValue(p.Name, out PackageLockEntry? locked) && locked.Resolved != p.Staged.Resolved.Resolved
                && BundledPackages.StandInFor(p.Name, locked)?.Version == p.Staged.Resolved.Resolved;
            if (!standIn) Lock.Packages[p.Name] = new PackageLockEntry
            {
                Spec = p.Spec,
                Pin = p.Pin,
                Resolved = p.Staged.Resolved.Resolved,
                Version = p.Staged.Metadata.Version,
                Converter = PackageInstaller.ConverterOf(p),
                ArchiveHash = p.Staged.ArchiveHash,
                ContentHash = hashes[p.Name],
                AddedFor = p.AddedFor.Count > 0 ? [.. p.AddedFor] : null,
            };
            // An existing manifest entry keeps its spelling and range, only its version moved, while the range admits it.
            if (listed && p.AddedFor.Count == 0)
                Manifest.Dependencies[p.Name] = Manifest.Dependencies.TryGetValue(p.Name, out PackageDependency? had) && SameSource(had.Source, p.Spec)
                    && (had.Range == null ? had.Version == null || p.Pin != null : PackageSources.For(p.Spec).Satisfies(p.Staged.Resolved.Resolved, had.Range))
                    ? had with { Version = p.Pin }
                    : Added(p);
        }
        if (listed)
            foreach (PlannedPackage p in plan) Manifest.RemovedDefaults.Remove(p.Name);
        WritesManifest |= listed;
    }

    // A package of Prowl's own added at no particular version follows the one it got.
    private static PackageDependency Added(PlannedPackage p)
        => new(p.Spec, p.Pin, p.Pin == null && p.Spec.StartsWith(ProwlSource.Prefix, StringComparison.Ordinal) ? BundledPackages.RangeFrom(p.Staged.Resolved.Resolved) : null);

    private static bool SameSource(string listed, string spec)
    {
        try { return PackageSources.For(spec).Normalize(listed) == spec; }
        catch (PackageException) { return false; }
    }

    public void Place(string name, string folder) => _placed.Add((name, folder));

    public void Remove(IEnumerable<string> names)
    {
        foreach (string name in names)
        {
            SetAside(_aside, name);
            _removed.Add(name);
            Forget(name);
        }
        WritesManifest = true;
    }

    // Like Remove, but when a folder can't be moved they all stay installed and the rest goes ahead.
    public void Drop(IEnumerable<string> names, IEnumerable<string> notes)
    {
        _dropped.AddRange(names);

        // All or none, as hashing a folder can fail partway. A folder that can't be read can't be moved either, so a
        // failure here keeps them all installed, as one while committing does.
        var aside = new List<PackageInstaller.SetAside>();
        try { foreach (string name in names) SetAside(aside, name); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            KeepDropped(ex);
            return;
        }
        _dropAside.AddRange(aside);
        _dropNotes.AddRange(notes);
    }

    private void SetAside(List<PackageInstaller.SetAside> into, string name)
    {
        string folder = _manager.Layout.FolderOf(name);
        if (_manager.Layout.IsChildFolder(name) && Directory.Exists(folder))
            into.Add(new(name, PackageInstaller.KeepsOld(folder)));
    }

    private void Forget(string name)
    {
        if (Manifest.Dependencies.TryGetValue(name, out PackageDependency? listed) && listed.Source.StartsWith(ProwlSource.Prefix, StringComparison.Ordinal))
            Manifest.RemovedDefaults.Add(name);
        Manifest.Dependencies.Remove(name);
        Manifest.Editable.Remove(name);
        Manifest.EditorOnly.Remove(name);
        Lock.Packages.Remove(name);
    }

    public void Commit()
    {
        try { _installer.ClearAside(_dropAside.Select(a => a.Name), Notes); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { KeepDropped(ex); }
        var journal = new PackageInstaller.Journal
        {
            Aside = [.. _aside, .. _dropAside],
            Placed = [.. _placed.Select(p => p.Name)],
            Files = { [Path.GetFileName(_manager.Layout.LockPath)] = _lockText },
        };
        if (WritesManifest || _dropped.Count > 0) journal.Files[Path.GetFileName(_manager.Layout.ManifestPath)] = _manifestText;

        _installer.Begin(journal, Notes);
        try
        {
            foreach (PackageInstaller.SetAside a in _aside) _installer.MoveAside(a.Name);
            DropOrKeep(journal);
            foreach ((string name, string from) in _placed) _installer.Place(name, from);

            SetNeeds(Lock, _manager.Needs(Manifest, Lock));
            string lockText = Lock.ToText();
            if (lockText != (_lockText ?? new PackageLock().ToText())) PackageJson.WriteAtomic(_manager.Layout.LockPath, lockText);
            if (WritesManifest) Manifest.Save(_manager.Layout.ManifestPath);
            _installer.MarkCommitted(journal);
        }
        catch
        {
            _installer.RollBack(journal);
            throw;
        }
        _installer.Finish(journal, Notes);

        Notes.AddRange(AlsoInstalledNotes());
        Notes.AddRange(_dropNotes);
    }

    private const int ListedNames = 3;

    // One note per set of packages that pulled the extras in, naming only those, not the extras between.
    private List<string> AlsoInstalledNotes()
    {
        Dictionary<string, PlannedPackage> added = _installs.Where(p => p.AddedFor.Count > 0)
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        SortedSet<string> RootsOf(string name)
        {
            var roots = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name };
            var queue = new Queue<string>(added[name].AddedFor);
            while (queue.TryDequeue(out string? by))
            {
                if (!seen.Add(by)) continue;
                if (added.TryGetValue(by, out PlannedPackage? between)) foreach (string up in between.AddedFor) queue.Enqueue(up);
                else roots.Add(by);
            }
            return roots;
        }

        var notes = new List<string>();
        foreach (var group in added.Values.GroupBy(p => string.Join(", ", RootsOf(p.Name)), StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            string needs = group.Key.Length > 0 ? group.Key : string.Join(", ", group.First().AddedFor);
            PlannedPackage[] packages = [.. group.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];
            if (packages.Length == 1)
            {
                notes.Add($"Also installed {packages[0].Name} {packages[0].Staged.Metadata.Version}, which {needs} needs.");
                continue;
            }
            string names = string.Join(", ", packages.Take(ListedNames).Select(p => p.Name));
            string more = packages.Length > ListedNames ? $" and {packages.Length - ListedNames} more" : "";
            notes.Add($"Also installed {packages.Length} packages, which {needs} needs: {names}{more}.");
        }
        return notes;
    }

    private void DropOrKeep(PackageInstaller.Journal journal)
    {
        if (DropFailure != null) return;
        try
        {
            foreach (PackageInstaller.SetAside a in _dropAside) _installer.MoveAside(a.Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            foreach (PackageInstaller.SetAside a in _dropAside)
            {
                try { _installer.PutBack(a.Name); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            journal.Aside.RemoveAll(_dropAside.Contains);
            KeepDropped(ex);
            return;
        }
        foreach (string name in _dropped) Forget(name);
        if (_dropped.Count > 0) WritesManifest = true;
    }

    private void KeepDropped(Exception ex)
    {
        DropFailure ??= ex;
        _dropAside.Clear();
        _dropNotes.Clear();
    }

    // A direct entry's too: it is still an edge from a package whose files aren't as the lock has them.
    private static void SetNeeds(PackageLock lockFile, PackageGraph graph)
    {
        foreach ((string name, PackageLockEntry entry) in lockFile.Packages)
        {
            if (entry.Spec.Length == 0) continue;
            List<string>? needs = graph.NeededBy(name) is { Count: > 0 } by ? [.. by] : null;
            if (!(entry.AddedFor ?? []).SequenceEqual(needs ?? [], StringComparer.OrdinalIgnoreCase)) entry.AddedFor = needs;
        }
    }
}
