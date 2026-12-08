// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Editor.Core;
using Prowl.Editor.Projects;
using Prowl.OrigamiUI;
using Prowl.Rosetta;
using Prowl.Runtime;

namespace Prowl.Editor.Packages;

/// <summary>Connects the package manager to the running editor: the asset database, toasts and the console.</summary>
public sealed class EditorPackageHost : IPackageHost
{
    public static readonly EditorPackageHost Instance = new();

    private EditorPackageHost() { }

    /// <summary>
    /// Starts the package manager for the project just opened. Missing packages are restored in the background from
    /// the first frame, once the asset database has read the project, so its first scan never meets a folder mid-move.
    /// </summary>
    public static PackageManager AttachTo(Project project)
    {
        PackageManager manager = PackageManager.Attach(project, Instance);
        s_restorePending = true;
        s_openRestore = null;
        s_openRestoreSettled = false;
        // Counted from nothing, so packages left out of line on opening (ones the automatic restore leaves) are told.
        s_outOfLine = 0;
        s_outOfLineUntold = 0;
        s_lastBlock = PackageBlock.None;
        s_nextCheck = DateTime.UtcNow;
        s_nextModifiedLook = DateTime.UtcNow;
        s_askedAbout.Clear();
        s_chainRestores.Clear();
        lock (s_failuresTold) s_failuresTold.Clear();
        s_compileKey = CompileKey(manager.Layout.ManifestPath);
        return manager;
    }

    private static readonly HashSet<string> s_chainRestores = new(StringComparer.OrdinalIgnoreCase);

    private static string s_compileKey = "";

    // What the compile reads outside Assets: which packages are editor only, the installed packages (whose weavers and targets
    // count), and the project's FodyWeavers.xml.
    internal static string CompileKey(string manifestPath)
    {
        try
        {
            string packages = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
            string fody = Path.Combine(Path.GetDirectoryName(packages)!, Ember.Weavers.Fody.FodyWeaver.ConfigFile);
            string lockFile = Path.Combine(packages, "packages-lock.json");
            string key = $"{(File.Exists(fody) ? File.ReadAllText(fody) : "")}|{(File.Exists(lockFile) ? File.ReadAllText(lockFile) : "")}";
            // A manifest that can't be read has a key of its own, so fixing it compiles again even with the same editor only list.
            string editorOnly;
            try { editorOnly = File.Exists(manifestPath) ? string.Join(',', ProjectManifest.Load(manifestPath).EditorOnly.Order(StringComparer.OrdinalIgnoreCase)) : ""; }
            catch (JsonException) { editorOnly = "unreadable"; }
            return $"{editorOnly}|{key}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return s_compileKey; }
    }

    private static DateTime s_nextCheck;
    private static int s_outOfLine, s_outOfLineUntold;
    private static bool s_restorePending;
    private static DateTime s_nextModifiedLook;
    private static PackageOperation? s_openRestore;
    private static bool s_openRestoreSettled = true;

    /// <summary>
    /// True from opening a project until its restore on open has finished, or turned out not to be needed. The compile
    /// that follows a restore is asked for as a startup compile, so it can be waited on too.
    /// </summary>
    public static bool AwaitingOpenRestore => !s_openRestoreSettled;

    private static readonly HashSet<string> s_askedAbout = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many packages no longer match the project's package files with nothing dealing with them, for the status bar.</summary>
    public static int NeedingAttention => PackageManager.Instance == null ? 0 : s_outOfLine;

    /// <summary>Why package changes are stopped, for the status bar, so it shows with the Package Manager closed.</summary>
    public static PackageBlock Blocked => PackageManager.Instance?.Block ?? PackageBlock.None;

    // The last one told, so a paused or unreadable package list is told once as it begins.
    private static PackageBlock s_lastBlock;

    /// <summary>The status bar's words for <paramref name="block"/>.</summary>
    public static string BlockLabel(PackageBlock block) => block switch
    {
        PackageBlock.Busy => Loc.Get("pkg.status_building"),
        _ => Loc.Get("pkg.status_unreadable"),
    };

    /// <summary>The first of those packages, to show when the status bar's count is clicked.</summary>
    public static string? FirstNeedingAttention
        => PackageManager.Instance is { } manager
            ? manager.Packages.FirstOrDefault(p => p.State is FolderState.NeedsRestore or FolderState.Unlisted && manager.OperationFor(p.Name) == null)?.Name
            : null;

    /// <summary>
    /// Called every frame: once a second, picks up package files changed outside the editor (a pull, a checkout), so
    /// the write guard and the Package Manager follow them even while its window is closed, and says when that leaves
    /// packages to restore or remove.
    /// </summary>
    public static void Tick()
    {
        if (s_openRestore is { Completion.IsCompleted: true } restore && PackageManager.Instance is { } attached)
        {
            s_openRestore = null;
            s_openRestoreSettled = true;
            s_compileKey = CompileKey(attached.Layout.ManifestPath);
            OpenRestoreFinished(restore, EditorApplication.Instance?.SceneLoadPending == true);
        }

        if (DateTime.UtcNow < s_nextCheck || PackageManager.Instance is not { } manager) return;
        s_nextCheck = DateTime.UtcNow.AddSeconds(1);
        try { manager.ReloadIfChanged(); }
        catch (Exception ex)
        {
            Runtime.Debug.LogWarning($"[Packages] Reading the package files failed: {ex.Message}");
            if (s_openRestore == null) s_openRestoreSettled = true;
            return;
        }

        string compileKey = CompileKey(manager.Layout.ManifestPath);
        if (compileKey != s_compileKey)
        {
            s_compileKey = compileKey;
            Projects.Scripting.ScriptAssemblyManager.RequestRecompile();
        }

        PackageBlock block = manager.Block;
        if (block != s_lastBlock && block == PackageBlock.Unreadable)
        {
            Runtime.Debug.LogWarning($"[Packages] {manager.LoadError}");
            Toasts.Show(BlockLabel(block), manager.LoadError ?? "", ToastType.Warning, 8f);
        }

        // Restored once, from the first frame: the setting decides whether that downloads anything.
        if (block != PackageBlock.Unreadable && s_restorePending)
        {
            s_restorePending = false;
            s_openRestore = manager.RestoreOnOpen();
        }
        // An unreadable package list is restored once it is fixed, which nothing opening should wait for.
        if (s_openRestore == null)
            s_openRestoreSettled = true;
        s_lastBlock = block;

        // Edits made outside the editor are looked for every few seconds; each package is asked about once a session.
        if (DateTime.UtcNow >= s_nextModifiedLook && !manager.IsBusy)
        {
            s_nextModifiedLook = DateTime.UtcNow.AddSeconds(5);
            _ = manager.RefreshModifiedAsync();
            foreach (InstalledPackage p in manager.Packages)
                if (p.State == FolderState.Modified && !p.Editable && s_askedAbout.Add(p.Name)) ReviewChanges(manager, p.Name, automatic: true);
        }

        // A broken dependency chain is put back without asking, once each time it breaks.
        s_chainRestores.RemoveWhere(n => manager.Find(n) is not { State: FolderState.Missing });
        if (PackageManager.RestoreMode == RestoreOnOpenMode.Automatic && block == PackageBlock.None && !manager.IsBusy)
        {
            string[] broken = [.. manager.Packages.Where(p => p.State == FolderState.Missing && p.AddedFor.Count > 0 && !s_chainRestores.Contains(p.Name)).Select(p => p.Name)];
            // Not while a command line build holds the packages: refused, it would never be tried again.
            if (broken.Length > 0 && PackageOperationLock.IsHeld(manager.Layout.OperationLockPath)) broken = [];
            foreach (string name in broken) s_chainRestores.Add(name);
            if (broken.Length > 0) manager.RestoreMissing(automatic: true, names: broken);
        }

        // A package left out of line by a change that failed was told with that failure.
        lock (s_failuresTold)
            s_failuresTold.RemoveWhere(n => manager.Find(n) is not { } p || !OutOfLine(manager, p));
        int outOfLine = manager.Packages.Count(p => OutOfLine(manager, p));
        IReadOnlyList<PackageOperation> operations = manager.Operations;
        int untold = manager.Packages.Count(p => OutOfLine(manager, p) && !FailureTold(p) && !AwaitingReport(operations, p.Name));
        if (untold > s_outOfLineUntold)
            Toasts.Show(Loc.Get("pkg.out_of_line_title"), Loc.GetPlural("pkg.out_of_line_body", outOfLine), ToastType.Info, 8f);
        s_outOfLine = outOfLine;
        s_outOfLineUntold = untold;
    }

    // Compiles what the restore brought back: as a startup compile only while opening still waits on it, otherwise as any
    // change is, so a restore ending during play follows the Play Mode preference. Only a refused one changed nothing.
    internal static void OpenRestoreFinished(PackageOperation restore, bool startupPending)
    {
        if (restore.Refused) return;
        Projects.Scripting.ScriptAssemblyManager.RequestRecompile(isStartup: startupPending);
    }

    // A package whose files no longer match what the project lists, as after pulling someone else's change, and that no
    // change is already dealing with.
    private static bool OutOfLine(PackageManager manager, InstalledPackage p)
        => p.State is FolderState.NeedsRestore or FolderState.Unlisted && manager.OperationFor(p.Name) == null;

    // Packages whose failure was shown in a toast, kept while they stay out of line.
    private static readonly HashSet<string> s_failuresTold = new(StringComparer.OrdinalIgnoreCase);

    private static bool FailureTold(InstalledPackage p)
    {
        lock (s_failuresTold) return s_failuresTold.Contains(p.Name);
    }

    // Operations handed to OperationFinished. One done but not yet handed over may still tell its own failure.
    private static readonly ConditionalWeakTable<PackageOperation, object> s_reported = [];

    internal static bool AwaitingReport(IEnumerable<PackageOperation> operations, string name)
        => operations.Any(o => o.IsDone && o.IsFor(name) && !s_reported.TryGetValue(o, out _));

    /// <summary>
    /// For a command line build: restores missing packages and waits for them, so a fresh clone builds with the
    /// packages its lock file names. Returns false when the package files cannot be read or a package could not be
    /// restored, so a build never goes ahead without its packages.
    /// </summary>
    public static bool RestoreForBuild(Project project)
    {
        PackageManager manager = PackageManager.Attach(project, Instance);
        if (manager.LoadError != null)
        {
            Runtime.Debug.LogError($"[Packages] {manager.LoadError}");
            return false;
        }

        // A manifest entry that cannot be used, or names a source that is switched off, cannot be restored.
        if (manager.Packages.FirstOrDefault(p => p.State == FolderState.Invalid && !p.LockOnly) is { } invalid)
        {
            Runtime.Debug.LogError($"[Packages] {invalid.Title}: {invalid.Problem}");
            return false;
        }

        if (manager.Packages.Any(p => p.State is FolderState.Missing or FolderState.NeedsRestore))
        {
            // Not automatic, so a dependency the lock no longer has is removed rather than left to ship; still, a build
            // nobody watches never opens a sign-in.
            PackageOperation restore;
            using (PackageSources.Unattended()) restore = manager.RestoreMissing();
            restore.Completion.GetAwaiter().GetResult();
            if (restore.State != PackageOperationState.Succeeded)
            {
                Runtime.Debug.LogError($"[Packages] {restore.Title} failed: {restore.Error}");
                return false;
            }
        }

        // One left out of line would build with files other than the lock file pins, as would a locked one edited here.
        manager.Reload();
        manager.RefreshModifiedAsync().GetAwaiter().GetResult();
        List<InstalledPackage> stale = [.. manager.Packages.Where(p => p.State is FolderState.Missing or FolderState.NeedsRestore
            || p.State == FolderState.Modified && !p.Editable)];
        foreach (InstalledPackage package in stale)
            Runtime.Debug.LogError($"[Packages] {package.Title} doesn't match the project's lock file and may hold edits made on this computer, so the build stopped. Restore it in the Package Manager, or discard its changes, then build again.");
        // One the project no longer lists would still ship with the build, while its folder is there.
        List<InstalledPackage> unlisted = [.. manager.Packages.Where(p => p.State == FolderState.Unlisted && Directory.Exists(p.Folder))];
        foreach (InstalledPackage package in unlisted)
            Runtime.Debug.LogError($"[Packages] {package.Title} is no longer in the project's packages, so the build stopped. Remove it in the Package Manager, then build again.");
        return stale.Count == 0 && unlisted.Count == 0;
    }

    /// <summary>
    /// For a command line build: keeps every editor on the project from changing its packages until disposed, so the
    /// build never reads a folder mid-swap. Null, with the reason logged, when one is changing them now.
    /// </summary>
    public static IDisposable? HoldForBuild(Project project)
    {
        try { return PackageOperationLock.AcquireForBuild(new PackageLayout(project.PackagesPath, project.AssetsPath, project.LibraryPath).OperationLockPath); }
        catch (PackageException ex)
        {
            Runtime.Debug.LogError($"[Packages] {ex.Message} The build was not started.");
            return null;
        }
    }

    public void ReconcileAssets(string assetPathPrefix, CancellationToken cancel)
        => Dispatch(() => EditorAssetBackend.Instance?.Reconcile(assetPathPrefix), cancel);

    public bool HasUnsavedEdits(string folder)
        => EditorApplication.Instance != null && GUI.ScriptEditor.ScriptEditorWindow.UnsavedFilesIn(folder).Count > 0;

    // Read on the main thread and handed to the worker as a plain table, since the registries are not thread safe.
    public Func<string, (string Importer, int Version)> ImporterLookup()
    {
        var versions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var table = new Dictionary<string, (string Importer, int Version)>(StringComparer.OrdinalIgnoreCase);
        foreach (string extension in EditorRegistries.RegisteredImporterExtensions.ToList())
        {
            string importer = EditorRegistries.GetImporterTypeName(extension);
            if (!versions.TryGetValue(importer, out int version))
                versions[importer] = version = EditorRegistries.CreateImporterByName(importer)?.Version ?? 1;
            table[extension] = (importer, version);
        }

        return extension =>
        {
            string key = extension.StartsWith('.') ? extension : "." + extension;
            return table.TryGetValue(key, out (string Importer, int Version) hit) ? hit : ("DefaultImporter", 1);
        };
    }

    public void OperationFinished(PackageOperation operation)
    {
        // The console keeps the record; the toast is the at-a-glance answer.
        foreach (string warning in operation.Warnings)
            Runtime.Debug.LogWarning($"[Packages] {operation.Title}: {warning}");
        foreach (string note in operation.Notes)
            Runtime.Debug.Log($"[Packages] {operation.Title}: {note}");

        Action? show = null;
        bool done = false, problem = false;
        switch (operation.State)
        {
            case PackageOperationState.Succeeded:
                Runtime.Debug.Log($"[Packages] {operation.Title}: done.");
                // A warning is worth the amber; what it did on the side is told plainly.
                if (operation.Warnings.Count > 0)
                    show = () => Toasts.Show(operation.Title, operation.Warnings[0], ToastType.Warning, 6f);
                else if (operation.Notes.Count > 0)
                    show = () => Toasts.Show(operation.Title, string.Join("\n", operation.Notes), ToastType.Info, 6f);
                else if (!operation.Quiet)
                {
                    show = () => Toasts.Show(operation.Title, Loc.Get("pkg.op_done"), ToastType.Success, 3f);
                    done = true;
                }
                break;
            case PackageOperationState.Failed when operation.Refused:
                // Not now, rather than failed: a warning, gone once read. One the editor started itself (resuming on
                // its own, beaten to it by another editor) goes to the console only.
                Runtime.Debug.LogWarning($"[Packages] {operation.Title}: {operation.Error}");
                if (!operation.Quiet)
                    show = () => Toasts.Show(Loc.Get("pkg.op_refused_title", new { title = operation.Title }), operation.Error ?? "", ToastType.Warning, 5f);
                problem = true;
                break;
            case PackageOperationState.Failed:
                Runtime.Debug.LogError($"[Packages] {operation.Title} failed: {operation.Error}");
                show = () => Toasts.Error(Loc.Get("pkg.op_failed_title", new { title = operation.Title }), operation.Error ?? "");
                problem = true;
                break;
            case PackageOperationState.Cancelled:
                Runtime.Debug.Log($"[Packages] {operation.Title}: cancelled.");
                break;
        }

        // Counted as told straight away, so the out of line count never sees the failure untold before its toast.
        List<string> failed = [];
        if (problem && show != null)
        {
            failed.AddRange(operation.Covers);
            if (operation.PackageName is { } own) failed.Add(own);
            lock (s_failuresTold) s_failuresTold.UnionWith(failed);
        }
        s_reported.AddOrUpdate(operation, operation);

        // A review says Done only when the edits were acted on, and one the editor started itself leaves its problems to the console.
        Toast(() =>
        {
            ChangedFilesChoice? answer = operation.PackageName is { } name && s_answers.Remove(name, out ChangedFilesChoice choice) ? choice : null;
            if (s_reviews.Remove(operation, out bool automatic))
            {
                if (done && answer is null or ChangedFilesChoice.Later) return;
                if (problem && automatic)
                {
                    lock (s_failuresTold) s_failuresTold.ExceptWith(failed);
                    return;
                }
            }
            show?.Invoke();
        });
    }

    // Reviews started here, and whether the editor started them on its own.
    private static readonly Dictionary<PackageOperation, bool> s_reviews = [];

    // The last answer about a package's changed files, until the operation that asked finishes.
    private static readonly Dictionary<string, ChangedFilesChoice> s_answers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Asks what to do about a package's edits, through the manager, and tells the outcome only when something was done.</summary>
    public static PackageOperation ReviewChanges(PackageManager manager, string name, bool automatic = false)
    {
        s_answers.Remove(name);
        PackageOperation operation = manager.ReviewChanges(name);
        s_reviews[operation] = automatic;
        return operation;
    }

    // Queued without waiting: a toast is never worth holding a worker on the main thread, which may be waiting for it.
    private static void Toast(Action show)
    {
        if (Program.BuildMode || EditorApplication.Instance == null) return;
        GameTask.Post(show);
    }

    public Task<ChangedFilesChoice> AskAboutChangedFilesAsync(string package, IReadOnlyList<string> changedFiles, CancellationToken cancel)
    {
        if (Program.BuildMode || EditorApplication.Instance == null) return Task.FromResult(ChangedFilesChoice.Later);
        var answer = new TaskCompletionSource<ChangedFilesChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
        DialogModal? dialog = null;
        CancellationTokenRegistration called = cancel.Register(() => GameTask.Post(() =>
        {
            if (dialog != null) Modal.Remove(dialog);
            answer.TrySetCanceled(cancel);
        }));
        answer.Task.ContinueWith(_ => called.Dispose(), TaskScheduler.Default);

        GameTask.Post(() =>
        {
            s_answers.Remove(package);
            if (answer.Task.IsCompleted) return;
            dialog = Origami.Dialog(Loc.Get("pkg.changed_title", new { name = package }), paper =>
            {
                GUI.Panels.PackageDialogs.Paragraph(paper, "pkd_changed_body", Loc.Get("pkg.changed_body", new { name = package }), Theming.EditorTheme.Ink500);
                for (int i = 0; i < Math.Min(changedFiles.Count, 8); i++)
                    GUI.Panels.PackageDialogs.Note(paper, $"pkd_changed_file{i}", Theming.EditorIcons.Cube, Theming.EditorTheme.Ink400, changedFiles[i]);
                if (changedFiles.Count > 8)
                    GUI.Panels.PackageDialogs.Hint(paper, "pkd_changed_more", Loc.Get("pkg.changed_more", new { count = changedFiles.Count - 8 }));
            }, 460);

            void Pick(ChangedFilesChoice choice)
            {
                s_answers[package] = choice;
                Modal.Remove(dialog!);
                answer.TrySetResult(choice);
            }
            dialog.Button(Loc.Get("pkg.changed_keep"), () => Pick(ChangedFilesChoice.Keep), OrigamiVariant.Primary);
            dialog.Button(Loc.Get("pkg.changed_local"), () => Pick(ChangedFilesChoice.MakeLocalCopy));
            dialog.Button(Loc.Get("pkg.changed_discard"), () => Pick(ChangedFilesChoice.Discard), OrigamiVariant.Danger);
            dialog.Button(Loc.Get("pkg.changed_later"), () => Pick(ChangedFilesChoice.Later));
            dialog.CloseOnEscape = false;
            dialog.OnDismissed = _ =>
            {
                if (answer.TrySetResult(ChangedFilesChoice.Later)) s_answers[package] = ChangedFilesChoice.Later;
            };
        });
        return answer.Task;
    }

    /// <summary>
    /// Runs <paramref name="action"/> on the main thread, which the asset database belongs to, and waits for it, so the
    /// next operation starts on a refreshed database. Only while the editor runs, though: once it is closing, the main
    /// thread waits for this worker and runs nothing posted, so the wait ends rather than holding both up.
    /// </summary>
    // Waiting stops when the editor closes, or the manager that asked does (cancel), so closing a project never waits
    // on a frame that the close itself is holding up.
    private static void Dispatch(Action action, CancellationToken cancel = default)
    {
        if (Program.BuildMode || EditorApplication.Instance == null || GameTask.IsMainThread)
        {
            action();
            return;
        }
        if (EditorApplication.IsClosing) return;

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GameTask.Post(() =>
        {
            try { action(); }
            catch (Exception ex) { Runtime.Debug.LogException("[Packages] Refreshing the assets failed", ex); }
            finally { done.TrySetResult(); }
        });
        while (!done.Task.Wait(50))
            if (EditorApplication.IsClosing || cancel.IsCancellationRequested) return;
    }
}
