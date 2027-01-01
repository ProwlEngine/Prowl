// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Editor.Core.Tasks;
using Prowl.Editor.Theming;
using Prowl.Rosetta;

namespace Prowl.Editor.Packages;

public enum PackageSource
{
    Remote,
    Local,
}

public enum FolderState
{
    Ok,
    Modified,
    Missing,
    NeedsRestore,
    Unlisted,
    Local,
    Invalid,
}

public enum ProblemLevel
{
    Error,

    Warning,

    Info,
}

public sealed record InstalledPackage
{
    public required string Name { get; init; }
    public required PackageSource Source { get; init; }
    public FolderState State { get; init; } = FolderState.Ok;

    public string SourceScheme { get; init; } = "";

    public string DisplayName { get; init; } = "";
    public string Version { get; init; } = "";
    public string Description { get; init; } = "";
    public string Author { get; init; } = "";
    public string License { get; init; } = "";
    public string DocumentationUrl { get; init; } = "";

    public string Spec { get; init; } = "";

    public string? Pin { get; init; }

    public string? Resolved { get; init; }

    public string? Origin { get; init; }
    public string? OriginResolved { get; init; }

    public string? Folder { get; init; }

    public string? AssetFolder { get; init; }

    public bool Editable { get; init; }

    public bool EditorOnly { get; init; }

    public string? Problem { get; init; }

    public ProblemLevel ProblemLevel { get; init; } = ProblemLevel.Error;

    public string? InstalledHash { get; init; }

    public IReadOnlyDictionary<string, PackageDependency> Dependencies { get; init; } = new Dictionary<string, PackageDependency>();

    public IReadOnlyList<string> AddedFor { get; init; } = [];

    public bool LockOnly { get; init; }

    public string Title => string.IsNullOrWhiteSpace(DisplayName) ? Name : DisplayName;
    public bool IsLocalCopy => Source == PackageSource.Local && Origin != null;
    public bool IsLocked => Source == PackageSource.Remote && !Editable;
}

public sealed class PackageStatus
{
    internal static readonly PackageStatus s_none = new();

    public bool? Modified
    {
        get => (bool?)Volatile.Read(ref _modified);
        internal set => Volatile.Write(ref _modified, value);
    }

    private object? _modified;

    public string? LatestVersion { get; internal set; }

    public bool UpdateAvailable { get; internal set; }

    public IReadOnlyList<string> AvailableVersions { get; internal set; } = [];

    public string? UpdateCheckError { get; internal set; }

    // Boxed (as _modified is): background checks write them while the UI reads, and a reference is read whole, a DateTime? may not be.
    private object? _lastChecked;
    private object? _retryAfter;

    public DateTime? LastChecked
    {
        get => (DateTime?)Volatile.Read(ref _lastChecked);
        internal set => Volatile.Write(ref _lastChecked, value);
    }

    public DateTimeOffset? RetryAfter
    {
        get => (DateTimeOffset?)Volatile.Read(ref _retryAfter);
        internal set => Volatile.Write(ref _retryAfter, value);
    }

    // What Modified was worked out from, so an unchanged folder isn't hashed again.
    internal string? _hashedFingerprint;
    internal string? _hashedAgainst;

    internal int _generation;
}

public enum PackageOperationState { Queued, Running, Succeeded, Failed, Cancelled }

public enum OperationOrigin
{
    User,
    OnOpen,
    ChainRestore,
    ChangeReview,
}

public sealed class PackageOperation : IBackgroundTask, ITaskCancellation
{
    private readonly CancellationTokenSource _cancel = new();
    private readonly List<string> _warnings = [];
    private readonly List<string> _notes = [];
    private volatile string _status = "";
    private volatile PackageOperationState _state = PackageOperationState.Queued;
    private float _progress = -1f;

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

    /// <summary>Never opens a sign-in, leaves packages with unsaved edits alone, and keeps installed what it leaves unneeded.</summary>
    public bool Unattended => IsUnattended(Origin);

    // A review the editor started is still answered by the user, who may need to sign in to act on the answer.
    internal static bool IsUnattended(OperationOrigin origin) => origin is OperationOrigin.OnOpen or OperationOrigin.ChainRestore;

    public bool ProblemsToConsole => Origin == OperationOrigin.ChangeReview;

    public string? PackageName { get; }

    public IReadOnlyCollection<string> Covers
    {
        get => _covers;
        internal set => _covers = value;
    }

    private volatile IReadOnlyCollection<string> _covers;

    public bool IsFor(string name)
        => string.Equals(PackageName, name, StringComparison.OrdinalIgnoreCase) || Covers.Any(c => c.Equals(name, StringComparison.OrdinalIgnoreCase));

    public string? InstalledName { get => _installedName; internal set => _installedName = value; }
    private volatile string? _installedName;

    public DateTime Started { get; }

    public PackageOperationState State => _state;

    public string Status => _status;

    /// <summary>0 to 1, or below 0 when unknown.</summary>
    public float Progress => Volatile.Read(ref _progress);

    public string? Error { get; private set; }

    public IReadOnlyList<string> Warnings { get { lock (_warnings) return [.. _warnings]; } }

    public IReadOnlyList<string> Notes { get { lock (_notes) return [.. _notes]; } }

    /// <summary>Changes one package at a time, so a cancel stops after the current one and keeps the ones done.</summary>
    public bool Stepwise { get; internal set; }

    public bool Quiet { get; internal set; }

    public bool IsDone => _state is PackageOperationState.Succeeded or PackageOperationState.Failed or PackageOperationState.Cancelled;

    public bool IsRunning => _state == PackageOperationState.Running;

    public bool CanCancel => !IsDone && (!_committing || Stepwise);

    // A restore of several packages stops between them, so what it has done by then stays done.
    public string CancelTooltip
        => !CanCancel ? Loc.Get("pkg.cancel_too_late") : Stepwise ? Loc.Get("pkg.cancel_stepwise_tooltip") : Loc.Get("pkg.cancel_tooltip");

    string IBackgroundTask.Icon => EditorIcons.Cubes;

    ITaskCancellation? IBackgroundTask.Cancellation => this;

    public Task Completion { get; internal set; } = Task.CompletedTask;

    internal CancellationToken Token => _cancel.Token;

    private volatile bool _committing;
    private int _commitDepth;
    private IDisposable? _hold;

    // The lock builds and compiles share, which a commit waits to have to itself.
    internal string? HoldPath { get; init; }
    private bool _cancelAfterStep;
    private readonly object _commitGate = new();

    public void Cancel()
    {
        lock (_commitGate)
        {
            if (IsDone) return;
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

    // From here on the operation runs to the end. The outermost call waits for builds and compiles, and only it can be refused by a cancel.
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

public enum PackageBlock
{
    None,

    Unreadable,
}

public interface IPackageHost
{
    void ReconcileAssets(string assetPathPrefix, CancellationToken cancel);

    /// <summary>Asked on the thread that queues an automatic restore.</summary>
    bool HasUnsavedEdits(string folder) => false;

    void OperationFinished(PackageOperation operation);

    /// <summary>Asked on the main thread, so it may read editor state; the lookup it returns runs on a worker thread, so it must not.</summary>
    Func<string, (string Importer, int Version)?> ImporterLookup();

    Task<ChangedFilesChoice> AskAboutChangedFilesAsync(string package, IReadOnlyList<string> changedFiles, CancellationToken cancel)
        => Task.FromResult(ChangedFilesChoice.Later);
}

public enum ChangedFilesChoice { Keep, Discard, MakeLocalCopy, Later }
