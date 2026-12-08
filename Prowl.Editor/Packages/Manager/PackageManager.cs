// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Editor.Projects;

namespace Prowl.Editor.Packages;

/// <summary>Whether packages are restored when a project opens.</summary>
public enum RestoreOnOpenMode { Automatic, Manual }

/// <summary>What one look at the package files found: whether they were read again, and whether the compile's inputs changed.</summary>
public readonly record struct PackageChanges(bool Reloaded, bool CompileInputs);

/// <summary>
/// The project's packages: what the manifest asks for, what the lock says was installed, and what is on disk. Every
/// change runs as a <see cref="PackageOperation"/> on a background thread, one at a time. The installed list is an
/// immutable snapshot replaced after each change, safe to read from the UI every frame.
/// </summary>
public sealed partial class PackageManager : IDisposable
{
    private const int KeptOperations = 30;

    private static PackageManager? s_instance;
    private static readonly object s_instanceLock = new();

    /// <summary>The package manager of the open project, or null when none is open.</summary>
    public static PackageManager? Instance => s_instance;

    /// <summary>One editor preference, per user: restore on open, or leave packages missing until asked.</summary>
    public static RestoreOnOpenMode RestoreMode { get; set; } = RestoreOnOpenMode.Automatic;

    public Project? Project { get; }
    internal PackageLayout Layout { get; }

    public string ManifestPath => Layout.ManifestPath;
    public string LockPath => Layout.LockPath;
    public string BackupRoot => Layout.BackupFolder;

    private readonly IPackageHost _host;
    private readonly PackageInstaller _installer;
    private readonly CancellationTokenSource _closing = new();
    private readonly object _queueLock = new();
    private readonly List<PackageOperation> _operations = [];
    private Task _tail = Task.CompletedTask;
    private int _builds;
    private bool _disposed;

    private volatile IReadOnlyList<InstalledPackage> _packages = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, PackageStatus> _status = new(StringComparer.OrdinalIgnoreCase);
    private string? _loadError;
    private string? _loadErrorFile;
    private bool _loadFailedOnAccess;
    private long _revision;
    private readonly object _reloadLock = new();

    /// <summary>For tests and headless use: a manager over a layout, without a <see cref="Projects.Project"/>.</summary>
    internal PackageManager(PackageLayout layout, IPackageHost host, PackageCache cache, Project? project = null)
    {
        Layout = layout;
        Project = project;
        _host = host;
        _installer = new PackageInstaller(layout, cache, host.ImporterLookup());
    }

    /// <summary>Opens the package manager of <paramref name="project"/>. <paramref name="cache"/> and <paramref name="sources"/> are for tests.</summary>
    public static PackageManager Attach(Project project, IPackageHost host, string? cacheRoot = null, IEnumerable<IPackageSource>? sources = null)
    {
        PackageSources.EnsureDefaults();
        foreach (IPackageSource source in sources ?? []) PackageSources.Register(source);
        var layout = new PackageLayout(project.PackagesPath, project.AssetsPath, project.LibraryPath);
        PackageCache.PrivateRoot = cacheRoot;
        var manager = new PackageManager(layout, host, new PackageCache(cacheRoot ?? PackageCache.DefaultRoot()), project);
        lock (s_instanceLock)
        {
            s_instance?.Dispose();
            s_instance = manager;
        }
        manager.Start();
        return manager;
    }

    public static void Detach()
    {
        lock (s_instanceLock)
        {
            s_instance?.Dispose();
            s_instance = null;
        }
    }

    internal void Start()
    {
        // Only while no other editor or build is mid-install: the staging folder is theirs too.
        try
        {
            using (PackageOperationLock.Acquire(Layout.OperationLockPath))
            {
                _installer.CleanStaging();
                foreach (string note in _installer.Recover())
                    Runtime.Debug.LogWarning($"[Packages] {note}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PackageException) { }
        _compileStamp = CompileStamp();
        Reload();
        SyncMarkers();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _closing.Cancel();
        lock (_operations)
            foreach (PackageOperation operation in _operations)
                operation.Cancel();
        Task tail;
        lock (_queueLock) tail = _tail;
        bool finished;
        try { finished = tail.Wait(TimeSpan.FromSeconds(30)); }
        catch (Exception) { finished = true; }
        // An operation still running past the wait keeps reading the token, so it is only let go once nothing can.
        if (finished) _closing.Dispose();
    }

    // ================================================================
    //  Reading
    // ================================================================

    public IReadOnlyList<InstalledPackage> Packages => _packages;
    public long Revision => Interlocked.Read(ref _revision);

    /// <summary>Why the manifest or lock could not be read, or null.</summary>
    public string? LoadError => _loadError;
    public string? LoadErrorFile => _loadErrorFile;

    public PackageBlock Block => _loadErrorFile != null ? PackageBlock.Unreadable : _builds > 0 ? PackageBlock.Busy : PackageBlock.None;

    public InstalledPackage? Find(string name)
        => _packages.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public InstalledPackage? FindContaining(string assetPath)
        => _packages.FirstOrDefault(p => p.AssetFolder != null && (assetPath.Equals(p.AssetFolder, StringComparison.OrdinalIgnoreCase)
            || assetPath.StartsWith(p.AssetFolder + "/", StringComparison.OrdinalIgnoreCase)));

    public PackageStatus StatusOf(string name) => _status.TryGetValue(name, out PackageStatus? status) ? status : PackageStatus.s_none;

    /// <summary>The packages that need <paramref name="name"/>: ones the project wants, that list it among their dependencies.</summary>
    public IReadOnlyList<InstalledPackage> DependentsOf(string name)
        => [.. _graph.NeededBy(name).Select(Find).OfType<InstalledPackage>()];

    private volatile PackageGraph _graph = PackageGraph.Empty;

    /// <summary>The packages at the top of every chain that needs <paramref name="name"/>: the ones no other package needs.</summary>
    public IReadOnlyList<InstalledPackage> TopLevelDependentsOf(string name)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name };
        var top = new List<InstalledPackage>();
        var queue = new Queue<InstalledPackage>(DependentsOf(name));
        while (queue.TryDequeue(out InstalledPackage? p))
        {
            if (!seen.Add(p.Name)) continue;
            IReadOnlyList<InstalledPackage> above = DependentsOf(p.Name);
            if (above.Count == 0) top.Add(p);
            foreach (InstalledPackage a in above) queue.Enqueue(a);
        }
        return top;
    }

    /// <summary>Reads the manifest, the lock and the package folders again.</summary>
    public void Reload()
    {
        lock (_reloadLock)
            using (ForProject()) ReloadNow();
    }

    /// <summary>Makes relative local package paths start from this project for the work inside the scope.</summary>
    internal IDisposable ForProject() => PackageSources.ForProject(Path.GetDirectoryName(Path.GetFullPath(Layout.PackagesFolder))!);

    private void ReloadNow()
    {
        ProjectManifest manifest;
        PackageLock lockFile;
        try
        {
            (manifest, lockFile) = ReadState();
            _loadError = null;
            _loadErrorFile = null;
            _loadFailedOnAccess = false;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            string file = File.Exists(Layout.ManifestPath) && !ex.Message.Contains("packages-lock", StringComparison.OrdinalIgnoreCase) ? Layout.ManifestPath : Layout.LockPath;
            _loadError = $"{Path.GetFileName(file)} could not be read: {ex.Message}";
            _loadErrorFile = file;
            _loadFailedOnAccess = ex is IOException or UnauthorizedAccessException;
            Publish([]);
            return;
        }

        PackageGraph graph = Graph(manifest, lockFile);
        var list = new List<InstalledPackage>();
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach ((string name, PackageDependency dep) in manifest.Dependencies)
        {
            listed.Add(name);
            lockFile.Packages.TryGetValue(name, out PackageLockEntry? entry);
            list.Add(ReadListed(name, dep.Source, dep.Version, entry, manifest, false));
        }

        // A lock entry nothing needs any more (its dependent removed, or only others nothing needs naming it, as a merge
        // can leave) is still shown, so it can be removed.
        foreach ((string name, PackageLockEntry entry) in lockFile.Packages)
        {
            if (listed.Contains(name) || entry.Spec.Length == 0) continue;
            listed.Add(name);
            bool wanted = graph.IsWanted(name);
            list.Add(ReadListed(name, entry.Spec, entry.Pin, entry, manifest, !wanted, wanted ? [.. graph.NeededBy(name)] : null));
        }

        // A dependency the lock doesn't have (removed by hand, lost in a merge, needed by a local package) is installed
        // from what the packages needing it ask for: missing without a folder, to restore with one left from a source.
        foreach (string name in graph.Wanted.Where(n => !listed.Contains(n) && !IsLocalFolder(n, lockFile)).Order(StringComparer.OrdinalIgnoreCase).ToList())
        {
            if (graph.Requests(name).Select(r => r.Declared).FirstOrDefault(d => d.Source.Length > 0) is not { } first) continue;
            VersionChoice? choice = null;
            try { choice = graph.Choose(name, first.Source); }
            catch (PackageException) { }
            listed.Add(name);
            InstalledPackage missing = ReadListed(name, first.Source, choice?.Pin ?? first.Version, null, manifest, false, [.. graph.NeededBy(name)]);
            list.Add(choice?.Conflict == null ? missing : missing with { State = FolderState.Invalid, Problem = choice.Conflict });
        }

        if (Directory.Exists(Layout.PackagesFolder))
        {
            foreach (string folder in Directory.EnumerateDirectories(Layout.PackagesFolder).Order(StringComparer.OrdinalIgnoreCase))
            {
                string name = Path.GetFileName(folder);
                if (listed.Contains(name) || name.StartsWith('.')) continue;
                InstalledPackage? other = ReadUnlisted(name, folder, lockFile);
                if (other == null) continue;
                listed.Add(name);
                list.Add(other);
            }
        }

        Publish(list, graph);
    }

    /// <summary>
    /// What needs what: from the manifest and the project's own packages, through each package's dependencies. Those are
    /// read from its package.json while its folder is what the lock installed, else (missing, or behind a pulled lock)
    /// from what the lock recorded. Packages in <paramref name="gone"/> count as removed; <paramref name="planned"/> gives
    /// the dependencies of packages about to be installed, and <paramref name="extraRoots"/> ones about to be listed.
    /// </summary>
    internal PackageGraph Graph(ProjectManifest manifest, PackageLock lockFile, IReadOnlyCollection<string>? gone = null,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, PackageDependency>>? planned = null, IEnumerable<string>? extraRoots = null)
    {
        bool Gone(string name) => gone != null && gone.Contains(name, StringComparer.OrdinalIgnoreCase);
        var roots = new List<string>(manifest.Dependencies.Keys.Where(n => !Gone(n)));
        roots.AddRange((extraRoots ?? []).Where(n => !Gone(n)));
        if (Directory.Exists(Layout.PackagesFolder))
            foreach (string folder in Directory.EnumerateDirectories(Layout.PackagesFolder))
                if (Path.GetFileName(folder) is var name && !name.StartsWith('.') && !Gone(name) && IsLocalFolder(name, lockFile)) roots.Add(name);

        IEnumerable<(string, PackageDependency)> Edges(string name)
        {
            if (Gone(name)) return [];
            if (planned != null && planned.TryGetValue(name, out IReadOnlyDictionary<string, PackageDependency>? deps))
                return deps.Where(d => !Gone(d.Key)).Select(d => (d.Key, d.Value));
            lockFile.Packages.TryGetValue(name, out PackageLockEntry? entry);
            if (Layout.IsChildFolder(name) && Directory.Exists(Layout.FolderOf(name)))
            {
                string folder = Layout.FolderOf(name);
                PackageMarker? marker = PackageMarker.Read(folder);
                bool asLocked = marker == null || entry is not { Spec.Length: > 0 } || marker.Spec == entry.Spec && marker.Resolved == entry.Resolved;
                if (asLocked && PackageDescriptor.TryRead(folder, out _) is { } descriptor)
                    return descriptor.Dependencies.Where(d => !Gone(d.Key)).Select(d => (d.Key, d.Value));
            }
            // Without its package.json, what it asked for is what the lock installed for it.
            return lockFile.Packages.Where(e => !Gone(e.Key) && e.Value.AddedFor?.Contains(name, StringComparer.OrdinalIgnoreCase) == true)
                .Select(e => (e.Key, new PackageDependency(e.Value.Spec, e.Value.Pin)));
        }
        return PackageGraph.Build(roots, Edges);
    }

    /// <summary>
    /// The graph with what is installed but nothing wanted in <paramref name="wanted"/> (left by an automatic restore, say)
    /// as roots too: while such a package is on disk it still compiles, so what it needs stays. Packages in
    /// <paramref name="planned"/> count as installed.
    /// </summary>
    internal PackageGraph KeptGraph(ProjectManifest manifest, PackageLock lockFile, PackageGraph wanted, IReadOnlyCollection<string>? gone = null,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, PackageDependency>>? planned = null)
        => Graph(manifest, lockFile, gone, planned, Leftovers(wanted, planned?.Keys));

    /// <summary>What needs what as the packages are on disk now, what is installed but not wanted included.</summary>
    internal PackageGraph Needs(ProjectManifest manifest, PackageLock lockFile)
    {
        PackageGraph graph = Graph(manifest, lockFile);
        List<string> leftovers = Leftovers(graph, null);
        return leftovers.Count == 0 ? graph : Graph(manifest, lockFile, extraRoots: leftovers);
    }

    private List<string> Leftovers(PackageGraph wanted, IEnumerable<string>? planned)
    {
        var leftovers = new List<string>((planned ?? []).Where(n => !wanted.IsWanted(n)));
        if (Directory.Exists(Layout.PackagesFolder))
            foreach (string folder in Directory.EnumerateDirectories(Layout.PackagesFolder))
                if (Path.GetFileName(folder) is var name && !name.StartsWith('.') && !wanted.IsWanted(name) && PackageMarker.Read(folder) != null)
                    leftovers.Add(name);
        return leftovers;
    }

    // The project's own package: a folder with a package.json, not installed from a source.
    internal bool IsLocalFolder(string name, PackageLock lockFile)
        => Layout.IsChildFolder(name) && File.Exists(Path.Combine(Layout.FolderOf(name), PackageDescriptor.FileName))
            && PackageMarker.Read(Layout.FolderOf(name)) == null && lockFile.Packages.GetValueOrDefault(name) is not { Spec.Length: > 0 };

    private void Publish(IReadOnlyList<InstalledPackage> list, PackageGraph? graph = null)
    {
        _graph = graph ?? PackageGraph.Empty;
        _packages = list;
        Interlocked.Increment(ref _revision);
    }

    /// <summary>
    /// Looks at the package files once: reloads on a changed manifest, lock, package.json or marker, hashes edited packages
    /// again and tells whether the compile's inputs changed. A call while one runs gets that one.
    /// </summary>
    public Task<PackageChanges> CheckAsync(CancellationToken cancel = default)
    {
        lock (_checkLock)
        {
            if (_check is { IsCompleted: false } running) return running;
            return _check = Task.Run(() => CheckNow(cancel), cancel);
        }
    }

    /// <inheritdoc cref="CheckAsync"/>
    public PackageChanges Check() => CheckAsync().GetAwaiter().GetResult();

    /// <summary>Takes the compile inputs as they are now as seen, as when what changed them is compiled anyway.</summary>
    internal void SettleCompileInputs()
    {
        lock (_checkLock)
        {
            _settled++;
            _compileStamp = CompileStamp() ?? _compileStamp;
        }
    }

    private readonly object _checkLock = new();
    private Task<PackageChanges>? _check;
    private string? _filesStamp;
    private string? _compileStamp;
    private int _settled;

    private PackageChanges CheckNow(CancellationToken cancel)
    {
        bool reloaded = false;
        if (FilesStamp() is { } files && files != _filesStamp)
        {
            Reload();
            reloaded = true;
            // Only once read, so a reload that failed, or met a file in use, is tried again on the next check.
            _filesStamp = _loadFailedOnAccess ? null : files;
        }
        ScanModified(cancel);
        int settled;
        lock (_checkLock) settled = _settled;
        bool compile = false;
        if (CompileStamp() is { } inputs)
            lock (_checkLock)
            {
                // Settled while this was reading: that newer stamp stands.
                if (settled != _settled) return new(reloaded, false);
                compile = _compileStamp != null && inputs != _compileStamp;
                _compileStamp = inputs;
            }
        return new(reloaded, compile);
    }

    // What decides how the packages read: the manifest, the lock, and each package's package.json and marker. Null when a
    // folder moved aside mid-look, as every install does, to be looked at again on the next check.
    private string? FilesStamp()
    {
        try
        {
            var stamp = new System.Text.StringBuilder($"{Stamp(Layout.ManifestPath)}|{Stamp(Layout.LockPath)}");
            if (Directory.Exists(Layout.PackagesFolder))
            {
                stamp.Append('|').Append(Directory.GetLastWriteTimeUtc(Layout.PackagesFolder).Ticks);
                foreach (string folder in Directory.EnumerateDirectories(Layout.PackagesFolder).Order(StringComparer.Ordinal))
                    stamp.Append('|').Append(Stamp(Path.Combine(folder, PackageDescriptor.FileName))).Append(':').Append(Stamp(Path.Combine(folder, FolderLock.FileName)));
            }
            return stamp.ToString();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }

        static string Stamp(string path) => new FileInfo(path) is { Exists: true } info ? info.LastWriteTimeUtc.Ticks + ":" + info.Length : "";
    }

    // What the compile reads outside Assets: which packages are editor only, the lock (whose packages bring weavers and
    // targets) and the project's FodyWeavers.xml. Null while one is in use.
    private string? CompileStamp()
    {
        EditorOnlyPackages editorOnly = EditorOnlyPackages.Read(Layout.ManifestPath);
        if (editorOnly.InUse) return null;
        try
        {
            string fody = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(Layout.PackagesFolder))!, Ember.Weavers.Fody.FodyWeaver.ConfigFile);
            return $"{editorOnly}|{Text(Layout.LockPath)}|{Text(fody)}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }

        static string Text(string path) => File.Exists(path) ? File.ReadAllText(path) : "";
    }

    internal (ProjectManifest Manifest, PackageLock Lock) ReadState()
    {
        (string? manifest, string? lockFile) = ReadStateText();
        return ParseState(manifest, lockFile);
    }

    internal (string? Manifest, string? Lock) ReadStateText()
    {
        string? manifest = File.Exists(Layout.ManifestPath) ? File.ReadAllText(Layout.ManifestPath) : null;
        // The file is told by name, so an unreadable lock is not blamed on the manifest.
        try { return (manifest, File.Exists(Layout.LockPath) ? File.ReadAllText(Layout.LockPath) : null); }
        catch (IOException ex) { throw new IOException($"packages-lock.json: {ex.Message}", ex); }
        catch (UnauthorizedAccessException ex) { throw new UnauthorizedAccessException($"packages-lock.json: {ex.Message}", ex); }
    }

    internal (ProjectManifest Manifest, PackageLock Lock) ParseState(string? manifestText, string? lockText)
    {
        ProjectManifest manifest;
        try { manifest = ProjectManifest.Parse(manifestText, Layout.ManifestPath); }
        catch (JsonException ex) { throw new JsonException($"manifest.json: {ex.Message}", ex); }
        try { return (manifest, PackageLock.Parse(lockText, Layout.LockPath)); }
        catch (JsonException ex) { throw new JsonException($"packages-lock.json: {ex.Message}", ex); }
    }

    private InstalledPackage ReadListed(string name, string source, string? pin, PackageLockEntry? entry, ProjectManifest manifest, bool unlisted,
        List<string>? neededBy = null)
    {
        string folder = Layout.FolderOf(name);
        string scheme = PackageSources.SchemeOf(source) ?? "";
        // A name that isn't a package name may point anywhere ("../x"), so nothing is read from there.
        bool readable = PackageDescriptor.IsValidName(name) && Directory.Exists(folder);
        PackageDescriptor? descriptor = readable ? PackageDescriptor.TryRead(folder, out _) : null;
        PackageMarker? marker = readable ? PackageMarker.Read(folder) : null;

        InstalledPackage Make(FolderState state, string? problem = null) => new()
        {
            Name = name,
            Source = PackageSource.Remote,
            State = state,
            SourceScheme = scheme,
            Spec = source,
            Pin = pin,
            Resolved = entry?.Resolved,
            Folder = folder,
            AssetFolder = "Packages:/" + name,
            Editable = manifest.Editable.Contains(name),
            EditorOnly = manifest.EditorOnly.Contains(name),
            Problem = problem,
            InstalledHash = marker?.ContentHash,
            AddedFor = neededBy ?? [],
            LockOnly = unlisted,
            DisplayName = descriptor?.DisplayName ?? "",
            Version = descriptor?.Version ?? entry?.Version ?? "",
            Description = descriptor?.Description ?? "",
            Author = descriptor?.Author ?? "",
            License = descriptor?.License ?? "",
            DocumentationUrl = descriptor?.DocumentationUrl ?? "",
            Dependencies = descriptor?.Dependencies ?? new SortedDictionary<string, PackageDependency>(),
        };

        if (!PackageDescriptor.IsValidName(name, out string nameError)) return Make(FolderState.Invalid, nameError);
        IPackageSource impl;
        string normalized;
        try
        {
            impl = PackageSources.For(source, evenIfOff: Directory.Exists(folder));
            normalized = impl.Normalize(source);
        }
        catch (PackageException ex) { return Make(FolderState.Invalid, ex.Message); }

        if (unlisted) return Make(FolderState.Unlisted);
        if (!Directory.Exists(folder)) return Make(FolderState.Missing);
        // Gone (its files deleted, a copy cut short) it is installed again; there but unreadable, it may be an edit to look at.
        if (descriptor == null)
            return File.Exists(Path.Combine(folder, PackageDescriptor.FileName)) ? Make(FolderState.Invalid, "Its package.json could not be read.") : Make(FolderState.NeedsRestore);

        bool lockMatchesManifest = entry != null && entry.Spec == normalized && entry.Pin == pin;
        if (marker == null || entry == null || !lockMatchesManifest || !marker.Matches(entry, impl.ConverterVersion))
            return Make(FolderState.NeedsRestore);

        return Make(StatusOf(name).Modified == true ? FolderState.Modified : FolderState.Ok);
    }

    private InstalledPackage? ReadUnlisted(string name, string folder, PackageLock lockFile)
    {
        PackageMarker? marker = PackageMarker.Read(folder);
        PackageDescriptor? descriptor = PackageDescriptor.TryRead(folder, out string? error);
        if (marker == null && descriptor == null && !File.Exists(Path.Combine(folder, PackageDescriptor.FileName))) return null;

        lockFile.Packages.TryGetValue(name, out PackageLockEntry? entry);
        // Other packages find it by its folder name, so one its package.json names differently is never found by them.
        string? mismatch = descriptor == null ? null
            : !PackageDescriptor.IsValidName(name, out string nameError) ? nameError
            : descriptor.Name != name ? $"Its package.json names it '{descriptor.Name}', but its folder is '{name}'. Rename one so they match."
            : null;
        return new InstalledPackage
        {
            Name = name,
            Source = marker == null ? PackageSource.Local : PackageSource.Remote,
            State = marker != null ? FolderState.Unlisted : descriptor == null ? FolderState.Invalid : FolderState.Local,
            SourceScheme = PackageSources.SchemeOf(marker?.Spec ?? "") ?? "",
            Spec = marker?.Spec ?? "",
            Pin = marker?.Pin,
            Resolved = marker?.Resolved,
            Origin = entry?.Origin,
            OriginResolved = entry?.OriginResolved,
            Folder = folder,
            AssetFolder = "Packages:/" + name,
            Editable = marker == null || !marker.Locked,
            Problem = descriptor == null ? error : mismatch,
            ProblemLevel = descriptor == null ? ProblemLevel.Error : ProblemLevel.Warning,
            InstalledHash = marker?.ContentHash,
            DisplayName = descriptor?.DisplayName ?? "",
            Version = descriptor?.Version ?? "",
            Description = descriptor?.Description ?? "",
            Author = descriptor?.Author ?? "",
            License = descriptor?.License ?? "",
            DocumentationUrl = descriptor?.DocumentationUrl ?? "",
            Dependencies = descriptor?.Dependencies ?? new SortedDictionary<string, PackageDependency>(),
        };
    }

    /// <summary>Makes every marker's lock flag follow the manifest's <c>editable</c> list, as after a pull.</summary>
    private void SyncMarkers()
    {
        foreach (InstalledPackage p in _packages)
        {
            if (p.Source != PackageSource.Remote || p.Folder == null || !Directory.Exists(p.Folder)) continue;
            PackageMarker? marker = PackageMarker.Read(p.Folder);
            if (marker == null || marker.Locked == !p.Editable) continue;
            try { PackageMarker.SetLocked(p.Folder, !p.Editable, LockReason(p.Name)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }
    }

    internal static string LockReason(string name) => $"Installed package {name}. Unlock it in the Package Manager.";

    // ================================================================
    //  Operations
    // ================================================================

    private delegate Task Work(PackageOperation operation, CancellationToken cancel);

    public IReadOnlyList<PackageOperation> Operations
    {
        get { lock (_operations) return [.. _operations]; }
    }

    public PackageOperation? ActiveOperation
    {
        get { lock (_operations) return _operations.FirstOrDefault(o => !o.IsDone); }
    }

    public bool IsBusy => ActiveOperation != null;

    /// <summary>The newest operation about <paramref name="name"/> that is still running or waiting.</summary>
    public PackageOperation? OperationFor(string name)
    {
        lock (_operations) return _operations.LastOrDefault(o => !o.IsDone && o.IsFor(name));
    }

    /// <summary>Stops new changes while a build reads the project. Dispose to let them go.</summary>
    public IDisposable? HoldForBuild(out string? reason)
    {
        lock (_operations)
        {
            if (_operations.Any(o => !o.IsDone)) { reason = "Packages are being changed."; return null; }
            _builds++;
        }
        reason = null;
        return new BuildHold(this);
    }

    private sealed class BuildHold(PackageManager owner) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                lock (owner._operations) owner._builds--;
        }
    }

    private PackageOperation Enqueue(string title, string? packageName, Work work, IReadOnlyCollection<string>? covers = null, bool stepwise = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var operation = new PackageOperation(title, packageName, covers) { Stepwise = stepwise };

        if (_loadErrorFile != null) return Refuse(operation, _loadError!);
        lock (_operations)
        {
            if (_builds > 0) return RefuseLocked(operation, "A build is reading the project, so packages can't be changed until it finishes.");
            _operations.Add(operation);
            int finished = _operations.Count(o => o.IsDone);
            for (int i = 0; i < _operations.Count && finished > KeptOperations; i++)
            {
                if (!_operations[i].IsDone) continue;
                _operations.RemoveAt(i--);
                finished--;
            }
        }

        operation.Report("Waiting for the previous operation...");
        lock (_queueLock)
        {
            Task previous = _tail;
            operation.Completion = _tail = Task.Run(() => RunAsync(previous, operation, work));
        }
        return operation;
    }

    private PackageOperation Refuse(PackageOperation operation, string message)
    {
        lock (_operations) return RefuseLocked(operation, message);
    }

    private PackageOperation RefuseLocked(PackageOperation operation, string message)
    {
        operation.Refused = true;
        operation.SetState(PackageOperationState.Failed, message);
        return operation;
    }

    // Refused before it was queued: kept in the history and reported like any other, so the user hears why.
    private PackageOperation Failed(string title, string? name, string message)
    {
        var operation = new PackageOperation(title, name);
        operation.SetState(PackageOperationState.Failed, message);
        lock (_operations) _operations.Add(operation);
        Report(operation);
        return operation;
    }

    private async Task RunAsync(Task previous, PackageOperation operation, Work work)
    {
        using IDisposable project = ForProject();
        try { await previous.WaitAsync(operation.Token).ConfigureAwait(false); }
        catch (Exception) { }
        if (operation.Token.IsCancellationRequested)
        {
            operation.SetState(PackageOperationState.Cancelled, "Cancelled.");
            try { await previous.ConfigureAwait(false); }
            catch (Exception) { }
            Report(operation);
            return;
        }

        // The outcome is set only once the packages are read again, so nothing sees the operation done before its result.
        (PackageOperationState State, string? Message) outcome = (PackageOperationState.Succeeded, null);
        try
        {
            operation.SetState(PackageOperationState.Running);
            operation.Report("Starting...");
            using (PackageOperationLock.Acquire(Layout.OperationLockPath))
                await work(operation, operation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested || _disposed)
        {
            outcome = (PackageOperationState.Cancelled, "Cancelled.");
        }
        catch (NotNowException ex)
        {
            operation.Refused = true;
            outcome = (PackageOperationState.Failed, ex.Message);
        }
        catch (Exception ex)
        {
            if (!IsExpected(ex)) Runtime.Debug.LogException($"[Packages] {operation.Title} failed unexpectedly", ex);
            outcome = (PackageOperationState.Failed, Describe(ex));
        }
        finally
        {
            try { Reload(); }
            catch (Exception ex) { Runtime.Debug.LogWarning($"[Packages] Reading packages after '{operation.Title}' failed: {ex.Message}"); }
            operation.SetState(outcome.State, outcome.Message);
            Report(operation);
        }
    }

    private void Report(PackageOperation operation)
    {
        try { _host.OperationFinished(operation); }
        catch (Exception ex) { Runtime.Debug.LogWarning($"[Packages] Reporting '{operation.Title}' failed: {ex.Message}"); }
    }

    private static bool IsExpected(Exception ex)
        => ex is PackageException or IOException or UnauthorizedAccessException or HttpRequestException or JsonException
            or InvalidDataException or TaskCanceledException;

    internal static string Describe(Exception ex) => ex switch
    {
        PackageException or InvalidDataException => ex.Message,
        IOException or UnauthorizedAccessException => $"{ex.Message} A file may be open in another program.",
        HttpRequestException or TaskCanceledException => $"Could not reach the server: {ex.Message}",
        JsonException => $"A file could not be read: {ex.Message}",
        _ => ex.Message,
    };

    private void Reconcile(IEnumerable<string> names)
    {
        foreach (string name in names)
        {
            try { _host.ReconcileAssets("Packages:/" + name, _closing.Token); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Runtime.Debug.LogWarning($"[Packages] Importing {name} failed: {ex.Message}");
            }
        }
    }
}
