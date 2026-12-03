// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Editor.Projects;

namespace Prowl.Editor.Packages;

/// <summary>
/// Installs, updates and removes the packages of the open project, and keeps the ones that are locked from being
/// edited.
/// </summary>
/// <remarks>
/// <para>
/// A source package (GitHub or local) is a folder in the project's <c>Packages</c> folder, beside the manifest, or
/// kept in <c>Assets/Packages</c>; either way its asset path is <c>Packages/&lt;name&gt;</c>, so its scripts compile,
/// its plugins load and its assets import exactly like the project's own, and moving it between the two changes no
/// GUID or reference. GitHub packages are listed in
/// <c>Packages/manifest.json</c> and pinned to a commit in <c>Packages/packages-lock.json</c>, so a fresh clone restores
/// the same files; their folders carry a <c>.gitignore</c> so they are restored rather than committed. A folder with a
/// <c>package.json</c> that the manifest does not list is a local package, which the project owns and commits. NuGet
/// packages are the <c>PackageReference</c> items of <c>Directory.Build.props</c>.
/// </para>
/// <para>
/// GitHub packages start locked: their files are read only on disk and the asset database refuses to change them, so
/// an update can replace them safely. Unlocking one allows edits in place (the package then shows as modified), and a
/// local copy cuts it loose from GitHub for good. Local packages start unlocked.
/// </para>
/// <para>
/// Every change runs as a <see cref="PackageOperation"/> on a background thread, one at a time in the order asked
/// for. Everything is downloaded and checked first; then the change is made as one <see cref="PackageTransaction"/>,
/// so a failure, or the editor closing, leaves the project as it was. The installed list is an immutable snapshot
/// replaced after each change, safe to read from the UI every frame.
/// </para>
/// </remarks>
public sealed partial class PackageManager : AssetWriteGuard.IProvider, IDisposable
{
    /// <summary>
    /// The name of the folders that hold source packages: the project's Packages folder, beside manifest.json, where
    /// packages go, and Assets/Packages, for those kept in Assets. Either way a package's asset path is Packages/&lt;name&gt;.
    /// </summary>
    public const string InstallFolderName = Projects.PackageFolders.FolderName;

    private const int MaxDependencyDepth = 16;
    private const int KeptOperations = 30;
    private static readonly TimeSpan s_disposeWait = TimeSpan.FromSeconds(30);

    private static PackageManager? s_instance;
    private static readonly object s_instanceLock = new();

    // The work of a manager that outlived its close; the next manager waits for it before touching the same files.
    private static (string Root, Task Work) s_lingering = ("", Task.CompletedTask);

    // What RecoverBeforeOpen found, told by the Attach that follows it for the same project, with the hold on the
    // project's packages it took to look.
    private static (string Root, string? Message, FileStream Ownership)? s_recoveredEarly;

    private const string OwnershipFileName = "owner.lock";
    private const string BuildLockFileName = "build.lock";
    private const string OwnedElsewhere = "Another Prowl editor, or a command line build, has this project's packages open, so nothing is changed here. Changes resume on their own once it lets go of them.";
    private const string StillFinishing = "A package change from before is still finishing, so nothing is changed here yet. Changes resume on their own once it's done.";

    /// <summary>The package manager of the open project, or null when none is open.</summary>
    public static PackageManager? Instance => s_instance;

    public Project Project { get; }

    /// <summary>Absolute path of the project's <c>Packages</c> folder, where packages go.</summary>
    public string InstallRoot { get; }

    /// <summary>Absolute path of <c>Assets/Packages</c>, where a package kept in Assets is.</summary>
    public string AssetsInstallRoot { get; }
    public string ManifestPath { get; }
    public string LockPath { get; }
    public string PropsPath { get; }

    /// <summary>Where the files a change replaced or removed are kept when they held edits: <c>Library/PackageManager/Backups</c>.</summary>
    public string BackupRoot { get; }

    private string WorkPath { get; }
    private string TransactionPath { get; }

    /// <summary>What this computer has of each GitHub package (see <see cref="InstalledRecords"/>).</summary>
    private string InstalledPath { get; }

    /// <summary>Which source packages were locked when this computer last read them, so a lock changed while the editor was closed is noticed.</summary>
    private string LockSeenPath { get; }

    /// <summary>Held open, unshared, by the manager that may change the project's packages: one per project, across processes.</summary>
    private string OwnershipPath { get; }

    /// <summary>
    /// Held shared by every build reading the project and unshared by a change being made, across processes, so a build
    /// and a change never overlap.
    /// </summary>
    private string BuildLockPath { get; }

    /// <summary>The project's central NuGet versions, <c>Directory.Packages.props</c>, when it manages them centrally.</summary>
    public string CentralPropsPath { get; }

    /// <summary>How the project versions its NuGet packages, as last read with the packages.</summary>
    public NuGetVersionInfo NuGetVersions { get; private set; } = NuGetVersionInfo.PerReference;

    // Open while this manager owns the project's packages. Without it, nothing is changed, rolled back or tidied away:
    // another editor or a build may be in the middle of a change.
    private volatile FileStream? _ownership;

    private readonly IPackageHost _host;
    private readonly GitHubClient _github;
    private readonly GitClient _git; // repositories not on github.com
    private readonly NuGetClient _nuget;
    private readonly HttpClient? _ownedHttp;

    private readonly object _queueLock = new();
    private Task _tail = Task.CompletedTask;
    private readonly object _reloadLock = new();
    private readonly object _refreshLock = new();
    private Task? _refreshing;
    private CancellationTokenSource? _scanStop;
    private readonly List<PackageOperation> _operations = [];
    private readonly ConcurrentDictionary<string, PackageStatus> _status = new(StringComparer.OrdinalIgnoreCase);

    private volatile IReadOnlyList<InstalledPackage> _packages = [];
    private volatile GuardState _guard = GuardState.Everything;
    private volatile string? _loadError;
    private volatile string? _loadErrorFile;

    // Whether each source package was locked when the list was last read, so a lock that changes on disk is noticed.
    // Kept in Library too (see LockSeenPath), and read from there by the first read of the list.
    private Dictionary<string, bool> _lockSeen = new(StringComparer.OrdinalIgnoreCase);
    private bool _lockSeenRead;
    private long _revision;
    private string _diskStamp = "";
    private bool _loadedOnce;
    private int _backgroundChecks;
    private volatile bool _disposed;

    // Set at the start of each operation from what the host gave when it was queued; read by that operation only.
    private Func<string, (string Importer, int Version)> _importers = DefaultImporters;
    private bool _touchesAssets;

    // Whether the operation running started a change, so a journal left behind is its own; and whether the read-only
    // marks are to be set again after it, as after a roll back.
    private bool _beganChange;
    private bool _relock;

    // Cancelled as the project closes, for work that is not an operation, such as an update check.
    private readonly CancellationTokenSource _closing = new();

    // Held from the first change an operation makes under Assets until it is done, so the asset database does not
    // import a folder half moved (see AssetWriteGuard.HoldsFileChanges).
    private IDisposable? _held;

    // What the write guard protects, swapped whole after each read so the main thread never sees half of one.
    private sealed record GuardState(HashSet<string> Locked, HashSet<string> Managed, bool HasPackages, bool ProtectAll)
    {
        public static readonly GuardState Everything = new([], [], true, true);
    }

    private PackageManager(Project project, IPackageHost host, GitHubClient? github, NuGetClient? nuget, GitClient? git)
    {
        Project = project;
        InstallRoot = project.PackagesPath;
        AssetsInstallRoot = project.AssetPackagesPath;
        ManifestPath = Path.Combine(project.PackagesPath, "manifest.json");
        LockPath = Path.Combine(project.PackagesPath, "packages-lock.json");
        PropsPath = Path.Combine(project.RootPath, "Directory.Build.props");
        WorkPath = Path.Combine(project.LibraryPath, "PackageManager", "Work");
        TransactionPath = Path.Combine(project.LibraryPath, "PackageManager", "Transaction");
        BackupRoot = Path.Combine(project.LibraryPath, "PackageManager", "Backups");
        InstalledPath = Path.Combine(project.LibraryPath, "PackageManager", "installed.json");
        LockSeenPath = Path.Combine(project.LibraryPath, "PackageManager", "locks.json");
        OwnershipPath = Path.Combine(project.LibraryPath, "PackageManager", OwnershipFileName);
        BuildLockPath = Path.Combine(project.LibraryPath, "PackageManager", BuildLockFileName);
        CentralPropsPath = Path.Combine(project.RootPath, NuGetPropsFile.CentralFileName);
        _host = host;

        if (github == null || nuget == null)
        {
            _ownedHttp = CreateHttpClient();
            github ??= new GitHubClient(_ownedHttp, GitHubClient.TokenFromEnvironment());
            nuget ??= new NuGetClient(_ownedHttp);
        }
        _github = github;
        _nuget = nuget;
        _git = git ?? new GitClient { GitHubToken = GitHubClient.TokenFromEnvironment() };

        // Looked for now, off this thread, so whether github.com goes through git is known by the time it's needed.
        _gitInstalled = new Lazy<Task<bool>>(() => Task.Run(async () =>
        {
            try { return await _git.IsAvailableAsync().ConfigureAwait(false); }
            catch (Exception) { return false; }
        }));
        if (_git.GitHubBase != null) _ = _gitInstalled.Value;
    }

    /// <summary>
    /// Starts managing <paramref name="project"/>'s packages, replacing the manager of the project before. A change the
    /// editor did not live to finish is rolled back first; then the packages are read, their locks put back on disk in
    /// the background, and anything the manifest lists that is missing is restored when <paramref name="restoreMissing"/>
    /// is set.
    /// </summary>
    public static PackageManager Attach(Project project, IPackageHost host, GitHubClient? github = null, NuGetClient? nuget = null, bool restoreMissing = true,
        GitClient? git = null)
    {
        lock (s_instanceLock)
        {
            s_instance?.Dispose();
            var manager = new PackageManager(project, host, github, nuget, git);

            // Opening a project must not fail because of its packages: whatever goes wrong here is shown in the
            // Package Manager, and until the packages are read every package folder stays protected.
            string? recovered = null;
            try
            {
                if (s_recoveredEarly is { } early && early.Root == project.RootPath)
                {
                    recovered = early.Message;
                    manager._ownership = early.Ownership;
                }
                else
                {
                    s_recoveredEarly?.Ownership.Dispose(); // looked at for another project, never opened
                    // The last manager's change, still finishing, holds the packages until it is done.
                    bool lingering = s_lingering.Root == project.RootPath && !s_lingering.Work.Wait(s_disposeWait);
                    manager._ownership = lingering ? null : OwnSoon(manager.OwnershipPath);
                    if (manager._ownership == null) manager._unrecovered = lingering ? StillFinishing : OwnedElsewhere;
                    else recovered = manager.RecoverInterruptedChange();
                }
                s_recoveredEarly = null;

                if (manager._ownership != null)
                {
                    // A change that is still half done is not trusted: nothing is changed, and the package folders are protected, until it is rolled back.
                    if (PackageTransaction.HasUnfinished(manager.TransactionPath))
                        manager._unrecovered = recovered ?? "A package change did not finish, and has not been rolled back yet.";
                    // What changes staged is tidied only once none is left to roll back, which might still look there.
                    else manager.CleanWorkFolder();
                }
                manager.Reload();
            }
            catch (Exception ex)
            {
                Runtime.Debug.LogException("[Packages] Reading the packages failed", ex);
                manager._loadError = $"The packages could not be read: {ex.Message}";
            }
            AssetWriteGuard.Register(manager);
            s_instance = manager;

            // A roll back that failed is a failure in the list, with Try Again, not a note.
            if (recovered != null)
            {
                if (manager.NeedsRecovery) manager.Record(RecoverTitle, error: recovered);
                else manager.Record(RecoverTitle, recovered);
            }
            manager.ApplyLocksInBackground();
            if (restoreMissing) manager.RestoreOnOpen();
            return manager;
        }
    }

    /// <summary>
    /// Restores in the background what is missing or doesn't match the project, as on opening it. What may hold edits
    /// made here is left for the user, who is shown it; the automatic restore looks at each. Null when there is
    /// nothing to restore, or the packages can't be changed now.
    /// </summary>
    public PackageOperation? RestoreOnOpen()
        => _ownership != null && LoadError == null && !IsBuilding && Packages.Any(p => p.NeedsRestore) ? RestoreMissing(automatic: true) : null;

    private int _builds;

    /// <summary>
    /// Keeps package changes off while a build reads the project, until the result is disposed. Null, with why, when
    /// a change is running or queued, or one didn't finish: the build would read packages half changed.
    /// </summary>
    public IDisposable? HoldForBuild(out string? reason)
    {
        if ((reason = ChangeRunning()) != null) return null;

        // Shared with other builds, and refused while a change, here or in another editor, holds it unshared. Tried a
        // few times, as another editor's look for builds holds it for a moment too.
        FileStream? shared = LockBuilds(FileShare.ReadWrite, tries: 5);
        if (shared == null)
        {
            reason = "Another Prowl editor is changing the project's packages.";
            return null;
        }

        lock (_operations)
        {
            // Looked at again with the lock held: a change queued here meanwhile, or one another editor began just
            // before, which its journal shows.
            reason = ChangeRunning() ?? (_ownership != null && _unrecovered != null || HasUnfinishedChange
                ? "A package change didn't finish and hasn't been rolled back yet." : null);
            if (reason != null)
            {
                shared.Dispose();
                return null;
            }
            _builds++;
            return new BuildHold(this, shared);
        }
    }

    private string? ChangeRunning()
    {
        lock (_operations)
            return _operations.FirstOrDefault(o => !o.IsDone) is { } active ? $"'{active.Title}' is changing the project's packages." : null;
    }

    /// <summary>Why a build can't start now, as <see cref="HoldForBuild"/> would say, holding nothing; null when it can.</summary>
    public string? BuildBlocked()
    {
        using IDisposable? hold = HoldForBuild(out string? reason);
        return reason;
    }

    /// <summary>Whether a build is reading the project, here or in another process, so package changes wait for it to finish.</summary>
    public bool IsBuilding
    {
        get
        {
            lock (_operations) return _builds > 0 || _otherBuild;
        }
    }

    // A build of this project in another process, as last looked for (see ReloadIfChanged).
    private volatile bool _otherBuild;

    // Taken around opening the build lock, so this editor's look for builds never stands in its own change's way.
    private readonly object _buildLockGate = new();

    // Tried again a few times when asked, a few milliseconds apart, for another process's momentary look.
    private FileStream? LockBuilds(FileShare share, int tries = 1)
    {
        for (int i = 0; ; i++)
        {
            lock (_buildLockGate)
                if (TryOwn(BuildLockPath, share) is { } stream) return stream;
            if (i + 1 >= tries) return null;
            Thread.Sleep(10);
        }
    }

    // Whether a build holds the build lock. Only the owner looks: a paused editor changes nothing for one to wait on.
    // Opened and closed inside the gate, so the look never stands in the way of a change starting here.
    private bool OtherBuildRunning()
    {
        if (_ownership == null) return false;
        lock (_buildLockGate)
        {
            using FileStream? probe = TryOwn(BuildLockPath);
            return probe == null;
        }
    }

    private const string BuildRunning = "A build is reading the project, so packages can't be changed until it finishes.";

    private sealed class BuildHold(PackageManager manager, FileStream shared) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            shared.Dispose();
            lock (manager._operations) manager._builds--;
        }
    }

    // The project's packages to this manager alone (or, shared, the build lock), or null when another has them.
    // Taking the packages as a project opens: another editor's look whether they're free holds the file for a moment,
    // which a few tries a few milliseconds apart wait out.
    private static FileStream? OwnSoon(string path)
    {
        for (int i = 0; ; i++)
        {
            if (TryOwn(path) is { } owned) return owned;
            if (i >= 9) return null;
            Thread.Sleep(10);
        }
    }

    private static FileStream? TryOwn(string path, FileShare share = FileShare.None)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, share);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Rolls back a package change the editor did not live to finish, before anything else reads the project: call it
    /// as soon as a project is opened, before its scripts compile or its assets import, so neither sees half a change.
    /// The <see cref="Attach"/> that follows says what was found.
    /// </summary>
    public static void RecoverBeforeOpen(Project project)
    {
        lock (s_instanceLock)
        {
            if (s_instance != null || s_lingering.Root == project.RootPath && !s_lingering.Work.IsCompleted) return; // Attach deals with it, once the old work is done
            s_recoveredEarly?.Ownership.Dispose();
            s_recoveredEarly = null;
            // Only the manager that owns the packages rolls back: another editor may be making that change right now.
            if (OwnSoon(Path.Combine(project.LibraryPath, "PackageManager", OwnershipFileName)) is not { } ownership) return;
            s_recoveredEarly = (project.RootPath, RecoverInterruptedChange(project), ownership);
        }
    }

    /// <summary>Stops managing packages, as when the project or the editor closes.</summary>
    public static void Detach()
    {
        lock (s_instanceLock)
        {
            s_instance?.Dispose();
            s_instance = null;
        }
    }

    /// <summary>
    /// Stops taking work and cancels what has not started changing the project. An operation that has started changing
    /// it is waited for, so the project is left whole; one that outlasts the wait is rolled back on the next start.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AssetWriteGuard.Unregister(this);
        lock (_operations)
            foreach (PackageOperation op in _operations)
                op.Cancel();
        // A background look for edits or updates has nothing to say once the project closes.
        lock (_refreshLock) _scanStop?.Cancel();
        _closing.Cancel();

        Task tail;
        lock (_queueLock) tail = _tail;
        bool finished = true;
        try
        {
            if (!tail.Wait(s_disposeWait))
            {
                finished = false;
                Runtime.Debug.LogWarning("[Packages] A package change was still running as the project closed. It is rolled back the next time the project opens.");
            }
        }
        catch (AggregateException) { } // each operation reports its own failure

        // The packages are let go once nothing here is changing them, so the next owner finds them whole: read as that
        // happens, since a Resume still running may only take them then. The next Attach waits for the letting go
        // itself, not just the work, so it doesn't find them still held.
        if (finished) ReleaseOwnership();
        else s_lingering = (Project.RootPath, tail.ContinueWith(_ => ReleaseOwnership(), TaskScheduler.Default));

        _ownedHttp?.Dispose();
    }

    private void ReleaseOwnership()
    {
        FileStream? ownership = _ownership;
        _ownership = null;
        ownership?.Dispose();
    }

    /// <summary>Completes once every operation queued so far, and the work chained after them, is done.</summary>
    internal Task WhenIdle()
    {
        lock (_queueLock) return _tail;
    }

    /// <summary>Whether a package change did not finish and is not rolled back yet, so the package files can't be trusted.</summary>
    internal bool HasUnfinishedChange => PackageTransaction.HasUnfinished(TransactionPath);

    internal static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };

        // Each request sets its own time limit: short for API calls, long for downloads.
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };

        // GitHub refuses API calls without a user agent. Kept generic: it names the tool, not the user.
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Prowl-Editor-PackageManager/1.0");
        return http;
    }

    // ================================================================
    //  State
    // ================================================================

    /// <summary>Every installed package, source packages first then NuGet, each by name.</summary>
    public IReadOnlyList<InstalledPackage> Packages => _packages;

    /// <summary>Goes up whenever <see cref="Packages"/> is replaced, so a view can tell its copy is stale.</summary>
    public long Revision => Interlocked.Read(ref _revision);

    /// <summary>
    /// Why the manifest, lock file or Directory.Build.props could not be read, or null. While it is set, the list
    /// shows what was last read successfully and nothing can be changed.
    /// </summary>
    public string? LoadError => _loadError;

    /// <summary>The file or folder <see cref="LoadError"/> is about, when it is about one, so the user can open it.</summary>
    public string? LoadErrorFile => _loadErrorFile;

    // Set while a change that did not finish could not be rolled back: the project's package files are then not trusted.
    private volatile string? _unrecovered;

    /// <summary>Whether the packages are blocked by a change that did not finish and could not be rolled back.</summary>
    public bool NeedsRecovery => _unrecovered != null;

    /// <summary>The title of the operation that finishes or rolls back an interrupted change.</summary>
    public const string RecoverTitle = "Recover packages";

    /// <summary>The title of <see cref="RetryRecovery"/> while another editor or a build has the packages.</summary>
    public const string ResumeTitle = "Resume package changes";

    /// <summary>Why the packages can't be changed now, if they can't.</summary>
    /// <remarks>A file that can't be read comes first: until it's fixed, nothing else can be put right.</remarks>
    public PackageBlock Block => _loadErrorFile != null ? PackageBlock.Unreadable
        : _ownership == null ? PackageBlock.Paused
        : _unrecovered != null ? PackageBlock.Unfinished
        : _loadError != null ? PackageBlock.Unreadable
        : IsBuilding ? PackageBlock.Building
        : PackageBlock.None;

    /// <summary>Why the packages are paused or a change is unfinished, said beside a file that can't be read; or null.</summary>
    public string? BlockReason => _unrecovered;

    /// <summary>Whether this editor has the project's packages, rather than another editor or a build.</summary>
    public bool OwnsPackages => _ownership != null;

    /// <summary>
    /// Whether what had the project's packages let go of them, so <see cref="RetryRecovery"/> would take them back: a
    /// look that takes nothing.
    /// </summary>
    public bool PackagesFree()
    {
        if (_ownership != null) return true;
        using FileStream? probe = TryOwn(OwnershipPath);
        return probe != null;
    }

    /// <summary>Whether <see cref="RetryRecovery"/> is queued or running.</summary>
    public bool IsRetrying
    {
        get
        {
            lock (_operations) return _operations.Any(o => !o.IsDone && o.Title is RecoverTitle or ResumeTitle);
        }
    }

    /// <summary>
    /// Tries again to roll back a change that did not finish, or to take the packages back once another editor or a
    /// build lets go of them, in turn with other operations so none is running.
    /// </summary>
    /// <param name="automatic">
    /// Started by the editor's own look for the packages being let go, not by the user: still held, as when another
    /// paused editor took them first, it is turned away without a word.
    /// </param>
    public PackageOperation RetryRecovery(bool automatic = false)
        => Enqueue(_ownership == null ? ResumeTitle : RecoverTitle, null, (op, _) =>
        {
            if (automatic) op.Quiet = true;
            // The packages are taken now that whatever had them let go; what that left in Work is tidied. Still held,
            // it's "not now", not a failure: changes resume on their own once they're let go.
            bool resumed = _ownership == null;
            if (resumed)
            {
                FileStream owned = TryOwn(OwnershipPath) ?? throw NotNow(op, _unrecovered ?? OwnedElsewhere);
                // Closed meanwhile: let go again, as the close may have let go of nothing before this took them.
                if (_disposed)
                {
                    owned.Dispose();
                    throw new OperationCanceledException();
                }
                _ownership = owned;
                op.Quiet = true; // the status bar and a toast say package changes resumed
            }

            // Folders move back, so the asset database waits for them as it does for any change.
            _held ??= AssetWriteGuard.HoldFileChanges();
            string? result = RecoverInterruptedChange();
            if (PackageTransaction.HasUnfinished(TransactionPath))
            {
                _unrecovered = result ?? _unrecovered;
                throw new PackageException(_unrecovered ?? "The unfinished change could not be rolled back.");
            }
            _unrecovered = null;
            // What whoever had the packages left in Work goes only now: a roll back still to come might have looked there.
            if (resumed) CleanWorkFolder();
            // A move back across drives loses the read-only marks, and none were set while recovery was pending.
            _relock = true;
            if (result != null) op.Note(result);
            return Task.CompletedTask;
        }, resumes: true);

    /// <summary>
    /// The package called <paramref name="name"/>. One spelled exactly so comes first: a NuGet id and a local package
    /// can differ only in case.
    /// </summary>
    public InstalledPackage? Find(string name)
    {
        IReadOnlyList<InstalledPackage> packages = _packages;
        return packages.FirstOrDefault(p => p.Name.Equals(name, StringComparison.Ordinal))
            ?? packages.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The source package whose folder is <paramref name="assetFolder"/> (relative to Assets), or null.</summary>
    public InstalledPackage? FindByAssetFolder(string assetFolder)
    {
        string path = AssetWriteGuard.Normalize(assetFolder);
        foreach (InstalledPackage package in _packages)
            if (package.AssetFolder != null && package.AssetFolder.Equals(path, StringComparison.OrdinalIgnoreCase))
                return package;
        return null;
    }

    /// <summary>The source package that <paramref name="assetPath"/> (relative to Assets) is, or is inside of, or null.</summary>
    public InstalledPackage? FindContaining(string assetPath)
        => PackageNameOf(AssetWriteGuard.Normalize(assetPath), out _) is { } name ? FindByAssetFolder($"{InstallFolderName}/{name}") : null;

    // For Packages/<name>/..., the name, and whether the path is the package folder itself.
    private static string? PackageNameOf(string path, out bool isRoot)
    {
        isRoot = false;
        if (!path.StartsWith(InstallFolderName + "/", StringComparison.OrdinalIgnoreCase)) return null;
        string rest = path[(InstallFolderName.Length + 1)..];
        int slash = rest.IndexOf('/');
        isRoot = slash < 0;
        return slash < 0 ? rest : rest[..slash];
    }

    public PackageStatus StatusOf(string name) => _status.TryGetValue(name, out PackageStatus? status) ? status : PackageStatus.None;

    // The status the manager writes to, made on first use; only for packages it is actually looking at.
    private PackageStatus StatusFor(string name) => _status.GetOrAdd(name, _ => new PackageStatus());

    /// <summary>The operations of this session, oldest first, the running and queued ones included.</summary>
    public IReadOnlyList<PackageOperation> Operations
    {
        get { lock (_operations) return [.. _operations]; }
    }

    /// <summary>The operation running now, else the first one waiting, else null.</summary>
    public PackageOperation? ActiveOperation
    {
        get
        {
            lock (_operations)
                return _operations.FirstOrDefault(o => o.State == PackageOperationState.Running)
                    ?? _operations.FirstOrDefault(o => o.State == PackageOperationState.Queued);
        }
    }

    public bool IsBusy => ActiveOperation != null;

    /// <summary>The running or queued operation for a package, so its row can show a spinner.</summary>
    public PackageOperation? OperationFor(string name)
    {
        lock (_operations)
            return _operations.FirstOrDefault(o => !o.IsDone && o.IsFor(name));
    }

    /// <summary>Re-reads everything from disk if any of the package files changed since the last read. Cheap enough to call every frame.</summary>
    public void ReloadIfChanged()
    {
        if (IsBusy) return; // the running operation reloads when it is done

        // A build in another process, so changes are offered once it's done rather than refused. Not kept when a change
        // began meanwhile, as the change's own hold on the lock reads the same, nor while a build here holds it, so
        // the end of that build isn't followed by a second of looking busy.
        bool otherBuild = OtherBuildRunning();
        lock (_operations)
            if (!IsBusy) _otherBuild = otherBuild && _builds == 0;

        // A folder that can't be listed reads as "", as Reload records it, so it is reloaded once, not every second.
        string stamp;
        try { stamp = DiskStamp(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { stamp = ""; }
        if (stamp != _diskStamp) Reload();
    }

    /// <summary>
    /// Re-reads the manifest, lock file, Directory.Build.props and the package folders. When the manifest or lock file
    /// cannot be read, what was last read stays (so nothing is unlocked by a typo); before anything has been read,
    /// every package folder is protected until the file is fixed.
    /// </summary>
    public void Reload()
    {
        lock (_reloadLock)
        {
            // A folder that goes while it is listed is read again next time.
            string stamp;
            try { stamp = DiskStamp(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { stamp = ""; }
            string? error = null;
            ProjectManifest? manifest = null;
            PackageLock? lockFile = null;
            IReadOnlyList<NuGetReference>? references = null;

            string? errorFile = null;
            try { manifest = ProjectManifest.Load(ManifestPath); }
            catch (Exception ex) { (error, errorFile) = ($"Packages/manifest.json couldn't be read: {ex.Message}", ManifestPath); }
            try { lockFile = PackageLock.Load(LockPath); }
            catch (Exception ex) when (error == null) { (error, errorFile) = ($"Packages/packages-lock.json couldn't be read: {ex.Message}", LockPath); }
            catch (Exception) { }
            try { references = NuGetPropsFile.Read(PropsPath); }
            catch (Exception ex) when (error == null) { (error, errorFile) = ($"Directory.Build.props couldn't be read: {ex.Message}", PropsPath); }
            catch (Exception) { }
            // Under central package management a reference's version is read from where it is set; when that can't be
            // read, what was read last stays, as for the other files.
            NuGetVersionInfo versions = NuGetVersions;
            if (references != null)
            {
                try { versions = NuGetPropsFile.ReadVersioning(PropsPath); }
                catch (Exception ex) when (error == null) { (error, errorFile) = ($"{NuGetPropsFile.CentralFileName} couldn't be read: {ex.Message}", CentralPropsPath); }
                catch (Exception) { }
            }
            NuGetVersions = versions;
            bool setAbove = versions.Versioning == NuGetVersioning.CentralElsewhere;
            string? centralFile = versions.CentralFile is { } setIn ? Path.GetRelativePath(Project.RootPath, setIn).Replace('\\', '/') : null;

            if (manifest == null || lockFile == null)
            {
                if (!_loadedOnce || _unrecovered != null) _guard = GuardState.Everything;
                Publish(_packages, error, stamp, errorFile);
                return;
            }

            var list = new List<InstalledPackage>();
            InstalledRecords installed = InstalledRecords.Load(InstalledPath);
            // A file that can't be read is said first; the pause or roll back waiting beside it is BlockReason.
            if (error == null && _unrecovered is { } unrecovered) error = unrecovered;

            try
            {
                // Remote packages, as the manifest lists them.
                foreach ((string name, string spec) in manifest.Dependencies)
                    list.Add(Safely(name, PackageSource.GitHub, () => ReadRemote(name, spec, manifest, lockFile, installed)));

                // Local packages: package folders the manifest does not list.
                {
                    foreach ((string name, string folder) in PackageFolderList())
                    {
                        if (manifest.Dependencies.ContainsKey(name)) continue;
                        // A package has a package.json; one installed from a repository without one is known by its marker.
                        if (!File.Exists(Path.Combine(folder, PackageDescriptor.FileName)) && !File.Exists(Path.Combine(folder, InstalledRecords.MarkerName))) continue;
                        list.Add(Safely(name, PackageSource.Local, () => ReadLocal(name, folder, manifest, lockFile, installed)));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The folder itself could not be listed: keep what was read last, as for an unreadable manifest.
                if (!_loadedOnce) _guard = GuardState.Everything;
                Publish(_packages, $"The package folders couldn't be read: {ex.Message}", stamp, InstallRoot);
                return;
            }

            // NuGet; when the props file cannot be read, the NuGet packages last read stay.
            IEnumerable<InstalledPackage> nuget = references == null
                ? _packages.Where(p => p.Source == PackageSource.NuGet)
                : references
                    .OrderBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
                    .DistinctBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
                    .Select(reference =>
                    {
                        string version = reference.Version.Length > 0 ? reference.Version : versions.VersionOf(reference.Id) ?? "";
                        return new InstalledPackage
                        {
                            Name = reference.Id,
                            DisplayName = reference.Id,
                            Source = PackageSource.NuGet,
                            Version = version,
                            EditorOnly = reference.EditorOnly,
                            // One carrying its own version (a VersionOverride) is the project's to change.
                            VersionSetAbove = setAbove && reference.Version.Length == 0,
                            // Without a version anywhere it can see, it won't restore unless one is set where this can't look.
                            Problem = version.Length > 0 ? null : centralFile != null
                                ? $"{centralFile} sets no version for it, so it won't restore. {(setAbove ? "Add one there." : "Choose one under Version, or add one there.")}"
                                : "Its reference in Directory.Build.props has no version, and no Directory.Packages.props sets one, so it won't restore. Choose one under Version.",
                            ProblemLevel = ProblemLevel.Warning,
                        };
                    });
            list.AddRange(nuget);

            _guard = _unrecovered != null ? GuardState.Everything : new GuardState(
                // A missing GitHub package is protected too, so nothing is written where its restore will go.
                new HashSet<string>(list.Where(p => p.IsLocked || p.Source == PackageSource.GitHub && p.IsMissing).Select(p => p.Name), StringComparer.OrdinalIgnoreCase),
                new HashSet<string>(list.Where(p => p.Source == PackageSource.GitHub).Select(p => p.Name), StringComparer.OrdinalIgnoreCase),
                list.Any(p => p.IsSourcePackage),
                ProtectAll: false);
            _loadedOnce = true;
            Publish(list, error, stamp, errorFile);
            RemoveRestoreMarkers(list);

            // A pull can lock or unlock a package: its files' read-only marks follow, after any change that is running.
            // The first read compares with the last one before the editor closed, as a pull may have come meanwhile.
            // While a roll back is pending nothing is touched, and the flip is still seen once it is done.
            if (_unrecovered != null) return;
            if (!_lockSeenRead)
            {
                _lockSeen = ReadLockSeen();
                _lockSeenRead = true;
            }
            List<string> flipped = [.. list.Where(p => p.IsSourcePackage && !p.IsMissing && _lockSeen.TryGetValue(p.Name, out bool was) && was != p.IsLocked)
                .Select(p => p.Name)];
            Dictionary<string, bool> seen = list.Where(p => p.IsSourcePackage && !p.IsMissing).DistinctBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(p => p.Name, p => p.IsLocked, StringComparer.OrdinalIgnoreCase);
            if (seen.Count != _lockSeen.Count || seen.Any(s => !_lockSeen.TryGetValue(s.Key, out bool was) || was != s.Value))
                SaveLockSeen(seen);
            _lockSeen = seen;
            if (flipped.Count > 0) ApplyLocksInBackground(new HashSet<string>(flipped, StringComparer.OrdinalIgnoreCase));
        }
    }

    private Dictionary<string, bool> ReadLockSeen()
    {
        var seen = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(LockSeenPath) && JsonSerializer.Deserialize<Dictionary<string, bool>>(File.ReadAllText(LockSeenPath)) is { } read)
                foreach ((string name, bool locked) in read) seen[name] = locked;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Only a hint: without it, a lock that changed while the editor was closed is put right by the next change to it.
            Runtime.Debug.LogWarning($"[Packages] Could not read which packages were locked: {ex.Message}");
        }
        return seen;
    }

    private void SaveLockSeen(Dictionary<string, bool> seen)
    {
        try { PackageJson.WriteAtomic(LockSeenPath, JsonSerializer.Serialize(seen, PackageJson.Indented)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Runtime.Debug.LogWarning($"[Packages] Could not save which packages are locked: {ex.Message}");
        }
    }

    private void Publish(IReadOnlyList<InstalledPackage> list, string? error, string stamp, string? errorFile = null)
    {
        _packages = list;
        _loadErrorFile = errorFile;
        _loadError = error;
        _diskStamp = stamp;
        Interlocked.Increment(ref _revision);
    }

    // One package that cannot be read is shown with the reason, and the others are read as usual.
    private InstalledPackage Safely(string name, PackageSource source, Func<InstalledPackage> read)
    {
        try { return read(); }
        catch (Exception ex)
        {
            Runtime.Debug.LogWarning($"[Packages] {name} could not be read: {ex.Message}");
            return new InstalledPackage
            {
                Name = name,
                DisplayName = name,
                Source = source,
                // Locked, so nothing writes into a package whose state is not known.
                Editable = false,
                Problem = $"It couldn't be read: {ex.Message}",
                Unusable = true,
            };
        }
    }

    // What this computer has in a package's folder: the marker the folder carries, which moves with the files and
    // survives a deleted Library, or else the record in Library.
    private static InstalledRecords.Entry? InstalledHere(string name, string? folder, InstalledRecords installed)
        => InstalledRecords.ReadMarker(folder) ?? (installed.Packages.TryGetValue(name, out InstalledRecords.Entry? entry) ? entry : null);

    /// <summary>
    /// Whether a package's folder holds something other than the project asks for: another spec than the manifest's,
    /// as after a pull that changed it, or another commit than the lock file pins.
    /// </summary>
    private static bool IsOutOfSync(string spec, PackageLockEntry? entry, InstalledRecords.Entry? here)
        => here != null && (!SameSpec(here.Spec, spec)
            || here.Commit != null && entry?.Commit != null && !here.Commit.Equals(entry.Commit, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether two specs ask for the same repository, ref and folder, however they are written: "owner/repo" and its
    /// full URL are the same package, so rewriting one as the other moves nothing.
    /// </summary>
    internal static bool SameSpec(string? a, string? b)
        => string.Equals(a, b, StringComparison.Ordinal)
            || GitHubLocator.TryParse(a, out GitHubLocator x) && GitHubLocator.TryParse(b, out GitHubLocator y)
                && x.SamePackageAs(y) && string.Equals(x.Ref, y.Ref, StringComparison.Ordinal);

    private bool IsOutOfSync(string name, string spec, PackageLock lockFile, InstalledRecords installed)
        => IsOutOfSync(spec, lockFile.Packages.GetValueOrDefault(name), InstalledHere(name, FolderOf(name), installed));

    /// <summary>
    /// A local package whose folder still has a GitHub package's restore-only files, as on a computer that pulled a
    /// local copy someone else made: the .gitignore would keep new files in it from being committed, so it goes. So
    /// does a placing token a change couldn't delete, which is never committed with a package the project owns.
    /// </summary>
    private void RemoveRestoreMarkers(IReadOnlyList<InstalledPackage> list)
    {
        // Race free because operations are only ever queued from the main thread, which runs this too: none can start
        // between the look at IsBusy and the files below.
        if (IsBusy || _unrecovered != null) return; // folders are changing, or may be put back; the read after looks again
        foreach (InstalledPackage package in list)
        {
            if (package is not { Source: PackageSource.Local, Folder: { } folder }) continue;
            try
            {
                DropPlacingToken(folder);
                if (package.Origin == null) continue;
                string ignore = Path.Combine(folder, ".gitignore");
                bool removed = false;
                if (File.Exists(ignore) && File.ReadAllText(ignore) == GitHubIgnoreText)
                {
                    File.SetAttributes(ignore, FileAttributes.Normal);
                    File.Delete(ignore);
                    removed = true;
                }
                string marker = Path.Combine(folder, InstalledRecords.MarkerName);
                if (File.Exists(marker))
                {
                    File.SetAttributes(marker, FileAttributes.Normal);
                    File.Delete(marker);
                }
                if (removed) Runtime.Debug.Log($"[Packages] {package.Name} is a local copy now, so the .gitignore it had as an installed package was removed.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Runtime.Debug.LogWarning($"[Packages] Could not tidy the installed package's files out of local copy {package.Name}: {ex.Message}");
            }
        }
    }

    private InstalledPackage ReadRemote(string name, string spec, ProjectManifest manifest, PackageLock lockFile, InstalledRecords installed)
    {
        // A name from the file decides a folder path, so one that is not a package name is shown, never followed.
        if (!PackageDescriptor.IsValidName(name, out string nameError))
        {
            return new InstalledPackage
            {
                Name = name,
                Source = PackageSource.GitHub,
                Spec = spec,
                DisplayName = name,
                Problem = $"Packages/manifest.json lists '{name}', which is not a valid package name ({nameError}), so it isn't installed. Remove it, or fix the name in the file.",
                Unusable = true,
            };
        }

        string folder = FolderOf(name, inAssets: manifest.InAssets.Contains(name));
        lockFile.Packages.TryGetValue(name, out PackageLockEntry? entry);
        bool parsed = GitHubLocator.TryParse(spec, out GitHubLocator locator, out string specError);
        bool missing = !Directory.Exists(folder);
        PackageDescriptor? descriptor = missing ? null : PackageDescriptor.TryRead(folder, out _);

        // What is on this computer, which after a pull may be another commit than the one the lock file now pins.
        InstalledRecords.Entry? here = missing ? null : InstalledHere(name, folder, installed);
        bool outOfSync = !missing && IsOutOfSync(spec, entry, here);
        string? problem = !parsed ? $"Packages/manifest.json lists it as '{spec}', which isn't a repository address: {specError}"
            : missing ? "Not on disk yet. Restore downloads it at the locked commit."
            : outOfSync && !SameSpec(here!.Spec, spec) ? $"Packages/manifest.json now asks for {spec}, but this computer has {here.Spec}, probably from a pull. Restore installs what the project asks for."
            : outOfSync ? $"Packages/packages-lock.json now pins commit {Short(entry?.Commit)}, but this computer has {Short(here!.Commit)}, probably from a pull. Restore installs the pinned commit."
            : null;

        return new InstalledPackage
        {
            Name = name,
            Source = PackageSource.GitHub,
            Spec = spec,
            GitHub = parsed ? locator : null,
            DisplayName = descriptor?.Title ?? (parsed ? locator.Repository : name),
            Version = descriptor?.Version is { Length: > 0 } v ? v : entry?.Version ?? (parsed ? locator.Ref ?? "" : ""),
            Description = descriptor?.Description ?? "",
            Author = descriptor?.Author is { Length: > 0 } a ? a : parsed ? locator.Owner : "",
            License = descriptor?.License ?? "",
            DocumentationUrl = descriptor?.DocumentationUrl ?? "",
            Commit = outOfSync ? here!.Commit : entry?.Commit,
            LockedCommit = entry?.Commit,
            Folder = folder,
            AssetFolder = $"{InstallFolderName}/{name}",
            InAssets = IsInAssets(folder),
            Editable = manifest.Editable.TryGetValue(name, out bool e) && e,
            IsMissing = missing,
            OutOfSync = outOfSync,
            // Changes are told against what this computer installed, not against a commit it does not have.
            InstalledHash = here?.ContentHash ?? entry?.ContentHash,
            Dependencies = descriptor?.Dependencies ?? new SortedDictionary<string, string>(),
            NuGetDependencies = descriptor?.NuGetDependencies ?? new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            IntroducedNuGet = entry?.IntroducedNuGet ?? [],
            Problem = problem,
            // Not on disk yet, or of another commit, is a step to take rather than something broken.
            ProblemLevel = missing || outOfSync ? ProblemLevel.Warning : ProblemLevel.Error,
        };
    }

    private static string Short(string? commit) => commit is { Length: > 7 } ? commit[..7] : commit ?? "?";

    private InstalledPackage ReadLocal(string name, string folder, ProjectManifest manifest, PackageLock lockFile, InstalledRecords installed)
    {
        PackageDescriptor? descriptor = PackageDescriptor.TryRead(folder, out string? readError);
        lockFile.Packages.TryGetValue(name, out PackageLockEntry? entry);

        string? problem = readError;
        ProblemLevel level = ProblemLevel.Error;
        if (descriptor != null && !string.IsNullOrEmpty(descriptor.Name) && !descriptor.Name.Equals(name, StringComparison.Ordinal))
            (problem, level) = ($"package.json names it '{descriptor.Name}', but its folder is '{name}'. The folder name is used.", ProblemLevel.Warning);

        InstalledRecords.Entry? here = OrphanMarker(folder, entry);
        bool orphaned = here != null;
        if (orphaned)
            problem = $"It was installed from {here!.Spec}, but Packages/manifest.json no longer lists it, so it was probably removed elsewhere. Only this computer has it: remove it, or add it back to keep it.";

        return new InstalledPackage
        {
            Name = name,
            Source = PackageSource.Local,
            DisplayName = descriptor?.Title ?? name,
            Version = descriptor?.Version ?? "",
            Description = descriptor?.Description ?? "",
            Author = descriptor?.Author ?? "",
            License = descriptor?.License ?? "",
            DocumentationUrl = descriptor?.DocumentationUrl ?? "",
            Folder = folder,
            AssetFolder = $"{InstallFolderName}/{name}",
            InAssets = IsInAssets(folder),
            // The project's own is editable unless locked; an orphan is still the repository's, locked as it was installed.
            Editable = manifest.Editable.TryGetValue(name, out bool e) ? e : !orphaned,
            Origin = entry?.Origin,
            OriginCommit = entry?.OriginCommit,
            Orphaned = orphaned,
            Spec = here?.Spec ?? "",
            InstalledHash = orphaned ? here!.ContentHash : entry?.ContentHash,
            Dependencies = descriptor?.Dependencies ?? new SortedDictionary<string, string>(),
            NuGetDependencies = descriptor?.NuGetDependencies ?? new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            IntroducedNuGet = entry?.IntroducedNuGet ?? [],
            Problem = problem,
            ProblemLevel = orphaned ? ProblemLevel.Warning : level,
        };
    }

    /// <summary>
    /// The install marker of a package folder the manifest doesn't list, when that makes it an orphan: installed here
    /// from a repository, then removed elsewhere and pulled. Its folder isn't committed, so it's a package only this
    /// computer has. Only the folder's own marker says so (the record in Library goes by name, and a new package of the
    /// same name is not that one), and only with no origin in the lock: a local copy pulled from a teammate keeps the
    /// marker it was made from until it's cleared, but the lock names where it came from.
    /// </summary>
    internal static InstalledRecords.Entry? OrphanMarker(string folder, PackageLockEntry? entry)
        => entry?.Origin == null ? InstalledRecords.ReadMarker(folder) : null;

    // Changes whenever a file the package list is read from changes, or a package folder comes or goes.
    private string DiskStamp()
    {
        static string Time(string path) => File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks.ToString() : "-";
        static string Listed(string root) => Directory.Exists(root)
            ? string.Join('|', Directory.EnumerateDirectories(root).Select(d => Path.GetFileName(d) + (File.Exists(Path.Combine(d, PackageDescriptor.FileName)) ? Time(Path.Combine(d, PackageDescriptor.FileName)) : "")).Order(StringComparer.Ordinal))
            : "-";
        string folders = Listed(InstallRoot) + ";" + Listed(AssetsInstallRoot);
        // Whichever Directory.Packages.props MSBuild imports, so one appearing above the project, or turning central
        // package management on there, is read again.
        string above = NuGetPropsFile.ImportedCentralFile(Project.RootPath) is { } central ? central + Time(central) : "-";
        return $"{Time(ManifestPath)};{Time(LockPath)};{Time(PropsPath)};{Time(CentralPropsPath)};{above};{folders}";
    }

    /// <summary>The packages that list <paramref name="name"/> as a dependency.</summary>
    public IReadOnlyList<InstalledPackage> DependentsOf(string name)
        => [.. _packages.Where(p => p.Dependencies.ContainsKey(name) || p.NuGetDependencies.ContainsKey(name))];

    // ================================================================
    //  Write guard
    // ================================================================

    string? AssetWriteGuard.IProvider.GetReason(string relativePath, bool includeDescendants)
    {
        GuardState guard = _guard;
        bool isInstallRoot = relativePath.Length == 0 || relativePath.Equals(InstallFolderName, StringComparison.OrdinalIgnoreCase);
        string? name = PackageNameOf(relativePath, out bool isPackageRoot);

        if (guard.ProtectAll)
        {
            if (name == null && !(includeDescendants && isInstallRoot)) return null;
            return Block switch
            {
                PackageBlock.Paused => "Package changes are paused, so the packages' files are protected until they resume. Window > Package Manager says why.",
                PackageBlock.Unfinished => "A package change didn't finish, so the packages' files are protected until it's rolled back. See Window > Package Manager.",
                _ => "The Package Manager couldn't read the project's packages, so their files are protected until that is fixed. See Window > Package Manager.",
            };
        }

        if (includeDescendants && isInstallRoot)
            return guard.HasPackages || guard.Locked.Count > 0 ? "This folder holds packages. Remove them in the Package Manager instead." : null;

        if (name == null) return null;
        if (guard.Locked.Contains(name))
            return Find(name) is { Orphaned: true } orphan
                ? $"{orphan.Title} was removed from the project elsewhere, so its files stay as installed. Remove it, or add it back, in the Package Manager."
                : $"{TitleOf(name)} is locked, so its files can't be changed. Unlock it to edit them.";

        // Deleting or renaming a GitHub package's folder would leave the manifest pointing at nothing.
        if (includeDescendants && isPackageRoot && guard.Managed.Contains(name))
            return $"{TitleOf(name)} is installed from a repository. Remove it in the Package Manager rather than deleting or renaming its folder.";
        return null;
    }

    // A package as the rest of the editor names it.
    private string TitleOf(string name) => Find(name)?.Title ?? name;

    // ================================================================
    //  Operations
    // ================================================================

    private delegate Task Work(PackageOperation operation, CancellationToken cancel);

    private static readonly Func<string, (string Importer, int Version)> DefaultImporters = _ => ("DefaultImporter", 1);

    /// <param name="resumes">Whether the work takes the packages back from another editor, so it may be queued without them.</param>
    private PackageOperation Enqueue(string title, string? packageName, Work work, bool touchesAssets = true, IReadOnlyCollection<string>? covers = null, bool resumes = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Nothing is changed without the project's packages to itself; Try Again takes them once they are free.
        if (_ownership == null && !resumes) return Refuse(title, packageName, _unrecovered ?? OwnedElsewhere);

        // Read on the caller's thread, the main thread in the editor, which is the one allowed to read editor state.
        Func<string, (string Importer, int Version)> importers = touchesAssets ? _host.ImporterLookup() : DefaultImporters;

        var operation = new PackageOperation(title, packageName, covers);
        bool building;
        lock (_operations)
        {
            // Under the lock HoldForBuild takes, so no change is queued while a build reads the project.
            building = _builds > 0 || _otherBuild;
            if (!building)
            {
                _operations.Add(operation);
                int finished = _operations.Count(o => o.IsDone);
                for (int i = 0; i < _operations.Count && finished > KeptOperations; i++)
                {
                    if (!_operations[i].IsDone) continue;
                    _operations.RemoveAt(i--);
                    finished--;
                }
            }
        }
        if (building) return Refuse(title, packageName, BuildRunning);

        operation.Report("Waiting for the previous operation…");

        // Each operation waits for the one queued before it, so they run in the order they were asked for.
        lock (_queueLock)
        {
            Task previous = _tail;
            operation.Completion = _tail = Task.Run(() => RunAsync(previous, operation, work, importers, touchesAssets));
        }
        return operation;
    }

    private async Task RunAsync(Task previous, PackageOperation operation, Work work, Func<string, (string Importer, int Version)> importers, bool touchesAssets)
    {
        // Cancelled while waiting: it says so at once, and still finishes in turn, so the queue keeps its order.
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

        // A background look for edits reads package files, and a file being read can't be moved: it stops first.
        Task? scan;
        lock (_refreshLock)
        {
            scan = _refreshing;
            _scanStop?.Cancel();
        }
        if (scan != null)
        {
            try { await scan.ConfigureAwait(false); }
            catch (Exception) { } // cancelled, or failed; either way it is done with the files
        }

        _importers = importers;
        _touchesAssets = touchesAssets;
        _beganChange = false;
        _changes.Clear();
        try
        {
            operation.SetState(PackageOperationState.Running);
            operation.Report("Starting…");
            await work(operation, operation.Token).ConfigureAwait(false);
            operation.SetState(PackageOperationState.Succeeded);
        }
        // Closing the project calls off what runs, which may notice before the operation's own token says so.
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested || _disposed)
        {
            operation.SetState(PackageOperationState.Cancelled, "Cancelled.");
        }
        catch (Exception ex)
        {
            if (!IsExpected(ex)) Runtime.Debug.LogException($"[Packages] {operation.Title} failed unexpectedly", ex);
            operation.SetState(PackageOperationState.Failed, Describe(ex));
        }
        finally
        {
            // A roll back that could not put everything back leaves its journal, as does a start that could not tidy
            // its own away: until that is finished, nothing trusts the package files, and every package folder is protected.
            if (_beganChange && PackageTransaction.HasUnfinished(TransactionPath))
                _unrecovered ??= $"'{operation.Title}' failed, and some of what it changed could not be put back. Close anything that has a package's files open, then press Try Again.";

            try
            {
                try { Reload(); }
                catch (Exception ex) { Runtime.Debug.LogWarning($"[Packages] Reading packages after '{operation.Title}' failed: {ex.Message}"); }

                // A roll back moves folders back as they were, but a copy across drives loses the read only marks.
                if ((_changes.Any(c => c.RolledBack) || _relock) && _unrecovered == null)
                {
                    try { ApplyLocks(); }
                    catch (Exception ex) { Runtime.Debug.LogWarning($"[Packages] Setting read-only marks after '{operation.Title}' failed: {ex.Message}"); }
                }
            }
            finally
            {
                _relock = false;
                _changes.Clear();
                // What a roll back of an interrupted change held, let go whatever happened above: a hold left would
                // keep the asset database from the package folders for the rest of the session.
                _held?.Dispose();
                _held = null;
            }

            // A stepwise operation called off part way has still put some packages in place, and they need importing.
            if (touchesAssets && (operation.State != PackageOperationState.Cancelled || operation.ChangedAnything))
                RefreshAssets(operation);
            Report(operation);
        }
    }

    private void RefreshAssets(PackageOperation operation)
    {
        if (_disposed) return;
        try { _host.RefreshAssets(_closing.Token); }
        catch (Exception ex) { Runtime.Debug.LogWarning($"[Packages] Asset refresh after '{operation.Title}' failed: {ex.Message}"); }
    }

    private void Report(PackageOperation operation)
    {
        try { _host.OperationFinished(operation); }
        catch (Exception ex) { Runtime.Debug.LogWarning($"[Packages] Reporting '{operation.Title}' failed: {ex.Message}"); }
    }

    /// <summary>Failures that have a message for the user as they are, rather than a bug to log.</summary>
    private static bool IsExpected(Exception ex)
        => ex is PackageException or IOException or UnauthorizedAccessException or HttpRequestException or JsonException
            or InvalidDataException or TaskCanceledException or ArgumentException { Source: "System.Text.Json" };

    /// <summary>What to tell the user about <paramref name="ex"/>.</summary>
    internal static string Describe(Exception ex) => ex switch
    {
        PackageException or InvalidDataException => ex.Message,
        // A folder that couldn't be moved, with what has it open.
        IOException or UnauthorizedAccessException when PackageFiles.HeldReason(ex) is { } held => held,
        IOException or UnauthorizedAccessException => $"{ex.Message} A file may be open in another program.",
        HttpRequestException or TaskCanceledException => $"Could not reach the server: {ex.Message}",
        JsonException => $"A file could not be read: {ex.Message}",
        // A JSON file with a key twice, as a bad merge leaves, is the user's to fix rather than a bug.
        ArgumentException when ex.Source == "System.Text.Json" => $"A file could not be read: {ex.Message}",
        // A bug rather than something the user did: the Console has the details.
        _ => $"Something went wrong ({ex.GetType().Name}: {ex.Message}). The Console has the details.",
    };

    /// <summary>Adds a finished operation to the list, for something that was decided without queueing work.</summary>
    private PackageOperation Record(string title, string? warning = null, string? error = null, string? packageName = null)
    {
        var operation = new PackageOperation(title, packageName);
        if (warning != null) operation.Warn(warning);
        operation.SetState(error != null ? PackageOperationState.Failed : PackageOperationState.Succeeded, error);
        lock (_operations) _operations.Add(operation);
        Report(operation);
        return operation;
    }

    private PackageOperation Failed(string title, string? packageName, string error) => Record(title, error: error, packageName: packageName);

    // Turned away once queued, as Refuse turns one away before: "not now" (a build began, the packages are still
    // another editor's), told as such so long as the operation hadn't changed anything yet.
    private NotNowException NotNow(PackageOperation op, string reason)
    {
        if (!_beganChange) op.Refused = true;
        return new NotNowException(reason);
    }

    // Turned away before it began, as packages can't be changed just now (a build, another editor): told, but not kept
    // with the package as a failure of its own, since nothing about the package went wrong.
    private PackageOperation Refuse(string title, string? packageName, string reason)
    {
        var operation = new PackageOperation(title, packageName) { Refused = true };
        operation.SetState(PackageOperationState.Failed, reason);
        Report(operation);
        return operation;
    }

    /// <summary>
    /// The package called <paramref name="name"/> as it is now. An operation reads its package again when it starts
    /// rather than trusting what was there when it was queued, since one queued before it may have changed it.
    /// </summary>
    /// <remarks>
    /// By the exact name, which each operation takes from the package it found when queued: a package spelled alike in
    /// another case is never taken for it.
    /// </remarks>
    private InstalledPackage Current(string name, Func<InstalledPackage, bool> fits, string otherwise)
        => _packages.FirstOrDefault(p => p.Name.Equals(name, StringComparison.Ordinal)) is { } package && fits(package)
            ? package : throw new PackageException(otherwise);

    // ---- Shared steps ----

    private (ProjectManifest Manifest, PackageLock Lock) ReadState()
    {
        try
        {
            return (ProjectManifest.Load(ManifestPath), PackageLock.Load(LockPath));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new PackageException($"The package files could not be read, so nothing was changed: {ex.Message}");
        }
    }

    /// <summary>
    /// Starts changing the project: past this point the operation runs to the end, and everything it changes through
    /// the transaction is put back if it fails. The manifest, lock file, Directory.Build.props and the Packages folder's
    /// .meta are put aside straight away.
    /// </summary>
    private PackageTransaction BeginChange(PackageOperation op)
    {
        // Unshared for as long as the change runs: a build reading the project, here or in another process, holds it
        // shared, so neither starts while the other runs.
        FileStream changing = LockBuilds(FileShare.None, tries: 5) ?? throw NotNow(op, BuildRunning);
        PackageTransaction transaction;
        try
        {
            op.BeginCommit();
            transaction = PackageTransaction.Begin(TransactionPath, ProjectFiles(Project), op.Warn, scope: Project.RootPath);
        }
        catch
        {
            changing.Dispose();
            throw;
        }
        _beganChange = true;
        _changes.Add(transaction);

        // The asset database leaves the package folders be while this change moves folders there, and takes them in as soon
        // as the change stands or is rolled back: each step of a stepwise operation is imported as it lands, and
        // nothing waits on the downloads of the steps after it.
        IDisposable? hold = _touchesAssets ? AssetWriteGuard.HoldFileChanges() : null;
        transaction.Ended = () =>
        {
            changing.Dispose();
            hold?.Dispose();
            if (hold != null && op.Stepwise) RefreshAssets(op);
        };
        return transaction;
    }

    /// <summary>Makes a change stand, and notes anything left over that did not tidy away.</summary>
    private static void Finish(PackageTransaction transaction, PackageOperation op)
    {
        foreach (string problem in transaction.Commit()) op.Warn(problem);
    }

    /// <summary>
    /// Writes the manifest and lock file, dropping lock entries for packages that are neither listed nor on disk, and
    /// this computer's install records, after <paramref name="record"/> adds to them. A record goes with its folder, and
    /// when the package became a local copy.
    /// </summary>
    private void WriteState(ProjectManifest manifest, PackageLock lockFile, Action<InstalledRecords>? record = null)
    {
        foreach (string name in lockFile.Packages.Keys.ToList())
            if (!manifest.Dependencies.ContainsKey(name) && !PackageFolderExists(name))
                lockFile.Packages.Remove(name);

        manifest.Save(ManifestPath);
        lockFile.Save(LockPath);

        InstalledRecords installed = InstalledRecords.Load(InstalledPath);
        record?.Invoke(installed);
        foreach (string name in installed.Packages.Keys.ToList())
            if (!PackageFolderExists(name) || lockFile.Packages.TryGetValue(name, out PackageLockEntry? entry) && entry.Origin != null)
                installed.Packages.Remove(name);
        installed.Save(InstalledPath);
    }

    /// <summary>
    /// The folder of the package called <paramref name="name"/>, once the name is checked to be one a package may have,
    /// so a name read from a file or a download can never point outside the package folders. A package not on disk
    /// goes in the project's Packages folder, or in Assets/Packages when <paramref name="inAssets"/>.
    /// </summary>
    private string PackageFolder(string name, bool inAssets = false)
    {
        if (!PackageDescriptor.IsValidName(name, out string error))
            throw new PackageException($"'{name}' is not a valid package name, so nothing was installed under it: {error}");
        return FolderOf(name, inAssets);
    }

    // Where the package called name is: in Assets/Packages when it's there, else the project's Packages folder, where
    // one not on disk goes unless it is to be kept in Assets.
    private string FolderOf(string name, bool inAssets = false)
    {
        string kept = Path.Combine(AssetsInstallRoot, name);
        string outside = Path.Combine(InstallRoot, name);
        return Directory.Exists(kept) ? kept : Directory.Exists(outside) ? outside : inAssets ? kept : outside;
    }

    // Whether a package folder is in Assets/Packages rather than the project's Packages folder.
    private bool IsInAssets(string folder)
        => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder))) is { } parent
            && parent.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(AssetsInstallRoot)), StringComparison.OrdinalIgnoreCase);

    // The package folders on disk, by name, sorted: in the project's Packages folder and in Assets/Packages, the one in
    // Assets for a name in both, as the asset database takes it.
    private List<(string Name, string Folder)> PackageFolderList()
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string root in new[] { AssetsInstallRoot, InstallRoot })
        {
            if (!Directory.Exists(root)) continue;
            foreach (string folder in Directory.EnumerateDirectories(root))
            {
                string name = Path.GetFileName(folder);
                if (!name.StartsWith('.')) found.TryAdd(name, folder);
            }
        }
        return [.. found.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase).Select(f => (f.Key, f.Value))];
    }

    // A package's folder as the project names it: Packages/<name>, or Assets/Packages/<name> when it's kept in Assets.
    private string ShownFolder(string name) => ProjectRelative(FolderOf(name));

    private bool PackageFolderExists(string name)
        => name.Length > 0 && name.IndexOfAny(['/', '\\', ':']) < 0 && name != "." && name != ".."
            && (Directory.Exists(Path.Combine(InstallRoot, name)) || Directory.Exists(Path.Combine(AssetsInstallRoot, name)));

    /// <summary>Refuses any folder that is not directly inside the project's Packages folder or Assets/Packages, before it is replaced or removed.</summary>
    private void EnsurePackageFolder(string folder)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        string? parent = Path.GetDirectoryName(full);
        if (!string.Equals(parent, Path.TrimEndingDirectorySeparator(Path.GetFullPath(InstallRoot)), StringComparison.OrdinalIgnoreCase)
            && !string.Equals(parent, Path.TrimEndingDirectorySeparator(Path.GetFullPath(AssetsInstallRoot)), StringComparison.OrdinalIgnoreCase))
            throw new PackageException($"'{folder}' is not a package folder in Packages or Assets/{InstallFolderName}, so it was left alone.");
    }

    /// <summary>Puts a staged package folder at its place in the package folders through the transaction.</summary>
    /// <param name="isNew">
    /// Whether nothing should be at <paramref name="target"/>: one that appeared while the files were prepared (a pull,
    /// a copy by hand) is the user's, so the change stops rather than putting it aside to be deleted.
    /// </param>
    /// <param name="keepIf">Where to keep the folder that was there, decided once it is put aside (see <see cref="PackageTransaction.ReplaceFolder"/>).</param>
    private void PlaceFolder(PackageTransaction transaction, string staged, string target, string? keepOldAs = null, bool isNew = false, Func<string, string?>? keepIf = null)
    {
        if (isNew && Directory.Exists(target)) throw AppearedMeanwhile(Path.GetFileName(target));
        EnsurePackageFolder(target);
        transaction.Snapshot(MetaFile.GetMetaPath(target));
        // A new folder's move fails, rather than put anything aside, if one appeared after the look above.
        try { transaction.ReplaceFolder(staged, target, keepOldAs, keepIf, isNew); }
        catch (IOException) when (isNew && Directory.Exists(target)) { throw AppearedMeanwhile(Path.GetFileName(target)); }
    }

    /// <summary>Takes a package folder and its .meta out of Assets through the transaction.</summary>
    private void TakeFolder(PackageTransaction transaction, string folder, string? keepAs = null, Func<string, string?>? keepIf = null)
    {
        EnsurePackageFolder(folder);
        transaction.RemoveFolder(folder, keepAs, keepIf);
        string meta = MetaFile.GetMetaPath(folder);
        transaction.Snapshot(meta);
        if (File.Exists(meta)) File.Delete(meta);
    }

    /// <summary>
    /// Whether a package folder's files differ from what its lock entry recorded at install, or null when there is no
    /// record to tell by.
    /// </summary>
    private static bool? HasLocalChanges(string folder, PackageLockEntry? entry, CancellationToken cancel)
        => HasLocalChanges(folder, entry?.ContentHash, cancel);

    private static bool? HasLocalChanges(string folder, string? recorded, CancellationToken cancel)
        => recorded != null && Directory.Exists(folder) ? PackageFiles.ContentHash(folder, cancel) != recorded : null;

    /// <summary>A new folder under <see cref="BackupRoot"/> to keep a package's old files in.</summary>
    private string NewBackupFolder(string name)
    {
        string stem = Path.Combine(BackupRoot, $"{PackageDescriptor.ToValidName(name)}-{DateTime.Now:yyyyMMdd-HHmmss}");
        string path = stem;
        for (int i = 2; Directory.Exists(path); i++) path = $"{stem}-{i}";
        return path;
    }

    private string ProjectRelative(string path) => Path.GetRelativePath(Project.RootPath, path).Replace('\\', '/');

    private string NewWorkFolder(string kind)
    {
        string path = Path.Combine(WorkPath, kind, Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(path);
        return path;
    }

    private string? RecoverInterruptedChange() => RecoverInterruptedChange(Project);

    // Rolls back a change the editor did not live to finish. Returns what to tell the user, or null.
    private static string? RecoverInterruptedChange(Project project)
    {
        // What was kept rather than put back is told whether or not the rest then goes back: a folder moved to the
        // backups is the user's to find.
        var left = new List<string>();
        try
        {
            string journal = Path.Combine(project.LibraryPath, "PackageManager", "Transaction");
            if (!PackageTransaction.RecoverIfInterrupted(journal, scope: project.RootPath, left.Add, ChangeablePaths(project), PackageFolders(project))) return null;
            Runtime.Debug.LogWarning("[Packages] A package change that did not finish was rolled back.");
            return string.Join(" ", ["A package change that did not finish was rolled back. Run it again if you still want it.", .. left]);
        }
        catch (Exception ex)
        {
            Runtime.Debug.LogError($"[Packages] An unfinished package change could not be rolled back: {ex.Message}");
            return string.Join(" ", [$"A package change did not finish last time, and could not be rolled back: {ex.Message} Close anything that has a package's files open, then press Try Again.", .. left]);
        }
    }

    // What a package change touches, so a journal naming anything else is not followed: what is under the project's
    // Packages folder or Assets/Packages (the package folders, their .meta files, and files in them such as a
    // package.json), the project's package files, and the Package Manager's own folder in Library.
    private static Func<string, bool> ChangeablePaths(Project project)
    {
        string own = Path.Combine(project.LibraryPath, "PackageManager");
        var files = new HashSet<string>(ProjectFiles(project).Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
        return path => files.Contains(Path.GetFullPath(path)) || PackageTransaction.IsInside(path, own)
            || PackageTransaction.IsInside(path, project.PackagesPath) || PackageTransaction.IsInside(path, project.AssetPackagesPath);
    }

    // The folders a change places, moves or takes away: package folders, right inside the project's Packages folder or
    // Assets/Packages.
    private static Func<string, bool> PackageFolders(Project project)
    {
        string outside = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.PackagesPath));
        string inAssets = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.AssetPackagesPath));
        return path => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))) is { } parent
            && (parent.Equals(outside, StringComparison.OrdinalIgnoreCase) || parent.Equals(inAssets, StringComparison.OrdinalIgnoreCase));
    }

    // The files every change snapshots, as they are or as absent: one list, so what a change snapshots and what its
    // journal may name never drift apart.
    private static string[] ProjectFiles(Project project) =>
    [
        Path.Combine(project.PackagesPath, "manifest.json"),
        Path.Combine(project.PackagesPath, "packages-lock.json"),
        Path.Combine(project.RootPath, "Directory.Build.props"),
        Path.Combine(project.RootPath, NuGetPropsFile.CentralFileName),
        Path.Combine(project.LibraryPath, "PackageManager", "installed.json"),
        MetaFile.GetMetaPath(project.AssetPackagesPath),
    ];

    // A token a change couldn't delete once it committed: bookkeeping, never committed with a package the project
    // owns, nor carried along by an export.
    private static void DropPlacingToken(string folder)
    {
        string token = Path.Combine(folder, PackageTransaction.PlacingTokenName);
        if (!File.Exists(token)) return;
        File.SetAttributes(token, FileAttributes.Normal);
        File.Delete(token);
    }

    // Leftovers of downloads and staging the editor did not live to tidy.
    private void CleanWorkFolder()
    {
        if (!Directory.Exists(WorkPath)) return;
        try { PackageFiles.DeleteDirectory(WorkPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Runtime.Debug.LogWarning($"[Packages] Could not clear '{WorkPath}': {ex.Message}");
        }
    }

    // The changes the running operation made, so a roll back among them is followed by putting the locks right.
    private readonly List<PackageTransaction> _changes = [];

    /// <summary>
    /// Marks a locked package's files read only. Only GitHub packages, whose files the package manager owns, are also
    /// made writable here: a local package's read-only marks may be someone else's, such as a version control
    /// checkout's, and are only cleared when the package is unlocked.
    /// </summary>
    private void ApplyLocks(IReadOnlySet<string>? only = null)
    {
        foreach (InstalledPackage package in _packages)
        {
            if (!package.IsSourcePackage || package.IsMissing || package.Folder == null) continue;
            if (only != null && !only.Contains(package.Name)) continue;
            // A package whose lock just changed on disk was locked by this editor or is to be: its marks are ours.
            if (only == null && !package.IsLocked && package.Source != PackageSource.GitHub) continue;
            try { PackageFiles.SetReadOnly(package.Folder, package.IsLocked); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Runtime.Debug.LogWarning($"[Packages] Could not set the lock on {package.Name}'s files: {ex.Message}");
            }
        }
    }

    // A pull or a checkout writes files back writable; locking them again on open keeps the read only marks true.
    private void ApplyLocksInBackground(IReadOnlySet<string>? only = null)
    {
        lock (_queueLock)
        {
            Task previous = _tail;
            _tail = Task.Run(async () =>
            {
                try { await previous.ConfigureAwait(false); }
                catch (Exception) { }
                if (!_disposed && _unrecovered == null) ApplyLocks(only); // nothing is touched while a roll back is pending
            });
        }
    }

    // A folder that wasn't there when the package was prepared is the user's (a pull, a copy by hand): never put aside.
    private static PackageException AppearedMeanwhile(string name)
        => new($"A folder named '{name}' appeared among the packages meanwhile, so nothing was changed. Rename or remove it, then try again.");

    private static void TryDelete(string folder)
    {
        try { PackageFiles.DeleteDirectory(folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the next start's clean up; nothing refers to it.
        }
    }

    private void ForgetStatus(string name) => _status.TryRemove(name, out _);
}
