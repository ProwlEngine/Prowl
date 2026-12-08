// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Prowl.Editor.Packages;

/// <summary>Whether a package folder is the project's own or comes from a source.</summary>
public enum PackageSource
{
    /// <summary>Installed from a source (git, GitHub, NuGet...) and restored from the lock file.</summary>
    Remote,
    /// <summary>A package folder that belongs to the project: created here, added from disk, or a local copy.</summary>
    Local,
}

/// <summary>Where a package folder stands against the manifest and the lock file.</summary>
public enum FolderState
{
    /// <summary>The marker and hash match the lock.</summary>
    Ok,
    /// <summary>The marker matches, but the files changed.</summary>
    Modified,
    /// <summary>Listed in the manifest, folder absent.</summary>
    Missing,
    /// <summary>The marker is missing or differs from the lock, as after a pull.</summary>
    NeedsRestore,
    /// <summary>Has a marker, but the manifest no longer lists it.</summary>
    Unlisted,
    /// <summary>Has a package.json, no marker and no manifest entry.</summary>
    Local,
    /// <summary>The manifest entry or the folder cannot be used; see Problem.</summary>
    Invalid,
}

/// <summary>How much a package's problem matters.</summary>
public enum ProblemLevel
{
    /// <summary>It can't be used as it is.</summary>
    Error,

    /// <summary>It works, but something is off and worth fixing.</summary>
    Warning,

    /// <summary>Just worth knowing.</summary>
    Info,
}

/// <summary>An installed package as the package manager last read it from disk. Immutable; a reload makes new ones.</summary>
public sealed record InstalledPackage
{
    /// <summary>The package name (its folder name).</summary>
    public required string Name { get; init; }
    public required PackageSource Source { get; init; }
    public FolderState State { get; init; } = FolderState.Ok;

    /// <summary>The source's scheme: "git", "github", "nuget", "hg"... Empty for a local package.</summary>
    public string SourceScheme { get; init; } = "";

    public string DisplayName { get; init; } = "";
    public string Version { get; init; } = "";
    public string Description { get; init; } = "";
    public string Author { get; init; } = "";
    public string License { get; init; } = "";
    public string DocumentationUrl { get; init; } = "";

    /// <summary>The manifest's source, such as "git:https://host/repo.git".</summary>
    public string Spec { get; init; } = "";

    /// <summary>The pin the manifest asks for: a tag, branch, revision or exact version.</summary>
    public string? Pin { get; init; }

    /// <summary>The exact id installed (a commit, revision or version); opaque to the core.</summary>
    public string? Resolved { get; init; }

    /// <summary>For a local copy, the source it was copied from and the exact id.</summary>
    public string? Origin { get; init; }
    public string? OriginResolved { get; init; }

    /// <summary>Absolute path of the package folder.</summary>
    public string? Folder { get; init; }

    /// <summary>The folder's asset path, Packages:/&lt;name&gt;, as the Project panel shows it.</summary>
    public string? AssetFolder { get; init; }

    /// <summary>Whether the package's files may be changed.</summary>
    public bool Editable { get; init; }

    /// <summary>Whether only editor scripts reference the package.</summary>
    public bool EditorOnly { get; init; }

    /// <summary>Something wrong with the package worth showing, or null.</summary>
    public string? Problem { get; init; }

    /// <summary>How much <see cref="Problem"/> matters, which decides how it looks.</summary>
    public ProblemLevel ProblemLevel { get; init; } = ProblemLevel.Error;

    /// <summary>Hash of the files when installed or copied, to tell local changes.</summary>
    public string? InstalledHash { get; init; }

    /// <summary>What the package asks for: name to source.</summary>
    public IReadOnlyDictionary<string, PackageDependency> Dependencies { get; init; } = new Dictionary<string, PackageDependency>();

    /// <summary>For a package installed as someone's dependency, the packages that need it.</summary>
    public IReadOnlyList<string> AddedFor { get; init; } = [];

    /// <summary>Only the lock file still names it: neither the manifest nor any package needs it.</summary>
    public bool LockOnly { get; init; }

    public string Title => string.IsNullOrWhiteSpace(DisplayName) ? Name : DisplayName;
    public bool IsLocalCopy => Source == PackageSource.Local && Origin != null;
    public bool IsLocked => Source == PackageSource.Remote && !Editable;
}

/// <summary>What the package manager has found out about a package since it was read: changes and updates.</summary>
public sealed class PackageStatus
{
    /// <summary>What is known of a package nothing has been found out about yet. Never written to.</summary>
    internal static readonly PackageStatus s_none = new();

    /// <summary>Whether the files differ from what was installed; null when not known or not applicable.</summary>
    public bool? Modified
    {
        get => (bool?)Volatile.Read(ref _modified);
        internal set => Volatile.Write(ref _modified, value);
    }

    private object? _modified; // boxed, as LastChecked is

    /// <summary>The newest version or tag available, when the update check found one.</summary>
    public string? LatestVersion { get; internal set; }

    /// <summary>A newer version, or a newer commit on the followed branch, is available.</summary>
    public bool UpdateAvailable { get; internal set; }

    /// <summary>Versions (NuGet) or tags (GitHub) to offer, newest first.</summary>
    public IReadOnlyList<string> AvailableVersions { get; internal set; } = [];

    /// <summary>Why the last update check failed, or null.</summary>
    public string? UpdateCheckError { get; internal set; }

    // Boxed, as background checks write them while the UI reads them: a reference is read whole, a DateTime? may not be.
    private object? _lastChecked;
    private object? _retryAfter;

    public DateTime? LastChecked
    {
        get => (DateTime?)Volatile.Read(ref _lastChecked);
        internal set => Volatile.Write(ref _lastChecked, value);
    }

    /// <summary>When GitHub's rate limit stopped the last check, the time it lifts; checking again before then fails the same way.</summary>
    public DateTimeOffset? RetryAfter
    {
        get => (DateTimeOffset?)Volatile.Read(ref _retryAfter);
        internal set => Volatile.Write(ref _retryAfter, value);
    }

    // What Modified was worked out from: the files as QuickFingerprint saw them, and the install hash compared against.
    internal string? _hashedFingerprint;
    internal string? _hashedAgainst;

    // Bumped each time an operation writes the package's files.
    internal int _generation;
}

public enum PackageOperationState { Queued, Running, Succeeded, Failed, Cancelled }

/// <summary>Who asked for an operation, which decides how it runs and how it is told.</summary>
public enum OperationOrigin
{
    /// <summary>The user, in the editor or on the command line.</summary>
    User,
    /// <summary>The restore a project starts on opening.</summary>
    OnOpen,
    /// <summary>A restore of a broken dependency chain, started on its own.</summary>
    ChainRestore,
    /// <summary>A look at a locked package edited outside the editor, started on its own.</summary>
    ChangeReview,
}

/// <summary>
/// One change the package manager is making or has made, shown as it runs. Operations run one at a time in the
/// background, in the order they were asked for.
/// </summary>
public sealed class PackageOperation
{
    private readonly CancellationTokenSource _cancel = new();
    private readonly List<string> _warnings = [];
    private readonly List<string> _notes = [];
    private volatile string _status = "";
    private volatile PackageOperationState _state = PackageOperationState.Queued;
    private float _progress = -1f;

    /// <summary>Whether the user has put its failure, warnings or notes away, so the editor stops showing them.</summary>
    public bool Dismissed { get; set; }

    internal PackageOperation(string title, string? packageName, IReadOnlyCollection<string>? covers = null, OperationOrigin origin = OperationOrigin.User)
    {
        Title = title;
        PackageName = packageName;
        _covers = covers ?? [];
        Origin = origin;
        Started = DateTime.Now;
    }

    public string Title { get; }

    public OperationOrigin Origin { get; }

    /// <summary>
    /// A restore nobody asked for just now: it never opens a sign-in, leaves alone packages with unsaved edits, and keeps
    /// installed the packages it leaves nothing needing.
    /// </summary>
    public bool Unattended => IsUnattended(Origin);

    // A review the editor started is still answered by the user, who may need to sign in to act on the answer.
    internal static bool IsUnattended(OperationOrigin origin) => origin is OperationOrigin.OnOpen or OperationOrigin.ChainRestore;

    /// <summary>Whether its problems go to the console only, as a look the editor took on its own.</summary>
    public bool ProblemsToConsole => Origin == OperationOrigin.ChangeReview;

    /// <summary>The package this is about, when there is one.</summary>
    public string? PackageName { get; }

    /// <summary>Other packages it changes, such as each package a restore brings back, so their rows show it as well.</summary>
    public IReadOnlyCollection<string> Covers
    {
        get => _covers;
        // Narrowed by the operation once it knows, as a restore that leaves some packages alone; swapped whole.
        internal set => _covers = value;
    }

    private volatile IReadOnlyCollection<string> _covers;

    /// <summary>Whether it is about <paramref name="name"/>.</summary>
    public bool IsFor(string name)
        => string.Equals(PackageName, name, StringComparison.OrdinalIgnoreCase) || Covers.Any(c => c.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The package an add or create installed, once it has: what to select afterwards.</summary>
    public string? InstalledName { get => _installedName; internal set => _installedName = value; }
    private volatile string? _installedName;

    public DateTime Started { get; }

    public PackageOperationState State => _state;

    /// <summary>What it is doing right now.</summary>
    public string Status => _status;

    /// <summary>0 to 1, or below 0 when there is no telling how far along it is.</summary>
    public float Progress => Volatile.Read(ref _progress);

    /// <summary>Why it failed, when it did.</summary>
    public string? Error { get; private set; }

    /// <summary>Things that went less than perfectly but did not stop it.</summary>
    public IReadOnlyList<string> Warnings { get { lock (_warnings) return [.. _warnings]; } }

    /// <summary>What it did besides the obvious, worth telling but nothing wrong: a backup kept, a dependency removed with it.</summary>
    public IReadOnlyList<string> Notes { get { lock (_notes) return [.. _notes]; } }

    /// <summary>
    /// Whether it changes the project one package at a time, so a cancel stops after the current one and keeps the
    /// ones done, rather than leaving the project as it was.
    /// </summary>
    public bool Stepwise { get; internal set; }

    /// <summary>Whether its success goes without saying, as a switch the user just watched flip or a review that changed nothing.</summary>
    public bool Quiet { get; internal set; }

    public bool IsDone => _state is PackageOperationState.Succeeded or PackageOperationState.Failed or PackageOperationState.Cancelled;

    /// <summary>
    /// Whether cancelling still does anything: before it has started changing the project, or for a <see cref="Stepwise"/>
    /// operation at any time, when it stops once the step it is on is done.
    /// </summary>
    public bool CanCancel => !IsDone && (!_committing || Stepwise);

    public Task Completion { get; internal set; } = Task.CompletedTask;

    internal CancellationToken Token => _cancel.Token;

    private volatile bool _committing;
    private int _commitDepth;
    private IDisposable? _hold;

    /// <summary>The lock file builds and compiles share, which a commit waits to have to itself; none in tests of the operation alone.</summary>
    internal string? HoldPath { get; init; }
    private bool _cancelAfterStep;
    private readonly object _commitGate = new();

    public void Cancel()
    {
        // Under the same lock as BeginCommit, so a cancel never lands after the change has started.
        lock (_commitGate)
        {
            if (IsDone) return;
            // Halfway through a step, a stepwise operation finishes it and then stops; any other is past stopping.
            if (_committing)
            {
                if (Stepwise) _cancelAfterStep = true;
                return;
            }
            _cancel.Cancel();
        }
    }

    internal void Report(string status, float progress = -1f)
    {
        _status = status;
        Volatile.Write(ref _progress, progress);
    }

    internal void Warn(string warning)
    {
        lock (_warnings) _warnings.Add(warning);
    }

    internal void Note(string note)
    {
        lock (_notes) _notes.Add(note);
    }

    /// <summary>
    /// From here on the operation changes the project, so it runs to the end rather than stopping halfway. The outermost
    /// call first waits for builds and compiles to stop reading the packages, and only it can be refused by a cancel.
    /// </summary>
    internal void BeginCommit()
    {
        IDisposable? hold = null;
        if (_commitDepth == 0 && HoldPath != null)
        {
            (string status, float progress) = (_status, Progress);
            hold = PackageOperationLock.Acquire(HoldPath, "A build or script compile", _cancel.Token, () => Report("Waiting for a build or script compile to finish..."));
            Report(status, progress);
        }
        lock (_commitGate)
        {
            if (_commitDepth == 0)
            {
                if (_cancel.IsCancellationRequested) hold?.Dispose();
                _cancel.Token.ThrowIfCancellationRequested();
                _hold = hold;
            }
            _commitDepth++;
            _committing = true;
        }
    }

    /// <summary>A <see cref="Stepwise"/> operation finished one step, so it can be stopped again before the next.</summary>
    internal void EndCommit()
    {
        lock (_commitGate)
        {
            if (--_commitDepth > 0) return;
            _committing = false;
            _hold?.Dispose();
            _hold = null;
            if (_cancelAfterStep) _cancel.Cancel();
        }
    }

    internal void SetState(PackageOperationState state, string? error = null)
    {
        Error = error;
        _state = state;
    }
}

/// <summary>Why the project's packages can't be changed right now.</summary>
public enum PackageBlock
{
    None,

    /// <summary>The manifest or lock file couldn't be read.</summary>
    Unreadable,
}

/// <summary>What the package manager needs from the editor around it, so it can run headless in tests and builds.</summary>
public interface IPackageHost
{
    /// <summary>
    /// Files under <paramref name="assetPathPrefix"/> changed: import them. Waiting on the editor stops when
    /// <paramref name="cancel"/> is cancelled, as when the project closes.
    /// </summary>
    void ReconcileAssets(string assetPathPrefix, CancellationToken cancel);

    /// <summary>
    /// Whether files under <paramref name="folder"/> have edits not saved yet, as in an open script. Asked on the
    /// thread that queues an automatic restore, which leaves such a package as it would one edited on disk.
    /// </summary>
    bool HasUnsavedEdits(string folder) => false;

    /// <summary>An operation finished; tell the user how it went.</summary>
    void OperationFinished(PackageOperation operation);

    /// <summary>
    /// How the asset database imports each file extension: the importer type name and version, for the .meta files of
    /// a package's files. Asked on the thread that queues an operation (the editor's main thread), so it may read editor
    /// state; the lookup returned is then used from a worker thread, so it must not.
    /// </summary>
    Func<string, (string Importer, int Version)> ImporterLookup();

    /// <summary>
    /// A locked package's files differ from the lock: ask what to do with the edits. With no one to ask, the answer is
    /// <see cref="ChangedFilesChoice.Later"/>.
    /// </summary>
    Task<ChangedFilesChoice> AskAboutChangedFilesAsync(string package, IReadOnlyList<string> changedFiles, CancellationToken cancel)
        => Task.FromResult(ChangedFilesChoice.Later);
}

public enum ChangedFilesChoice { Keep, Discard, MakeLocalCopy, Later }
