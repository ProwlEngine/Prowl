// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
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
        AssetWriteGuard.Refused -= ShowRefused;
        AssetWriteGuard.Refused += ShowRefused;
        PackageManager manager = PackageManager.Attach(project, Instance, restoreMissing: false);
        s_restorePending = true;
        // Counted from nothing, so packages left out of line on opening (ones the automatic restore leaves) are told.
        s_outOfLine = 0;
        s_lastBlock = PackageBlock.None;
        s_wasPaused = false;
        s_nextCheck = DateTime.UtcNow;
        return manager;
    }

    private static readonly object s_refusedLock = new();
    private static string? s_lastRefused;
    private static DateTime s_lastRefusedAt;

    // Something was refused because it would write into a locked package: told once, not once per file.
    private static void ShowRefused(string reason)
    {
        lock (s_refusedLock)
        {
            if (reason == s_lastRefused && DateTime.UtcNow - s_lastRefusedAt < TimeSpan.FromSeconds(3)) return;
            s_lastRefused = reason;
            s_lastRefusedAt = DateTime.UtcNow;
        }
        Toast(() => Toasts.Show(Loc.Get("project.locked_title"), reason, ToastType.Warning, 5f));
    }

    private static DateTime s_nextCheck;
    private static int s_outOfLine;
    private static bool s_restorePending;
    private static bool s_wasPaused;
    private static DateTime s_nextResumeLook;

    /// <summary>How many packages no longer match the project's package files with nothing dealing with them, for the status bar.</summary>
    public static int NeedingAttention => PackageManager.Instance == null ? 0 : s_outOfLine;

    /// <summary>Why package changes are stopped, for the status bar, so it shows with the Package Manager closed.</summary>
    public static PackageBlock Blocked => PackageManager.Instance?.Block ?? PackageBlock.None;

    // The last one told, so a paused or unreadable package list is told once as it begins.
    private static PackageBlock s_lastBlock;

    /// <summary>The status bar's words for <paramref name="block"/>.</summary>
    public static string BlockLabel(PackageBlock block) => block switch
    {
        PackageBlock.Paused => Loc.Get("pkg.status_paused"),
        PackageBlock.Unfinished => Loc.Get("pkg.status_unfinished"),
        PackageBlock.Building => Loc.Get("pkg.status_building"),
        _ => Loc.Get("pkg.status_unreadable"),
    };

    /// <summary>The first of those packages, to show when the status bar's count is clicked.</summary>
    public static string? FirstNeedingAttention
        => PackageManager.Instance is { } manager
            ? manager.Packages.FirstOrDefault(p => (p.NeedsRestore || p.Orphaned) && manager.OperationFor(p.Name) == null)?.Name
            : null;

    /// <summary>
    /// Called every frame: once a second, picks up package files changed outside the editor (a pull, a checkout), so
    /// the write guard and the Package Manager follow them even while its window is closed, and says when that leaves
    /// packages to restore or remove.
    /// </summary>
    public static void Tick()
    {
        if (DateTime.UtcNow < s_nextCheck || PackageManager.Instance is not { } manager) return;
        s_nextCheck = DateTime.UtcNow.AddSeconds(1);
        try { manager.ReloadIfChanged(); }
        catch (Exception ex)
        {
            Runtime.Debug.LogWarning($"[Packages] Reading the package files failed: {ex.Message}");
            return;
        }

        // An unfinished change is told by the operation that left it; the others begin quietly, as by a merge.
        PackageBlock block = manager.Block;
        if (block != s_lastBlock && block is PackageBlock.Paused or PackageBlock.Unreadable)
        {
            Runtime.Debug.LogWarning($"[Packages] {manager.LoadError}");
            Toasts.Show(BlockLabel(block), manager.LoadError ?? "", ToastType.Warning, 8f);
        }
        // Paused for another editor or a build: taken back on their own once it lets go, looked for every few seconds.
        if (block == PackageBlock.Paused)
        {
            s_wasPaused = true;
            // Not while this editor builds: the build holds them, and would turn each try away.
            if (DateTime.UtcNow >= s_nextResumeLook && !manager.IsRetrying && !manager.IsBuilding)
            {
                s_nextResumeLook = DateTime.UtcNow.AddSeconds(3);
                if (manager.PackagesFree()) manager.RetryRecovery(automatic: true);
            }
        }
        else if (block == PackageBlock.None && s_wasPaused)
        {
            s_wasPaused = false;
            s_restorePending = true; // what the other editor or build left out of line, as on opening
            Toasts.Show(Loc.Get("pkg.resumed_title"), Loc.Get("pkg.resumed_body"), ToastType.Info, 5f);
        }

        // Restored once the packages can be changed: from the first frame, or once a block on opening is gone.
        if (block == PackageBlock.None && s_restorePending)
        {
            s_restorePending = false;
            manager.RestoreOnOpen();
        }
        s_lastBlock = block;

        int outOfLine = OutOfLine(manager);
        if (outOfLine > s_outOfLine)
            Toasts.Show(Loc.Get("pkg.out_of_line_title"), Loc.GetPlural("pkg.out_of_line_body", outOfLine), ToastType.Info, 8f);
        s_outOfLine = outOfLine;
    }

    // Packages whose files no longer match what the project lists, as after pulling someone else's change, and that no
    // change is already dealing with.
    private static int OutOfLine(PackageManager manager)
        => manager.Packages.Count(p => (p.NeedsRestore || p.Orphaned) && manager.OperationFor(p.Name) == null);

    /// <summary>
    /// For a command line build: restores missing packages and waits for them, so a fresh clone builds with the
    /// packages its lock file names. Returns false when the package files cannot be read or a package could not be
    /// restored, so a build never goes ahead without its packages.
    /// </summary>
    public static bool RestoreForBuild(Project project)
    {
        PackageManager manager = PackageManager.Attach(project, Instance, restoreMissing: false);

        // Another editor has the project open and owns its packages: reading them is fine, changing them isn't. The
        // build holds them while it reads (PackageManager.HoldForBuild), so that editor's changes wait for it.
        if (manager.Block == PackageBlock.Paused)
        {
            if (manager.Packages.FirstOrDefault(p => p.Source == PackageSource.GitHub && p.Unusable) is { } broken)
            {
                Runtime.Debug.LogError($"[Packages] {broken.Problem}");
                return false;
            }
            if (!manager.HasUnfinishedChange && !manager.Packages.Any(p => p.NeedsRestore)) return true;
            Runtime.Debug.LogError("[Packages] An editor has this project open, and its packages need restoring or are being changed, so a command line build can't go ahead. Let the editor finish, or close it, then build again.");
            return false;
        }
        if (manager.Block == PackageBlock.Unfinished)
        {
            Runtime.Debug.LogError($"[Packages] A package change did not finish and couldn't be rolled back, so the build stopped. Close whatever holds the package files and build again, or open the project in the editor and use Try Again in the Package Manager. ({manager.LoadError})");
            return false;
        }
        if (manager.LoadError != null)
        {
            Runtime.Debug.LogError($"[Packages] {manager.LoadError}");
            return false;
        }
        // A manifest entry that names no valid package can't be restored, and the build would go ahead without it.
        if (manager.Packages.FirstOrDefault(p => p.Source == PackageSource.GitHub && p.Unusable) is { } invalid)
        {
            Runtime.Debug.LogError($"[Packages] {invalid.Problem}");
            return false;
        }
        // A change that did not finish leaves the package files half one thing and half another.
        if (manager.HasUnfinishedChange)
        {
            Runtime.Debug.LogError("[Packages] A package change did not finish and isn't rolled back yet, so the build stopped. Open the project in the editor and press Try Again in the Package Manager.");
            return false;
        }
        if (!manager.Packages.Any(p => p.NeedsRestore)) return true;

        // As when the project opens: a package that may hold edits made on this computer is not replaced by a build.
        PackageOperation restore = manager.RestoreMissing(automatic: true);
        restore.Completion.GetAwaiter().GetResult();
        if (restore.State != PackageOperationState.Succeeded)
        {
            Runtime.Debug.LogError($"[Packages] {restore.Title} failed: {restore.Error}");
            return false;
        }

        // One left out of line would build with files other than the lock file pins.
        manager.Reload();
        List<InstalledPackage> stale = [.. manager.Packages.Where(p => p.NeedsRestore)];
        foreach (InstalledPackage package in stale)
            Runtime.Debug.LogError($"[Packages] {package.Title} doesn't match the project's lock file and may hold edits made on this computer, so the build stopped. Restore it in the Package Manager, or discard its changes, then build again.");
        return stale.Count == 0;
    }

    public void RefreshAssets(CancellationToken cancel)
        => Dispatch(() => EditorAssetBackend.Instance?.Refresh(), cancel);

    public void PackageFolderMoved(string from, string to)
    {
        if (EditorApplication.Instance == null) return;
        GameTask.Post(() => GUI.ScriptEditor.ScriptEditorWindow.OnFolderMoved(from, to));
    }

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

        switch (operation.State)
        {
            case PackageOperationState.Succeeded:
                Runtime.Debug.Log($"[Packages] {operation.Title}: done.");
                // A warning is worth the amber; what it did on the side is told plainly.
                if (operation.Warnings.Count > 0)
                    Toast(() => Toasts.Show(operation.Title, operation.Warnings[0], ToastType.Warning, 6f));
                else if (operation.Notes.Count > 0)
                    Toast(() => Toasts.Show(operation.Title, string.Join("\n", operation.Notes), ToastType.Info, 6f));
                else if (!operation.Quiet)
                    Toast(() => Toasts.Show(operation.Title, Loc.Get("pkg.op_done"), ToastType.Success, 3f));
                break;
            case PackageOperationState.Failed when operation.Refused:
                // Not now, rather than failed: a warning, gone once read. One the editor started itself (resuming on
                // its own, beaten to it by another editor) goes to the console only.
                Runtime.Debug.LogWarning($"[Packages] {operation.Title}: {operation.Error}");
                if (!operation.Quiet)
                    Toast(() => Toasts.Show(Loc.Get("pkg.op_refused_title", new { title = operation.Title }), operation.Error ?? "", ToastType.Warning, 5f));
                break;
            case PackageOperationState.Failed:
                Runtime.Debug.LogError($"[Packages] {operation.Title} failed: {operation.Error}");
                Toast(() => Toasts.Error(Loc.Get("pkg.op_failed_title", new { title = operation.Title }), operation.Error ?? ""));
                break;
            case PackageOperationState.Cancelled:
                Runtime.Debug.Log($"[Packages] {operation.Title}: cancelled.");
                break;
        }
    }

    // Queued without waiting: a toast is never worth holding a worker on the main thread, which may be waiting for it.
    private static void Toast(Action show)
    {
        if (Program.BuildMode || EditorApplication.Instance == null) return;
        GameTask.Post(show);
    }

    public Task<bool> ConfirmDependenciesAsync(string package, IReadOnlyList<string> dependencies, CancellationToken cancel)
    {
        if (Program.BuildMode || EditorApplication.Instance == null) return Task.FromResult(true);
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        DialogModal? dialog = null;
        // An install called off while it asks takes its question away too.
        CancellationTokenRegistration called = cancel.Register(() => GameTask.Post(() =>
        {
            if (dialog != null) Modal.Remove(dialog);
            answer.TrySetCanceled(cancel);
        }));
        answer.Task.ContinueWith(_ => called.Dispose(), TaskScheduler.Default);
        GameTask.Post(() =>
        {
            if (answer.Task.IsCompleted) return;
            dialog = GUI.Panels.PackageDialogs.Confirm(
            Loc.Get("pkg.deps_confirm_title", new { name = package }),
            Loc.Get("pkg.deps_confirm_body", new { name = package }),
            dependencies, Loc.Get("pkg.deps_confirm"), danger: false,
            () => answer.TrySetResult(true), onCancel: () => answer.TrySetResult(false),
            // It comes up while the install runs, so a stray Enter must not answer it.
            cancelLabel: Loc.Get("pkg.deps_decline"), clickOnly: true, listNotes: true);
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
