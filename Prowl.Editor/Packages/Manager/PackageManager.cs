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

using Prowl.Editor.Core.Tasks;
using Prowl.Editor.Projects;

namespace Prowl.Editor.Packages;

public enum RestoreOnOpenMode { Automatic, Manual }

/// <param name="Reloaded">Whether the package list was read again.</param>
/// <param name="CompileInputs">Whether what the scripts compile against has changed.</param>
/// <param name="InputsInUse">Whether that couldn't be told, as a file was in use.</param>
public readonly record struct PackageChanges(bool Reloaded, bool CompileInputs, bool InputsInUse = false);

public sealed record NewPackageOptions(string Name, string DisplayName, string Description = "", string Author = "", bool WithAssemblies = true, string Version = "1.0.0");

/// <summary>Changes run one at a time on a background thread. The installed list is an immutable snapshot, safe to read from the UI every frame.</summary>
public sealed class PackageManager : IDisposable
{
    private const int KeptOperations = 30;

    private static PackageManager? s_instance;
    private static readonly object s_instanceLock = new();

    public static PackageManager? Instance => s_instance;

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
    private bool _disposed;

    private volatile IReadOnlyList<InstalledPackage> _packages = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, PackageStatus> _status = new(StringComparer.OrdinalIgnoreCase);
    private string? _loadError;
    private string? _loadErrorFile;
    private bool _loadFailedOnAccess;
    private long _revision;
    private readonly object _reloadLock = new();

    internal PackageManager(PackageLayout layout, IPackageHost host, PackageCache cache, Project? project = null)
    {
        Layout = layout;
        Project = project;
        _host = host;
        _installer = new PackageInstaller(layout, cache, host.ImporterLookup());
    }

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
            PackageCache.PrivateRoot = null;
        }
    }

    internal void Start()
    {
        // Only while no other editor or build is mid-install: the staging folder is theirs too.
        try
        {
            using PackageOperationLock? turn = PackageOperationLock.TryAcquire(Layout.OperationLockPath);
            if (turn != null)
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
        // An operation still running past the wait keeps reading the token.
        if (finished) _closing.Dispose();
    }

    public IReadOnlyList<InstalledPackage> Packages => _packages;
    public long Revision => Interlocked.Read(ref _revision);

    public string? LoadError => _loadError;
    public string? LoadErrorFile => _loadErrorFile;

    public PackageBlock Block => _loadErrorFile != null ? PackageBlock.Unreadable : PackageBlock.None;

    public InstalledPackage? Find(string name)
        => _packages.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public InstalledPackage? FindContaining(string assetPath)
        => _packages.FirstOrDefault(p => p.AssetFolder != null && (assetPath.Equals(p.AssetFolder, StringComparison.OrdinalIgnoreCase)
            || assetPath.StartsWith(p.AssetFolder + "/", StringComparison.OrdinalIgnoreCase)));

    public PackageStatus StatusOf(string name) => _status.TryGetValue(name, out PackageStatus? status) ? status : PackageStatus.s_none;

    public IReadOnlyList<InstalledPackage> DependentsOf(string name)
        => [.. _graph.NeededBy(name).Select(Find).OfType<InstalledPackage>()];

    private volatile PackageGraph _graph = PackageGraph.Empty;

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

    public void Reload()
    {
        lock (_reloadLock)
            using (ForProject()) ReloadNow();
    }

    internal IDisposable ForProject() => PackageSources.ForProject(Layout.ProjectFolder);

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

        // A lock entry nothing needs any more (as a merge can leave) is still shown, so it can be removed.
        foreach ((string name, PackageLockEntry entry) in lockFile.Packages)
        {
            if (listed.Contains(name) || entry.Spec.Length == 0) continue;
            listed.Add(name);
            bool wanted = graph.IsWanted(name);
            list.Add(ReadListed(name, entry.Spec, entry.Pin, entry, manifest, !wanted, wanted ? [.. graph.NeededBy(name)] : null));
        }

        // A dependency the lock doesn't have (lost in a merge, needed by a local package) is listed from what its dependents ask for.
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

    // Dependencies come from package.json while the folder is what the lock installed, else from the lock (missing, or behind a pull).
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

    // Installed but unwanted packages are roots too: while on disk they still compile, so what they need stays.
    internal PackageGraph KeptGraph(ProjectManifest manifest, PackageLock lockFile, PackageGraph wanted, IReadOnlyCollection<string>? gone = null,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, PackageDependency>>? planned = null)
        => Graph(manifest, lockFile, gone, planned, Leftovers(wanted, planned?.Keys));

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

    internal bool IsLocalFolder(string name, PackageLock lockFile)
        => Layout.IsChildFolder(name) && File.Exists(Path.Combine(Layout.FolderOf(name), PackageDescriptor.FileName))
            && PackageMarker.Read(Layout.FolderOf(name)) == null && lockFile.Packages.GetValueOrDefault(name) is not { Spec.Length: > 0 };

    private void Publish(IReadOnlyList<InstalledPackage> list, PackageGraph? graph = null)
    {
        _graph = graph ?? PackageGraph.Empty;
        _packages = list;
        Interlocked.Increment(ref _revision);
    }

    /// <summary>A call while one runs gets that one.</summary>
    public Task<PackageChanges> CheckAsync(CancellationToken cancel = default)
    {
        lock (_checkLock)
        {
            if (_check is { IsCompleted: false } running) return running;
            return _check = Task.Run(() => CheckNow(cancel), cancel);
        }
    }

    public PackageChanges Check() => CheckAsync().GetAwaiter().GetResult();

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
        if (CompileStamp() is not { } inputs) return new(reloaded, false, InputsInUse: true);
        lock (_checkLock)
        {
            // Settled while this was reading: that newer stamp stands.
            if (settled != _settled) return new(reloaded, false);
            bool compile = _compileStamp != null && inputs != _compileStamp;
            _compileStamp = inputs;
            return new(reloaded, compile);
        }
    }

    // Null when a folder moved aside mid-look, as every install does, to be looked at again on the next check.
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

    // Null while the manifest or lock is in use.
    private string? CompileStamp()
    {
        EditorOnlyPackages editorOnly = EditorOnlyPackages.Read(Layout.ManifestPath);
        if (editorOnly.InUse) return null;
        try { return $"{editorOnly}|{Text(Layout.LockPath)}|{Text(Path.Combine(Layout.ProjectFolder, Weaving.FodyWeaver.ConfigFile))}"; }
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
        BundleEntry? standIn = entry != null && pin == null ? BundledPackages.StandInFor(name, entry) : null;

        InstalledPackage Make(FolderState state, string? problem = null) => Described(name, PackageSource.Remote, folder, descriptor, entry?.Version) with
        {
            State = state,
            SourceScheme = scheme,
            Spec = source,
            Pin = pin,
            Resolved = standIn?.Version ?? entry?.Resolved,
            Editable = manifest.Editable.Contains(name),
            EditorOnly = manifest.EditorOnly.Contains(name),
            Problem = problem,
            InstalledHash = marker?.ContentHash,
            AddedFor = neededBy ?? [],
            LockOnly = unlisted,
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

        if (marker != null && standIn != null && marker.Spec == normalized && marker.Pin == pin && marker.Resolved == standIn.Version)
            return Make(StatusOf(name).Modified == true ? FolderState.Modified : FolderState.Ok);

        bool lockMatchesManifest = entry != null && entry.Spec == normalized && entry.Pin == pin;
        if (marker == null || entry == null || standIn != null || BundledPackages.IsForeignBuild(name, entry) || !lockMatchesManifest || !marker.Matches(entry, impl.ConverterVersion))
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
        return Described(name, marker == null ? PackageSource.Local : PackageSource.Remote, folder, descriptor) with
        {
            State = marker != null ? FolderState.Unlisted : descriptor == null ? FolderState.Invalid : FolderState.Local,
            SourceScheme = PackageSources.SchemeOf(marker?.Spec ?? "") ?? "",
            Spec = marker?.Spec ?? "",
            Pin = marker?.Pin,
            Resolved = marker?.Resolved,
            Origin = entry?.Origin,
            OriginResolved = entry?.OriginResolved,
            Editable = marker == null || !marker.Locked,
            Problem = descriptor == null ? error : mismatch,
            ProblemLevel = descriptor == null ? ProblemLevel.Error : ProblemLevel.Warning,
            InstalledHash = marker?.ContentHash,
        };
    }

    private static InstalledPackage Described(string name, PackageSource source, string folder, PackageDescriptor? descriptor, string? version = null) => new()
    {
        Name = name,
        Source = source,
        Folder = folder,
        AssetFolder = "Packages:/" + name,
        DisplayName = descriptor?.DisplayName ?? "",
        Version = descriptor?.Version ?? version ?? "",
        Description = descriptor?.Description ?? "",
        Author = descriptor?.Author ?? "",
        License = descriptor?.License ?? "",
        DocumentationUrl = descriptor?.DocumentationUrl ?? "",
        Dependencies = descriptor?.Dependencies ?? new SortedDictionary<string, PackageDependency>(),
    };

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

    /// <summary>How many operations have been queued since the project was opened, finished or not.</summary>
    internal int QueuedOperations
    {
        get { lock (_operations) return _queued; }
    }

    private int _queued;

    public PackageOperation? OperationFor(string name)
    {
        lock (_operations) return _operations.LastOrDefault(o => !o.IsDone && o.IsFor(name));
    }

    /// <summary>Keeps every editor from changing the packages until disposed, once a change being made has finished.</summary>
    public static IDisposable Hold(Project project, CancellationToken cancel = default)
        => PackageOperationLock.Share(new PackageLayout(project.PackagesPath, project.AssetsPath, project.LibraryPath).HoldLockPath, cancel);

    private PackageOperation Enqueue(string title, string? packageName, Work work, IReadOnlyCollection<string>? covers = null, bool stepwise = false,
        OperationOrigin origin = OperationOrigin.User)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_loadErrorFile != null) return Failed(title, packageName, _loadError!);
        var operation = new PackageOperation(title, packageName, covers, origin) { Stepwise = stepwise, HoldPath = Layout.HoldLockPath };
        lock (_operations)
        {
            _operations.Add(operation);
            _queued++;
            int finished = _operations.Count(o => o.IsDone);
            for (int i = 0; i < _operations.Count && finished > KeptOperations; i++)
            {
                if (!_operations[i].IsDone) continue;
                _operations.RemoveAt(i--);
                finished--;
            }
        }

        operation.Report("Waiting for the previous operation...");
        BackgroundTasks.Add(operation);
        lock (_queueLock)
        {
            Task previous = _tail;
            operation.Completion = _tail = Task.Run(() => RunAsync(previous, operation, work));
        }
        return operation;
    }

    private PackageOperation NotRemote(string title, string name) => Failed(title, name, $"'{name}' is not a package installed from a source.");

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
        using IDisposable? unattended = operation.Unattended ? PackageSources.Unattended() : null;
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

        // Set only once the packages are read again, so nothing sees the operation done before its result.
        (PackageOperationState State, string? Message) outcome = (PackageOperationState.Succeeded, null);
        try
        {
            operation.SetState(PackageOperationState.Running);
            operation.Report("Starting...");
            using (PackageOperationLock.Acquire(Layout.OperationLockPath, "Another editor", operation.Token,
                () => operation.Report("Waiting for another editor to finish changing packages...")))
                await work(operation, operation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested || _disposed)
        {
            outcome = (PackageOperationState.Cancelled, "Cancelled.");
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
                if (other.Spec.Length > 0 && SafeNormalize(other.Spec) != spec && PackageSources.IdentityOf(other.Spec) == identity)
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

    // Saves downloading a whole repository to find out it is not a package.
    private static async Task RefuseIfNoPackageFileAsync(IPackageSource source, string spec, string? version, CancellationToken cancel)
    {
        if (source is not IRepositoryIndex index || spec.Contains("?path=", StringComparison.Ordinal)) return;
        IReadOnlyList<string> folders;
        try { folders = await index.FindPackageFoldersAsync(spec, version, cancel); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return; }
        if (folders.Count == 0)
            throw new PackageException("This repo is not a Prowl package: it has no package.json.");
    }

    private static string? Blank(string? version) => string.IsNullOrWhiteSpace(version) ? null : version.Trim();

    private static string? SafeNormalize(string spec)
    {
        try { return PackageSources.For(spec).Normalize(spec); }
        catch (PackageException) { return null; }
    }

    /// <summary>Moves to a newer version. One of Prowl's that follows a range goes on following it, rather than being pinned.</summary>
    public PackageOperation Update(string name, string version, bool overwriteChanges = false)
        => Find(name) is { SourceScheme: "prowl", Pin: null }
            ? ChangeVersion(name, null, overwriteChanges, take: version)
            : ChangeVersion(name, version, overwriteChanges);

    public PackageOperation ChangeVersion(string name, string? reference, bool overwriteChanges = false)
        => ChangeVersion(name, reference, overwriteChanges, take: null);

    private PackageOperation ChangeVersion(string name, string? reference, bool overwriteChanges, string? take, bool fresh = false)
    {
        reference = Blank(reference);
        if (Find(name) is not { Source: PackageSource.Remote } package || package.Spec.Length == 0) return NotRemote($"Change {name}", name);
        if (package.State == FolderState.Modified && !overwriteChanges)
            return Failed($"Change {name}", name, $"'{name}' has changes of its own. Review them first.");

        return Enqueue($"Change {package.Title} to {reference ?? take ?? "the default"}", package.Name, async (op, cancel) =>
        {
            await InstallAsync(op, package.Name, PackageSources.For(package.Spec).Normalize(package.Spec), reference, writeManifest: true, cancel, take, fresh);
        });
    }

    private async Task InstallAsync(PackageOperation op, string name, string spec, string? pin, bool writeManifest, CancellationToken cancel, string? take = null, bool fresh = false)
    {
        var tx = new PackageTransaction(this, _installer);
        op.Report($"Resolving {name}...");
        string? range = pin != null || fresh ? null : take != null ? "=" + take : tx.Manifest.Dependencies.GetValueOrDefault(name)?.Range;
        var roots = new Dictionary<string, PackageDependency>(StringComparer.OrdinalIgnoreCase) { [name] = new(spec, pin, range) };
        IReadOnlyList<PlannedPackage> plan = await ResolveAsync(roots, tx.Lock, cancel);
        while (spec.StartsWith(ProwlSource.Prefix, StringComparison.Ordinal) && AddLinked(tx, plan, roots, op))
            plan = await ResolveAsync(roots, tx.Lock, cancel);

        string[] linked = [.. roots.Keys.Where(n => !n.Equals(name, StringComparison.OrdinalIgnoreCase))];
        plan = [.. plan.Select(p => linked.Contains(p.Name, StringComparer.OrdinalIgnoreCase) && !tx.Manifest.Dependencies.ContainsKey(p.Name)
            ? p with { AddedFor = tx.Before.NeededBy(p.Name) } : p)];
        op.Report($"Installing {name}...");
        InstallAndCommit(op, tx, plan, writeManifest, cancel, merge: true, listsPlan: writeManifest, dropUnneeded: true, linked: linked);
    }

    // Adds Prowl's packages that can't stay as they are beside the planned ones. If any, the plan is discarded.
    private bool AddLinked(PackageTransaction tx, IReadOnlyList<PlannedPackage> plan, Dictionary<string, PackageDependency> roots, PackageOperation op)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string name, string? range)
        {
            if (roots.ContainsKey(name) || !tx.Lock.Packages.TryGetValue(name, out PackageLockEntry? entry) || entry.Pin != null
                || !entry.Spec.StartsWith(ProwlSource.Prefix, StringComparison.Ordinal)
                || tx.Manifest.Dependencies.GetValueOrDefault(name)?.Version != null) return;
            if (Find(name)?.State == FolderState.Modified)
                throw new PackageException($"'{name}' has to change along with this, but has changes of its own. Review them first.");
            found.TryAdd(name, range ?? ">=" + entry.Resolved.Split('+')[0]);
        }

        bool done = false;
        try
        {
            foreach (PlannedPackage p in plan)
            {
                foreach ((string dependency, PackageDependency declared) in p.Staged.Metadata.Dependencies)
                    if (declared.Range != null && tx.Lock.Packages.TryGetValue(dependency, out PackageLockEntry? have) && have.Spec.Length > 0
                        && !PackageSources.For(have.Spec).Satisfies(have.Resolved, declared.Range))
                        Add(dependency, declared.Range);
                foreach ((string parent, PackageDependency declared) in tx.Before.Requests(p.Name))
                    if (declared.Range != null && !PackageSources.For(p.Spec).Satisfies(p.Staged.Resolved.Resolved, declared.Range))
                        Add(parent, null);
            }
            done = found.Count == 0;
        }
        finally
        {
            if (!done) foreach (PlannedPackage p in plan) _installer.Discard(p.Staged);
        }
        foreach ((string name, string range) in found)
        {
            roots[name] = new PackageDependency(tx.Lock.Packages[name].Spec, null, range);
            op.Note($"{name} changes along with it.");
        }
        return !done;
    }

    // The staged folders are discarded either way.
    private void InstallAndCommit(PackageOperation op, PackageTransaction tx, IReadOnlyList<PlannedPackage> plan, bool listed, CancellationToken cancel,
        bool merge = false, bool listsPlan = false, bool? dropUnneeded = null, IReadOnlyCollection<string>? linked = null)
    {
        IReadOnlyList<PlannedPackage> staging = plan;
        try
        {
            if (merge && MergeWithInstalled(ref plan, tx.Manifest, tx.Lock, listsPlan, linked ?? [])) listed = true;
            tx.Install(plan, listed, cancel);
            if (dropUnneeded is { } remove) DropUnneeded(op, tx, remove);
            Commit(op, tx);
        }
        finally { foreach (PlannedPackage p in staging) _installer.Discard(p.Staged); }
    }

    // Dependencies the change leaves unneeded go with it, or with remove false stay installed, unlisted.
    private void DropUnneeded(PackageOperation op, PackageTransaction tx, bool remove = true)
    {
        try { DropUnneededNow(op, tx, remove); }
        catch (Exception ex) when (IsExpected(ex) && ex is not OperationCanceledException)
        {
            op.Warn($"Packages no longer needed could not be removed: {Describe(ex)}");
        }
    }

    private void DropUnneededNow(PackageOperation op, PackageTransaction tx, bool remove)
    {
        PackageGraph before = tx.Before;
        var planned = tx.Installed.ToDictionary(p => p.Name, p => (IReadOnlyDictionary<string, PackageDependency>)p.Staged.Metadata.Dependencies, StringComparer.OrdinalIgnoreCase);
        PackageGraph after = KeptGraph(tx.Manifest, tx.Lock, before, planned: planned);
        List<string> unneeded = [.. tx.Lock.Packages.Where(e => e.Value.Spec.Length > 0 && !tx.Manifest.Dependencies.ContainsKey(e.Key)
            && before.IsWanted(e.Key) && !after.IsWanted(e.Key)).Select(e => e.Key)];
        if (unneeded.Count == 0) return;
        if (!remove)
        {
            op.Note($"No longer needed, and left installed until removed: {string.Join(", ", unneeded)}.");
            tx.KeptUnneeded.AddRange(unneeded);
            return;
        }

        List<string> all = [.. unneeded];
        List<string> notes = AlsoUnneeded(tx, all, before, planned);
        foreach (string name in unneeded)
        {
            IReadOnlyList<string> by = before.NeededBy(name);
            List<string> stayed = [.. by.Where(b => !unneeded.Contains(b, StringComparer.OrdinalIgnoreCase))];
            notes.Add(stayed.Count == 0
                ? $"Also removed {name}, which only {string.Join(", ", by)} needed."
                : $"Also removed {name}, which {string.Join(", ", stayed.Select(b => $"{b} {tx.Lock.Packages.GetValueOrDefault(b)?.Version}".TrimEnd()))} no longer needs.");
        }
        tx.Drop(all, notes);
    }

    // A package left installed that nothing needs may no longer accept the versions now installed beside it.
    private void WarnOutOfRange(PackageOperation op, PackageTransaction tx, IReadOnlyCollection<string> names)
    {
        if (names.Count == 0) return;
        PackageGraph kept = Needs(tx.Manifest, tx.Lock);
        foreach ((string dep, PackageLockEntry installed) in tx.Lock.Packages.Where(e => e.Value.Spec.Length > 0 && e.Value.Resolved != null))
        {
            IEnumerable<(string Range, string By)> unmet;
            try { unmet = [.. kept.Choose(dep, installed.Spec)?.Unmet(installed.Resolved) ?? []]; }
            catch (PackageException) { continue; }
            foreach ((string range, string name) in unmet.Where(u => names.Contains(u.By, StringComparer.OrdinalIgnoreCase)))
                op.Warn($"{name} is still installed but only works with {dep} {range}, and {dep} is now {installed.Resolved}. Remove {name}.");
        }
    }

    private Task<IReadOnlyList<PlannedPackage>> ResolveAsync(string name, string spec, string? pin, PackageLock lockFile, CancellationToken cancel, string? range = null)
        => ResolveAsync(new Dictionary<string, PackageDependency> { [name] = new(spec, pin, range) }, lockFile, cancel);

    private Task<IReadOnlyList<PlannedPackage>> ResolveAsync(Dictionary<string, PackageDependency> roots, PackageLock lockFile, CancellationToken cancel)
        => new PackageResolver(_installer).ResolveAsync(roots, cancel, lockFile.Packages);

    private void Commit(PackageOperation op, PackageTransaction tx)
    {
        op.BeginCommit();
        try { tx.Commit(); }
        finally { op.EndCommit(); }
        foreach (string note in tx.Notes) op.Note(note);
        if (tx.DropFailure is { } failure)
            op.Warn($"Packages no longer needed could not be removed ({string.Join(", ", tx.Dropped)}): {Describe(failure)}");
        WarnOutOfRange(op, tx, tx.DropFailure != null ? tx.Dropped : tx.KeptUnneeded);
        foreach (PlannedPackage p in tx.Installed)
            if (_status.TryGetValue(p.Name, out PackageStatus? status))
            {
                Interlocked.Increment(ref status._generation);
                status.Modified = null;
                status._hashedFingerprint = null;
                status.UpdateAvailable = IsNewer(status.LatestVersion, p.Pin ?? p.Staged.Resolved.Resolved);
            }
        Reconcile(tx.Changed);
        if (tx.Installed.Count == 0) return;

        try { _installer.Cache.Evict(PackageCache.DefaultMaxBytes, ArchivesInUse(tx.Lock)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private HashSet<string> ArchivesInUse(PackageLock lockFile)
    {
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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

    // Drops what is already installed at an equal pin and refuses another name for the same repository. Returns whether the manifest changed.
    private bool MergeWithInstalled(ref IReadOnlyList<PlannedPackage> plan, ProjectManifest manifest, PackageLock lockFile, bool listsPlan, IReadOnlyCollection<string> linked)
    {
        var result = new List<PlannedPackage>();
        var versions = new List<(PlannedPackage P, string Resolved, PackageDependency? Listed)>();
        bool manifestChanged = false;
        foreach (PlannedPackage planned in plan)
        {
            PlannedPackage p = planned;
            // A dependency the manifest also lists keeps the manifest's pin as a request of its own.
            PackageDependency? manifestPin = p.AddedFor.Count > 0 ? manifest.Dependencies.GetValueOrDefault(p.Name) : null;
            string identity = PackageSources.For(p.Spec).Identity(p.Spec);
            foreach ((string other, PackageLockEntry entry) in lockFile.Packages)
                if (entry.Spec.Length > 0 && !other.Equals(p.Name, StringComparison.OrdinalIgnoreCase) && PackageSources.IdentityOf(entry.Spec) == identity)
                    throw new PackageException($"'{p.Name}' is the same package as '{other}' ({entry.Spec}), which is already installed.");

            if (p.AddedFor.Count > 0 && Directory.Exists(Layout.FolderOf(p.Name)) && lockFile.Packages.GetValueOrDefault(p.Name) is not { Spec.Length: > 0 })
            {
                // A folder not in the lock is replaced when it came from the same place, or has neither package.json nor marker.
                PackageMarker? marker = PackageMarker.Read(Layout.FolderOf(p.Name));
                if (IsLocalFolder(p.Name, lockFile))
                    throw new PackageException($"'{p.Name}' is a local package in this project, but {string.Join(", ", p.AddedFor)} needs it from {p.Spec}. Remove or rename the local package first.");
                if (marker != null && marker.Spec != p.Spec)
                    throw new PackageException($"'{p.Name}' is in this project from {marker.Spec}, but {string.Join(", ", p.AddedFor)} needs it from {p.Spec}. Remove it first.");
            }

            if (p.AddedFor.Count > 0 && lockFile.Packages.TryGetValue(p.Name, out PackageLockEntry? installed) && installed.Spec.Length > 0 && installed.Spec != p.Spec)
                throw new PackageException($"'{p.Name}' is installed from {installed.Spec}, but {string.Join(", ", p.AddedFor)} needs it from {p.Spec}.");

            if (p.AddedFor.Count > 0 && lockFile.Packages.TryGetValue(p.Name, out PackageLockEntry? have) && have.Spec == p.Spec)
            {
                // Missing from disk, it is installed again as what it was.
                if (p.Pin == have.Pin && Directory.Exists(Layout.FolderOf(p.Name)) && !linked.Contains(p.Name, StringComparer.OrdinalIgnoreCase))
                {
                    versions.Add((p, have.Resolved, manifestPin));
                    continue;
                }

                // Direct only when the manifest lists it: a lock entry the manifest lost becomes the new dependent's.
                if (manifest.Dependencies.TryGetValue(p.Name, out PackageDependency? listed))
                {
                    p = p with { AddedFor = [] };
                    manifest.Dependencies[p.Name] = listed with { Version = p.Pin };
                    manifestChanged = true;
                }
            }
            result.Add(p);
            versions.Add((planned, p.Staged.Resolved.Resolved, manifestPin));
        }

        PackageGraph after = Graph(manifest, lockFile,
            planned: result.ToDictionary(p => p.Name, p => (IReadOnlyDictionary<string, PackageDependency>)p.Staged.Metadata.Dependencies, StringComparer.OrdinalIgnoreCase),
            extraRoots: listsPlan ? result.Where(p => p.AddedFor.Count == 0).Select(p => p.Name) : null);
        foreach ((PlannedPackage p, string resolved, PackageDependency? listed) in versions)
        {
            (string, PackageDependency)[] asked = [(p.AddedFor.Count > 0 ? string.Join(", ", p.AddedFor) : "this change", new PackageDependency(p.Spec, p.Pin))];
            if (listed != null) asked = [.. asked, ("the manifest", listed)];
            after.Choose(p.Name, p.Spec, asked)!.Check(resolved);
        }
        plan = result;
        return manifestChanged;
    }

    public PackageOperation RestoreMissing(string? only = null, OperationOrigin origin = OperationOrigin.User, IReadOnlyCollection<string>? names = null)
    {
        List<InstalledPackage> targets = [.. _packages.Where(p => p.Source == PackageSource.Remote && p.State is FolderState.Missing or FolderState.NeedsRestore)
            .Where(p => only == null || p.Name.Equals(only, StringComparison.OrdinalIgnoreCase))
            .Where(p => names == null || names.Contains(p.Name, StringComparer.OrdinalIgnoreCase))
            .Where(p => !PackageOperation.IsUnattended(origin) || !_host.HasUnsavedEdits(Layout.FolderOf(p.Name)))];
        string[] covered = [.. targets.Select(t => t.Name)];

        return Enqueue(only != null ? $"Restore {only}" : "Restore packages", only, async (op, cancel) =>
        {
            var failures = new List<string>();
            for (int i = 0; i < targets.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                Reload();
                if (Find(targets[i].Name) is not { Source: PackageSource.Remote, State: FolderState.Missing or FolderState.NeedsRestore } target) continue;
                op.Report($"Restoring {target.Name} ({i + 1} of {targets.Count})", (float)i / targets.Count);
                try { await RestoreOneAsync(op, target, cancel); }
                catch (OperationCanceledException) { throw; }
                // Waiting gave up, which it would for every package after this one as well.
                catch (Exception ex) when (IsExpected(ex) && ex is not NotNowException)
                {
                    failures.Add($"{target.Name}: {Describe(ex)}");
                    op.Warn($"{target.Name} could not be restored: {Describe(ex)}");
                }
            }
            if (failures.Count > 0) throw new PackageException(string.Join(Environment.NewLine, failures));
        }, covered, stepwise: true, origin);
    }

    private async Task RestoreOneAsync(PackageOperation op, InstalledPackage target, CancellationToken cancel)
    {
        string name = target.Name;
        string folder = Layout.FolderOf(name);
        IPackageSource impl = PackageSources.For(target.Spec);
        string spec = impl.Normalize(target.Spec);
        var tx = new PackageTransaction(this, _installer);

        if (Directory.Exists(folder) && File.Exists(Path.Combine(folder, PackageDescriptor.FileName))
            && PackageInstaller.InstalledHash(folder) is { } installedHash
            && PackageFiles.ContentHash(folder, cancel) != installedHash)
        {
            IReadOnlyList<string> changed;
            try { changed = await ChangedFilesAsync(name, cancel); }
            catch (PackageVerificationException) { changed = []; }
            if (!ActOn(op, name, await _host.AskAboutChangedFilesAsync(name, changed, cancel))) return;
        }

        IReadOnlyList<PlannedPackage> plan;
        bool fromLock = tx.Lock.Packages.TryGetValue(name, out PackageLockEntry? entry) && entry.Spec == spec && entry.Pin == target.Pin
            && !BundledPackages.IsForeignBuild(name, entry);
        BundleEntry? standIn = entry != null && target.Pin == null ? BundledPackages.StandInFor(name, entry) : null;
        IReadOnlyList<string> neededBy = tx.Manifest.Dependencies.ContainsKey(name) ? [] : tx.Before.NeededBy(name);
        if (standIn != null)
        {
            StagedPackage staged = await _installer.StageAsync(name, spec, null, cancel);
            plan = [new PlannedPackage(name, spec, null, staged, [.. neededBy])];
        }
        else if (fromLock)
        {
            StagedPackage staged = await _installer.StageLockedAsync(name, entry!, cancel);
            plan = [new PlannedPackage(name, spec, entry!.Pin, staged, [.. neededBy])];
        }
        else
        {
            string? range = target.Pin == null ? tx.Manifest.Dependencies.GetValueOrDefault(name)?.Range : null;
            plan = await ResolveAsync(name, spec, target.Pin, tx.Lock, cancel, range);
            if (neededBy.Count > 0)
                plan = [.. plan.Select(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ? p with { AddedFor = [.. neededBy] } : p)];
        }

        InstallAndCommit(op, tx, plan, false, cancel, merge: !fromLock && standIn == null, dropUnneeded: fromLock || standIn != null ? null : !op.Unattended);
    }

    public PackageOperation DiscardChanges(string name)
    {
        if (Find(name) is not { Source: PackageSource.Remote } package) return NotRemote($"Discard changes to {name}", name);

        return Enqueue($"Discard changes to {package.Title}", package.Name, (op, cancel) => DiscardNow(op, package.Name, cancel));
    }

    internal async Task<IReadOnlyList<string>> ChangedFilesAsync(string name, CancellationToken cancel)
    {
        (_, PackageLock lockFile) = ReadState();
        string folder = Layout.FolderOf(name);
        if (!Layout.IsChildFolder(name) || PackageMarker.Read(folder) is not { } marker) return [];

        // Compared with what it was installed as, which after a pull may not be what the lock now names.
        PackageLockEntry? listed = lockFile.Packages.GetValueOrDefault(name);
        var entry = new PackageLockEntry
        {
            Spec = marker.Spec, Pin = marker.Pin, Resolved = marker.Resolved, Converter = marker.Converter, ContentHash = marker.ContentHash,
            ArchiveHash = listed?.Spec == marker.Spec && listed.Resolved == marker.Resolved ? listed.ArchiveHash : null,
        };

        StagedPackage staged = await _installer.StageLockedAsync(name, entry, cancel);
        try
        {
            var original = PackageFiles.ContentFiles(staged.Folder).ToHashSet(StringComparer.Ordinal);
            var current = PackageFiles.ContentFiles(folder).ToHashSet(StringComparer.Ordinal);
            var changed = new List<string>();
            foreach (string file in original.Union(current).Order(StringComparer.Ordinal))
            {
                if (!original.Contains(file) || !current.Contains(file)) { changed.Add(file); continue; }
                if (PackageFiles.ContentHash(staged.Folder, [file], cancel) != PackageFiles.ContentHash(folder, [file], cancel)) changed.Add(file);
            }
            return changed;
        }
        finally { _installer.Discard(staged); }
    }

    public PackageOperation Remove(string name)
    {
        if (Find(name) is not { } package) return Failed($"Remove {name}", name, $"'{name}' is not installed.");
        if (NeededByInstalled(package.Name) is { Count: > 0 } dependents)
            return Failed($"Remove {package.Title}", package.Name, NeededMessage(package.Title, dependents));

        return Enqueue($"Remove {package.Title}", package.Name, (op, cancel) =>
        {
            var tx = new PackageTransaction(this, _installer);
            // An operation queued before this one may have installed something that needs it.
            if (KeptGraph(tx.Manifest, tx.Lock, tx.Before).NeededBy(package.Name) is { Count: > 0 } now) throw new PackageException(NeededMessage(package.Title, now));
            List<string> remove = [package.Name];
            List<string> notes = AlsoUnneeded(tx, remove, tx.Before);
            tx.Remove(remove);
            tx.Notes.AddRange(notes);
            Commit(op, tx);
            return Task.CompletedTask;
        });
    }

    // Adds whatever only the removed packages needed; before may be the graph from ahead of a change that dropped them.
    private List<string> AlsoUnneeded(PackageTransaction tx, List<string> remove, PackageGraph before,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, PackageDependency>>? planned = null)
    {
        var notes = new List<string>();
        PackageGraph after = KeptGraph(tx.Manifest, tx.Lock, before, gone: remove, planned);
        foreach ((string other, PackageLockEntry entry) in tx.Lock.Packages)
        {
            if (entry.Spec.Length == 0 || remove.Contains(other, StringComparer.OrdinalIgnoreCase) || tx.Manifest.Dependencies.ContainsKey(other)) continue;
            if (!before.IsWanted(other) || after.IsWanted(other)) continue;
            remove.Add(other);
            notes.Add($"Also removed {other}, which only {string.Join(", ", before.NeededBy(other))} needed.");
        }
        return notes;
    }

    private IReadOnlyList<string> NeededByInstalled(string name)
    {
        try
        {
            (ProjectManifest manifest, PackageLock lockFile) = ReadState();
            return KeptGraph(manifest, lockFile, Graph(manifest, lockFile)).NeededBy(name);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            return [.. DependentsOf(name).Select(d => d.Name)];
        }
    }

    private string NeededMessage(string title, IReadOnlyList<string> dependents)
        => $"{title} can't be removed: {string.Join(", ", dependents.Select(d => Find(d)?.Title ?? d))} needs it.";

    internal Func<string, CancellationToken, string> ContentHasher { get; set; } = PackageFiles.ContentHash;

    private void ScanModified(CancellationToken cancel)
    {
        bool changed = false;
        foreach (InstalledPackage p in _packages.Where(p => p.Source == PackageSource.Remote && p.State is FolderState.Ok or FolderState.Modified))
        {
            cancel.ThrowIfCancellationRequested();
            if (IsBusy || p.Folder == null || !Directory.Exists(p.Folder)) continue;
            if (PackageInstaller.InstalledHash(p.Folder) is not { } installed) continue;
            PackageStatus status = _status.GetOrAdd(p.Name, _ => new PackageStatus());
            int generation = Volatile.Read(ref status._generation);
            string fingerprint;
            bool modified;
            try
            {
                fingerprint = PackageFiles.QuickFingerprint(p.Folder);
                if (fingerprint == status._hashedFingerprint && status._hashedAgainst == installed) continue;
                modified = ContentHasher(p.Folder, cancel) != installed;
            }
            // Its folder moved mid-look, as an install does: looked at again on the next check.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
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
    }

    /// <summary>An <paramref name="unattended"/> check never prompts for a sign-in.</summary>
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

    private static bool IsNewer(string? latest, string? have)
        => PackageVersion.ParseOrNull(latest) is { } newest && PackageVersion.ParseOrNull(have) is { } current && newest > current;

    private async Task CheckEachForUpdatesAsync(IEnumerable<string>? names, CancellationToken cancel)
    {
        HashSet<string>? wanted = names == null ? null : new(names, StringComparer.OrdinalIgnoreCase);
        ProjectManifest manifest = ReadState().Manifest;
        foreach (InstalledPackage p in _packages.Where(p => p.Source == PackageSource.Remote && p.Spec.Length > 0 && (wanted == null || wanted.Contains(p.Name))))
        {
            cancel.ThrowIfCancellationRequested();
            string? scheme = PackageSources.SchemeOf(p.Spec);
            if (scheme == null || !PackageSources.IsEnabled(scheme)) continue;
            PackageStatus status = _status.GetOrAdd(p.Name, _ => new PackageStatus());
            int generation = Volatile.Read(ref status._generation);
            try
            {
                IPackageSource impl = PackageSources.For(p.Spec);
                string spec = impl.Normalize(p.Spec);
                IReadOnlyList<string> versions = await impl.ListVersionsAsync(spec, cancel);
                status.AvailableVersions = [.. PackageVersion.NewestFirst(versions)];
                string? latest = PackageVersion.Latest(await impl.UpdateCandidatesAsync(spec, versions, cancel));
                bool available;
                // Prowl's own follow the manifest's range, which the bundled version may be behind.
                if (scheme == "prowl" && p.Pin == null)
                {
                    string? range = manifest.Dependencies.GetValueOrDefault(p.Name)?.Range;
                    latest = versions.FirstOrDefault(v => range == null || impl.Satisfies(v, range));
                    available = IsNewer(latest, p.Resolved);
                }
                else if (PackageVersion.ParseOrNull(p.Pin) != null && PackageVersion.ParseOrNull(latest) != null)
                    available = IsNewer(latest, p.Pin);
                else
                {
                    ResolvedPackage resolved = await impl.ResolveAsync(spec, p.Pin, cancel);
                    available = p.Resolved != null && resolved.Resolved != p.Resolved;
                }
                status.LatestVersion = latest;
                // A version installed meanwhile is not the one this compared.
                status.UpdateAvailable = Volatile.Read(ref status._generation) == generation ? available
                    : IsNewer(latest, Find(p.Name)?.Pin ?? Find(p.Name)?.Resolved);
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

        new CoreUpdates(Layout.LibraryFolder).Record(_packages
            .Where(p => p.Pin == null && StatusOf(p.Name) is { UpdateAvailable: true, LatestVersion: not null } && BundledPackages.Current?.Find(p.Name) is { Core: true })
            .Select(p => new CoreUpdate(p.Name, p.Version, StatusOf(p.Name).LatestVersion!)));
    }

    /// <summary>Adds back the default packages the project had removed.</summary>
    public IReadOnlyList<PackageOperation> RestoreDefaults()
        => [.. RemovedDefaults().Select(name => Add(ProwlSource.Prefix + name))];

    public IReadOnlyList<string> RemovedDefaults()
    {
        try { return [.. ReadState().Manifest.RemovedDefaults.Where(n => BundledPackages.Current?.Find(n) != null)]; }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException) { return []; }
    }

    private int _updateChecks;

    public bool IsCheckingForUpdates => Volatile.Read(ref _updateChecks) > 0;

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

    public PackageOperation? RestoreOnOpen()
    {
        PackageOperation? orphans = RemoveOrphans(OperationOrigin.OnOpen);
        PackageOperation? refresh = RefreshBuilds(OperationOrigin.OnOpen);
        return (RestoresOnOpen ? RestoreMissing(origin: OperationOrigin.OnOpen) : null) ?? refresh ?? orphans;
    }

    /// <summary>
    /// Removes installed packages that neither the manifest nor anything it needs asks for, such as those a package stopped
    /// asking for. Null when there are none. A package with edits of its own is left as it is.
    /// </summary>
    public PackageOperation? RemoveOrphans(OperationOrigin origin = OperationOrigin.User)
    {
        string[] names;
        try { names = Orphans(ReadState(), origin); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException) { return null; }
        if (names.Length == 0) return null;

        return Enqueue("Remove unneeded packages", null, (op, cancel) =>
        {
            op.Quiet = true;
            Reload();
            var tx = new PackageTransaction(this, _installer);
            string[] orphans = Orphans((tx.Manifest, tx.Lock), origin);
            if (orphans.Length == 0) return Task.CompletedTask;
            tx.Drop(orphans, [$"Removed {string.Join(", ", orphans)}, which nothing needs any more."]);
            Commit(op, tx);
            return Task.CompletedTask;
        }, names, origin: origin);
    }

    private string[] Orphans((ProjectManifest Manifest, PackageLock Lock) state, OperationOrigin origin)
    {
        // A folder holding this editor's own build of a package compiles from its package.json, whatever older build the lock names.
        var ownBuilds = new Dictionary<string, IReadOnlyDictionary<string, PackageDependency>>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in state.Lock.Packages.Keys.Where(Layout.IsChildFolder))
            if (PackageMarker.Read(Layout.FolderOf(name)) is { } marker && BundledPackages.Current?.Find(name)?.Version == marker.Resolved
                && PackageDescriptor.TryRead(Layout.FolderOf(name), out _) is { } descriptor)
                ownBuilds[name] = descriptor.Dependencies;
        PackageGraph wanted = Graph(state.Manifest, state.Lock, planned: ownBuilds);
        return [.. state.Lock.Packages
            .Where(e => e.Value.Spec.Length > 0 && !state.Manifest.Dependencies.ContainsKey(e.Key) && !wanted.IsWanted(e.Key))
            .Select(e => e.Key)
            .Where(n => Find(n)?.State != FolderState.Modified
                && (!PackageOperation.IsUnattended(origin) || !_host.HasUnsavedEdits(Layout.FolderOf(n))))];
    }

    /// <summary>
    /// Replaces the compiled dlls of packages installed from this editor's own build when it was built again from the same sources.
    /// Null when none is out of date. A package with edits of its own is left as it is.
    /// </summary>
    public PackageOperation? RefreshBuilds(OperationOrigin origin = OperationOrigin.User)
    {
        if (BundledPackages.Current is not { Index.FromSource: true }) return null;
        string[] names = [.. _packages.Where(p => p.Source == PackageSource.Remote && p.State == FolderState.Ok && Directory.Exists(p.Folder)
                && PackageMarker.Read(p.Folder) is { } marker && BundledPackages.StaleBuild(p.Name, marker) != null)
            .Where(p => !PackageOperation.IsUnattended(origin) || !_host.HasUnsavedEdits(p.Folder)).Select(p => p.Name)];
        if (names.Length == 0) return null;

        return Enqueue("Update package builds", null, (op, cancel) =>
        {
            op.Quiet = true;
            for (int i = 0; i < names.Length; i++)
            {
                cancel.ThrowIfCancellationRequested();
                Reload();
                if (Find(names[i]) is not { State: FolderState.Ok } package || PackageMarker.Read(package.Folder) is not { } marker
                    || BundledPackages.StaleBuild(package.Name, marker) is not { } entry) continue;
                op.Report($"Updating {package.Name} ({i + 1} of {names.Length})", (float)i / names.Length);
                if (!RefreshBuild(package, marker, entry, cancel))
                {
                    op.Warn($"{package.Title} has changes of its own, so its compiled files were left as they are.");
                    continue;
                }
                if (_status.TryGetValue(package.Name, out PackageStatus? status))
                {
                    Interlocked.Increment(ref status._generation);
                    status.Modified = null;
                    status._hashedFingerprint = null;
                }
                Reconcile([package.Name]);
            }
            return Task.CompletedTask;
        }, names, origin: origin);
    }

    // The dlls beside an asmdef, written through a temporary file. False when the folder is not as it was installed.
    private bool RefreshBuild(InstalledPackage package, PackageMarker marker, BundleEntry entry, CancellationToken cancel)
    {
        string folder = Path.GetFullPath(package.Folder);
        if (marker.ContentHash == null || ContentHasher(folder, cancel) != marker.ContentHash) return false;

        using ZipArchive zip = ZipFile.OpenRead(Path.Combine(BundledPackages.Current!.Root, entry.Archive));
        string[] names = [.. zip.Entries.Select(e => e.FullName.Replace('\\', '/'))];
        foreach (ZipArchiveEntry file in zip.Entries)
        {
            string name = file.FullName.Replace('\\', '/');
            string directory = name[..(name.LastIndexOf('/') + 1)];
            if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Plugins/", StringComparison.Ordinal)
                || !names.Any(n => n.StartsWith(directory, StringComparison.Ordinal) && n.IndexOf('/', directory.Length) < 0 && n.EndsWith(".asmdef", StringComparison.Ordinal))) continue;

            cancel.ThrowIfCancellationRequested();
            string path = Path.GetFullPath(Path.Combine(folder, name));
            if (!path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal)) continue;
            using var data = new MemoryStream();
            using (Stream stream = file.Open()) stream.CopyTo(data);
            if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(data.GetBuffer().AsSpan(0, (int)data.Length))) continue;

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = path + ".refresh";
            File.WriteAllBytes(temp, data.ToArray());
            File.Move(temp, path, overwrite: true);
        }
        PackageMarker.SetBuild(folder, entry.BuildHash!, ContentHasher(folder, cancel));
        return true;
    }

    public bool RestoresOnOpen => RestoreMode != RestoreOnOpenMode.Manual
        && _packages.Any(p => p.Source == PackageSource.Remote && p.State is FolderState.Missing or FolderState.NeedsRestore);

    /// <summary>Whether one of Prowl's packages can be kept at the version installed, or let follow updates again.</summary>
    public static bool CanPin(InstalledPackage package)
        => package is { Source: PackageSource.Remote, SourceScheme: "prowl", State: FolderState.Ok or FolderState.Modified }
            && (package.Pin != null || package.Resolved is { } version && !BundledPackages.IsSourceBuild(version));

    public PackageOperation SetPinned(string name, bool pinned)
    {
        if (Find(name) is not { } package || !CanPin(package))
            return Failed($"Change {name}", name, $"'{name}' has no released version installed to stay on.");
        // Its version can only stay when this editor would also choose it.
        if (!pinned && !KeepsVersion(package)) return ChangeVersion(package.Name, null, false, take: null, fresh: true);

        return Enqueue(pinned ? $"Keep {package.Title} at {package.Version}" : $"Let {package.Title} update", package.Name, (op, _) =>
        {
            SetPinnedNow(op, package.Name, pinned);
            op.Quiet = true;
            return Task.CompletedTask;
        });
    }

    private bool KeepsVersion(InstalledPackage package)
    {
        BundleEntry? own = BundledPackages.StandInFor(package.Name, new PackageLockEntry { Spec = package.Spec, Resolved = package.Resolved! });
        return (own == null || own.Version == package.Resolved)
            && PackageDescriptor.TryRead(Layout.FolderOf(package.Name), out _) is { } descriptor && BundledPackages.SupportsEngine(descriptor.Engine);
    }

    private void SetPinnedNow(PackageOperation op, string name, bool pinned)
    {
        var tx = new PackageTransaction(this, _installer) { WritesManifest = true };
        string folder = Layout.FolderOf(name);
        if (!tx.Lock.Packages.TryGetValue(name, out PackageLockEntry? entry) || PackageMarker.Read(folder)?.Resolved != entry.Resolved)
            throw new PackageException($"'{name}' isn't installed as the lock file has it. Restore it first.");

        PackageDependency listed = tx.Manifest.Dependencies.GetValueOrDefault(name) ?? new(entry.Spec, null);
        bool inRange = listed.Range != null && PackageSources.For(entry.Spec).Satisfies(entry.Resolved, listed.Range);
        entry.Pin = pinned ? entry.Resolved : null;
        tx.Manifest.Dependencies[name] = listed with { Version = entry.Pin, Range = inRange ? listed.Range : BundledPackages.RangeFrom(entry.Resolved) };
        Commit(op, tx);
        PackageMarker.SetPin(folder, entry.Pin);
    }

    public PackageOperation SetEditable(string name, bool editable)
    {
        if (Find(name) is not { Source: PackageSource.Remote } package) return NotRemote($"Change {name}", name);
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

    public PackageOperation MakeLocalCopy(string name)
    {
        if (Find(name) is not { Source: PackageSource.Remote } package) return NotRemote($"Make {name} local", name);
        return Enqueue($"Make {package.Title} a local copy", package.Name, (op, _) =>
        {
            MakeLocalNow(op, package.Name);
            return Task.CompletedTask;
        });
    }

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

    public PackageOperation ReviewChanges(string name, OperationOrigin origin = OperationOrigin.User)
    {
        if (Find(name) is not { Source: PackageSource.Remote } package) return NotRemote($"Review {name}", name);

        return Enqueue($"Review changes to {package.Title}", package.Name, async (op, cancel) =>
        {
            IReadOnlyList<string> files = await ChangedFilesAsync(package.Name, cancel);
            op.Quiet = true;
            if (files.Count == 0) return;
            ChangedFilesChoice choice = await _host.AskAboutChangedFilesAsync(package.Name, files, cancel);
            op.Quiet = choice == ChangedFilesChoice.Later;
            if (!ActOn(op, package.Name, choice)) return;
            op.Note("Discarding changes.");
            await DiscardNow(op, package.Name, cancel);
        }, origin: origin);
    }

    // Returns whether the edits are to be discarded, which is left to the caller.
    private bool ActOn(PackageOperation op, string name, ChangedFilesChoice choice)
    {
        if (choice == ChangedFilesChoice.Keep) SetEditableNow(op, name, true);
        else if (choice == ChangedFilesChoice.MakeLocalCopy) MakeLocalNow(op, name);
        return choice == ChangedFilesChoice.Discard;
    }

    private Task DiscardNow(PackageOperation op, string name, CancellationToken cancel)
    {
        var tx = new PackageTransaction(this, _installer);
        PackageLockEntry entry = tx.Lock.Packages.GetValueOrDefault(name)
            ?? throw new PackageException($"'{name}' is not in the lock file, so there is nothing to put back.");
        return InstallLockedAsync(op, tx, name, entry, listed: false, cancel);
    }

    private async Task InstallLockedAsync(PackageOperation op, PackageTransaction tx, string name, PackageLockEntry entry, bool listed, CancellationToken cancel,
        bool check = true)
    {
        StagedPackage staged = await (check ? _installer.StageLockedAsync(name, entry, cancel) : _installer.StageUncheckedAsync(name, entry, cancel));
        InstallAndCommit(op, tx, [new PlannedPackage(name, entry.Spec, entry.Pin, staged, entry.AddedFor ?? [])], listed, cancel);
    }

    public PackageOperation AddFromDisk(string sourceFolder)
    {
        string source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceFolder));
        if (string.Equals(source, Layout.ProjectFolder, PackageFiles.PathComparison))
            return Failed("Add from disk", null, "That folder is this project. Pick a package folder outside it, or one beside it.");
        PackageDescriptor? descriptor = PackageDescriptor.TryRead(source, out string? error);
        if (descriptor == null) return Failed("Add from disk", null, error ?? $"'{source}' has no package.json.");
        if (!PackageDescriptor.IsValidName(descriptor.Name, out string nameError)) return Failed("Add from disk", null, nameError);

        return Enqueue($"Add {descriptor.Title}", descriptor.Name, (op, cancel) => AddLocal(op, descriptor.Name, staged =>
        {
            PackageFiles.CopyDirectory(source, staged, includeMeta: true, cancel, leaveOut: PackageFiles.IsGit, skipFolder: ProjectInside(source));
            StripInstallMarker(staged);
        }));
    }

    public PackageOperation CreateLocal(NewPackageOptions options)
    {
        if (!PackageDescriptor.IsValidName(options.Name, out string nameError))
            return Failed("Create package", null, nameError);

        string name = options.Name;
        return Enqueue($"Create {(string.IsNullOrWhiteSpace(options.DisplayName) ? name : options.DisplayName)}", name, (op, _) => AddLocal(op, name, staged =>
        {
            var descriptor = new PackageDescriptor
            {
                Name = name,
                DisplayName = string.IsNullOrWhiteSpace(options.DisplayName) ? name : options.DisplayName.Trim(),
                Version = PackageVersion.ParseOrNull(options.Version?.Trim()) != null ? options.Version!.Trim() : "1.0.0",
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
        }));
    }

    private Task AddLocal(PackageOperation op, string name, Action<string> fill)
    {
        if (Directory.Exists(Layout.FolderOf(name)) || Find(name) != null)
            throw new PackageException($"A package named '{name}' is already in this project.");
        string staged = Path.Combine(Layout.StagingFolder, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staged);
        try
        {
            fill(staged);
            PackageFiles.SeedMetaFiles(staged, name, null, _installer.ImporterFor);
            _installer.CheckGuids([(name, staged)]);
            var tx = new PackageTransaction(this, _installer);
            tx.Place(name, staged);
            tx.Lock.Packages.Remove(name);
            tx.WritesManifest = tx.Manifest.Editable.Remove(name);
            Commit(op, tx);
        }
        finally { PackageFiles.TryDelete(staged); }
        op.InstalledName = name;
        return Task.CompletedTask;
    }

    // This project when it sits inside folder, as a sample project in a package repository does.
    private string? ProjectInside(string folder)
    {
        string project = Layout.ProjectFolder;
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return project.StartsWith(root + Path.DirectorySeparatorChar, PackageFiles.PathComparison) ? project : null;
    }

    private static void StripInstallMarker(string folder)
    {
        FolderLock.Clear(folder);
        string ignore = Path.Combine(folder, ".gitignore");
        if (File.Exists(ignore) && File.ReadAllText(ignore).Trim() == "*") File.Delete(ignore);
    }

    public PackageOperation ExportCopy(string name, string destinationFolder)
    {
        if (Find(name) is not { State: not (FolderState.Missing or FolderState.Invalid), Folder: not null } found)
            return Failed($"Export {name}", name, $"'{name}' is not an installed package.");

        string target = Path.GetFullPath(Path.Combine(destinationFolder, found.Name));
        return Enqueue($"Export {found.Title}", found.Name, (op, cancel) =>
        {
            if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
                throw new PackageException($"'{target}' already exists and is not empty.");
            if (target.StartsWith(Layout.ProjectFolder + Path.DirectorySeparatorChar, PackageFiles.PathComparison))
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
                PackageFiles.TryDelete(partial);
                throw;
            }
            op.Note($"Exported to {target}.");
            return Task.CompletedTask;
        });
    }
}
