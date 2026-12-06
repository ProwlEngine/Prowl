// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Prowl.Editor.Packages;

/// <summary>Where a package comes from, which decides what can be done with it.</summary>
public enum PackageSource
{
    /// <summary>A folder of a GitHub repository, pinned to a commit and updated from there.</summary>
    GitHub,
    /// <summary>A package folder that belongs to the project: created here, added from disk, or a local copy.</summary>
    Local,
    /// <summary>A NuGet package, restored by MSBuild from Directory.Build.props.</summary>
    NuGet,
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
    /// <summary>The package name (its folder name), or the NuGet id.</summary>
    public required string Name { get; init; }
    public required PackageSource Source { get; init; }

    public string DisplayName { get; init; } = "";
    public string Version { get; init; } = "";
    public string Description { get; init; } = "";
    public string Author { get; init; } = "";
    public string License { get; init; } = "";
    public string DocumentationUrl { get; init; } = "";

    /// <summary>For a GitHub package, the spec in the manifest.</summary>
    public string Spec { get; init; } = "";
    public GitHubLocator? GitHub { get; init; }

    /// <summary>For a GitHub package, the commit installed.</summary>
    public string? Commit { get; init; }

    /// <summary>For a local copy, the spec of the package it was copied from.</summary>
    public string? Origin { get; init; }
    public string? OriginCommit { get; init; }

    /// <summary>Absolute path of the package folder (source packages).</summary>
    public string? Folder { get; init; }

    /// <summary>The folder's asset path, Packages/&lt;name&gt;, as the Project panel shows it (source packages).</summary>
    public string? AssetFolder { get; init; }

    /// <summary>
    /// Whether the folder is kept in Assets/Packages rather than the project's Packages folder (source packages). Its
    /// asset path, and every reference to its files, are the same either way.
    /// </summary>
    public bool InAssets { get; init; }

    /// <summary>Whether the package's files may be changed. NuGet packages are never edited in place.</summary>
    public bool Editable { get; init; }

    /// <summary>For a NuGet package, whether only editor scripts reference it.</summary>
    public bool EditorOnly { get; init; }

    /// <summary>
    /// For a NuGet package, whether central package management outside the project sets its version (a
    /// Directory.Packages.props above it), which isn't the project's to change: <see cref="Version"/> is read from there.
    /// </summary>
    public bool VersionSetAbove { get; init; }

    /// <summary>Listed in the manifest, but its folder is not there: it needs restoring.</summary>
    public bool IsMissing { get; init; }

    /// <summary>
    /// A GitHub package whose folder holds another commit than the lock file pins, as after pulling someone's update:
    /// <see cref="Commit"/> is the one on disk and <see cref="LockedCommit"/> the one asked for.
    /// </summary>
    public bool OutOfSync { get; init; }

    /// <summary>The commit the lock file pins, for a GitHub package.</summary>
    public string? LockedCommit { get; init; }

    /// <summary>A folder installed here from GitHub that the manifest no longer lists, as after pulling someone's removal.</summary>
    public bool Orphaned { get; init; }

    /// <summary>A GitHub package that Restore would download or replace to match the lock file.</summary>
    public bool NeedsRestore => Source == PackageSource.GitHub && (IsMissing || OutOfSync);

    /// <summary>Something wrong with the package worth showing, or null.</summary>
    public string? Problem { get; init; }

    /// <summary>How much <see cref="Problem"/> matters, which decides how it looks.</summary>
    public ProblemLevel ProblemLevel { get; init; } = ProblemLevel.Error;

    /// <summary>
    /// Listed, but not usable: the manifest names it wrongly, its spec is not a GitHub package, or it could not be read.
    /// Removing it (or fixing the file) is all that can be done.
    /// </summary>
    public bool Unusable { get; init; }

    /// <summary>Hash of the files when installed or copied, to tell local changes.</summary>
    public string? InstalledHash { get; init; }

    public IReadOnlyDictionary<string, string> Dependencies { get; init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> NuGetDependencies { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<string> IntroducedNuGet { get; init; } = [];

    public string Title => string.IsNullOrWhiteSpace(DisplayName) ? Name : DisplayName;
    public bool IsSourcePackage => Source != PackageSource.NuGet;
    public bool IsLocalCopy => Source == PackageSource.Local && Origin != null;
    public bool IsLocked => IsSourcePackage && !Editable;
}

/// <summary>What the package manager has found out about a package since it was read: changes and updates.</summary>
public sealed class PackageStatus
{
    /// <summary>What is known of a package nothing has been found out about yet. Never written to.</summary>
    internal static readonly PackageStatus None = new();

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
    internal string? HashedFingerprint;
    internal string? HashedAgainst;
}

public enum PackageOperationState { Queued, Running, Succeeded, Failed, Cancelled }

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

    internal PackageOperation(string title, string? packageName, IReadOnlyCollection<string>? covers = null)
    {
        Title = title;
        PackageName = packageName;
        _covers = covers ?? [];
        Started = DateTime.Now;
    }

    public string Title { get; }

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

    /// <summary>Whether its success goes without saying, as a switch the user just watched flip: only a problem is told.</summary>
    public bool Quiet { get; internal set; }

    /// <summary>
    /// Turned away before it began, because packages can't be changed just now (a build, another editor): nothing about
    /// the package went wrong, so it isn't kept or shown as a failure of the package.
    /// </summary>
    public bool Refused { get; internal set; }

    public bool IsDone => _state is PackageOperationState.Succeeded or PackageOperationState.Failed or PackageOperationState.Cancelled;

    /// <summary>
    /// Whether cancelling still does anything: before it has started changing the project, or for a <see cref="Stepwise"/>
    /// operation at any time, when it stops once the step it is on is done.
    /// </summary>
    public bool CanCancel => !IsDone && (!_committing || Stepwise);

    public Task Completion { get; internal set; } = Task.CompletedTask;

    internal CancellationToken Token => _cancel.Token;

    private volatile bool _committing;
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

    /// <summary>From here on the operation changes the project, so it runs to the end rather than stopping halfway.</summary>
    internal void BeginCommit()
    {
        lock (_commitGate)
        {
            _cancel.Token.ThrowIfCancellationRequested();
            _committing = true;
            ChangedAnything = true;
        }
    }

    /// <summary>A <see cref="Stepwise"/> operation finished one step, so it can be stopped again before the next.</summary>
    internal void EndCommit()
    {
        lock (_commitGate)
        {
            _committing = false;
            if (_cancelAfterStep) _cancel.Cancel();
        }
    }

    /// <summary>Whether it has changed the project at all, which a cancelled stepwise operation may have.</summary>
    internal bool ChangedAnything { get; private set; }

    internal void MarkChanged() => ChangedAnything = true;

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

    /// <summary>The manifest, lock file or Directory.Build.props couldn't be read.</summary>
    Unreadable,

    /// <summary>A change didn't finish and isn't rolled back yet.</summary>
    Unfinished,

    /// <summary>Another editor, a command line build, or this editor's last change still finishing has the packages.</summary>
    Paused,

    /// <summary>A build is reading the project: changes wait for it to finish.</summary>
    Building,
}

/// <summary>What the package manager needs from the editor around it, so it can run headless in tests and builds.</summary>
public interface IPackageHost
{
    /// <summary>
    /// Files under Assets changed: import them. Waiting on the editor stops when <paramref name="cancel"/> is
    /// cancelled, as when the project closes.
    /// </summary>
    void RefreshAssets(CancellationToken cancel);

    /// <summary>
    /// Whether files under <paramref name="folder"/> have edits not saved yet, as in an open script. Asked on the
    /// thread that queues an automatic restore, which leaves such a package as it would one edited on disk.
    /// </summary>
    bool HasUnsavedEdits(string folder) => false;

    /// <summary>An operation finished; tell the user how it went.</summary>
    void OperationFinished(PackageOperation operation);

    /// <summary>
    /// A package folder moved whole from <paramref name="from"/> to <paramref name="to"/>, into or out of Assets: what has
    /// its files open by path follows. Their asset paths are the same.
    /// </summary>
    void PackageFolderMoved(string from, string to) { }

    /// <summary>
    /// How the asset database imports each file extension: the importer type name and version, for the .meta files of
    /// a package's files. Asked on the thread that queues an operation (the editor's main thread), so it may read editor
    /// state; the lookup returned is then used from a worker thread, so it must not.
    /// </summary>
    Func<string, (string Importer, int Version)> ImporterLookup();

    /// <summary>
    /// Asks whether to install <paramref name="dependencies"/>: packages from other GitHub owners that
    /// <paramref name="package"/> needs. Their code runs in the editor, so the user sees them first. With no one to
    /// ask, the answer is yes.
    /// </summary>
    Task<bool> ConfirmDependenciesAsync(string package, IReadOnlyList<string> dependencies, CancellationToken cancel) => Task.FromResult(true);
}
