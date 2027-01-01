// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Editor.Core;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.Projects;
using Prowl.OrigamiUI;
using Prowl.Rosetta;
using Prowl.Runtime;

namespace Prowl.Editor.Packages;

public sealed class EditorPackageHost : IPackageHost
{
    public static readonly EditorPackageHost Instance = new();

    private EditorPackageHost() { }

    // The restore waits for the first frame, so the asset database's first scan never meets a folder mid-move.
    public static PackageManager AttachTo(Project project)
    {
        BundledPackages.Current?.OfferDefaults(project);
        PackageManager manager = PackageManager.Attach(project, Instance);
        s_restorePending = true;
        s_openRestore = null;
        s_openRestoreSettled = false;
        // Counted from nothing, so packages left out of line on opening are told.
        s_outOfLineUntold = 0;
        s_lastBlock = PackageBlock.None;
        s_nextCheck = DateTime.UtcNow;
        s_check = null;
        s_operationsInCheck = s_operationsChecked = 0;
        s_coreUpdatesOffered = false;
        s_askedAbout.Clear();
        s_chainRestores.Clear();
        lock (s_failuresTold) s_failuresTold.Clear();
        return manager;
    }

    private static bool s_coreUpdatesOffered;

    /// <summary>Offers the core updates found by the Package Manager's checks, once per opened project.</summary>
    internal static void OfferCoreUpdates(PackageManager manager)
    {
        if (s_coreUpdatesOffered || manager.IsBusy || Project.Current is not { } project) return;
        s_coreUpdatesOffered = true;
        var pending = new CoreUpdates(project.LibraryPath);
        IReadOnlyList<CoreUpdate> updates = pending.Pending(manager.Packages);
        if (updates.Count == 0) return;

        DialogModal? dialog = null;
        dialog = Origami.Dialog(Loc.Get("pkg.core_title"), paper =>
        {
            GUI.Panels.PackageDialogs.Paragraph(paper, "pkd_core_body", Loc.Get("pkg.core_body"), Theming.EditorTheme.Ink500);
            for (int i = 0; i < updates.Count; i++)
                GUI.Panels.PackageDialogs.Note(paper, $"pkd_core{i}", Theming.EditorIcons.CircleArrowUp, Theming.EditorTheme.Ink400,
                    $"{manager.Find(updates[i].Name)?.Title ?? updates[i].Name}: {updates[i].From} -> {updates[i].To}");
        }, 460);
        dialog.Button(Loc.Get("pkg.core_update"), () =>
        {
            Modal.Remove(dialog!);
            foreach (CoreUpdate update in updates) manager.Update(update.Name, update.To);
        }, OrigamiVariant.Primary);
        dialog.Button(Loc.Get("pkg.core_notes"), () =>
        {
            foreach (CoreUpdate update in updates)
                Utils.EditorUtils.OpenUrl($"https://github.com/{ProwlSource.Repository}/releases/tag/{Uri.EscapeDataString($"pkg/{update.Name}/{update.To}")}");
        });
        dialog.Button(Loc.Get("pkg.core_skip"), () =>
        {
            Modal.Remove(dialog!);
            foreach (CoreUpdate update in updates) pending.Skip(update);
        });
        dialog.Button(Loc.Get("pkg.core_later"), () => Modal.Remove(dialog!));
    }

    private static readonly HashSet<string> s_chainRestores = new(StringComparer.OrdinalIgnoreCase);

    private static DateTime s_nextCheck;
    private static Task<PackageChanges>? s_check;
    private static int s_operationsInCheck, s_operationsChecked; // how many had been queued, when last none was running
    private static int s_outOfLineUntold;
    private static bool s_restorePending;
    private static PackageOperation? s_openRestore;
    private static bool s_openRestoreSettled = true;

    /// <summary>Until the restore on open has finished or turned out not to be needed.</summary>
    public static bool AwaitingOpenRestore => !s_openRestoreSettled;

    /// <summary>Whether packages have changed, or may still, without the scripts having been asked to recompile if they need to.</summary>
    // Play mode puts the checks off, so there is nothing to wait for until it ends.
    public static bool AwaitingCheck => !Runtime.Application.IsPlaying
        && PackageManager.Instance is { } manager && manager.QueuedOperations != s_operationsChecked;

    /// <summary>The restore on open while it runs.</summary>
    public static PackageOperation? OpenRestore => s_openRestore;

    public static bool WillRestore => s_restorePending && PackageManager.Instance is { RestoresOnOpen: true };

    private static readonly HashSet<string> s_askedAbout = new(StringComparer.OrdinalIgnoreCase);

    private static PackageBlock s_lastBlock;

    /// <summary>Called every frame; once a second picks up package files changed outside the editor, as by a pull.</summary>
    public static void Tick()
    {
        if (s_openRestore is { Completion.IsCompleted: true } && PackageManager.Instance is { } attached)
        {
            s_openRestore = null;
            s_openRestoreSettled = true;
            attached.SettleCompileInputs();
            Projects.Scripting.ScriptAssemblyManager.RequestRecompile(isStartup: EditorApplication.Instance?.SceneLoadPending == true);
        }

        if (PackageManager.Instance is not { } manager)
        {
            EditorNotices.Clear(UnreadableNotice);
            EditorNotices.Clear(RestoreNotice);
            return;
        }

        if (s_openRestoreSettled && Runtime.Application.IsPlaying) return;

        if (DateTime.UtcNow < s_nextCheck) return;
        s_nextCheck = DateTime.UtcNow.AddSeconds(1);
        // Hashing runs off the main thread; its answer is taken up a second later.
        Task<PackageChanges>? done = s_check is { IsCompleted: true } ? s_check : null;
        // With a file in use, the operations stay unchecked until a later check can read it.
        if (done != null && !(done.IsCompletedSuccessfully && done.Result.InputsInUse)) s_operationsChecked = s_operationsInCheck;
        if (done != null || s_check == null)
        {
            // Read before looking for a running one, so one queued in between is left for the next check.
            int queued = manager.QueuedOperations;
            if (!manager.IsBusy) s_operationsInCheck = queued;
            s_check = manager.CheckAsync();
        }
        if (done is { IsFaulted: true })
        {
            Runtime.Debug.LogWarning($"[Packages] Reading the package files failed: {done.Exception!.GetBaseException().Message}");
            if (s_openRestore == null) s_openRestoreSettled = true;
            return;
        }
        if (done is { IsCompletedSuccessfully: true, Result.CompileInputs: true })
            Projects.Scripting.ScriptAssemblyManager.RequestRecompile();

        PackageBlock block = manager.Block;
        if (block != s_lastBlock && block == PackageBlock.Unreadable)
        {
            Runtime.Debug.LogWarning($"[Packages] {manager.LoadError}");
            Toasts.Show(Loc.Get("pkg.status_unreadable"), manager.LoadError ?? "", ToastType.Warning, 8f);
        }

        if (block != PackageBlock.Unreadable && s_restorePending)
        {
            s_restorePending = false;
            s_openRestore = manager.RestoreOnOpen();
        }
        if (s_openRestore == null)
            s_openRestoreSettled = true;
        s_lastBlock = block;

        if (!manager.IsBusy)
            foreach (InstalledPackage p in manager.Packages)
                if (p.State == FolderState.Modified && !p.Editable && s_askedAbout.Add(p.Name)) manager.ReviewChanges(p.Name, OperationOrigin.ChangeReview);

        s_chainRestores.RemoveWhere(n => manager.Find(n) is not { State: FolderState.Missing });
        if (PackageManager.RestoreMode == RestoreOnOpenMode.Automatic && block == PackageBlock.None && !manager.IsBusy)
        {
            string[] broken = [.. manager.Packages.Where(p => p.State == FolderState.Missing && manager.DependentsOf(p.Name).Count > 0 && !s_chainRestores.Contains(p.Name)).Select(p => p.Name)];
            foreach (string name in broken) s_chainRestores.Add(name);
            if (broken.Length > 0) manager.RestoreMissing(origin: OperationOrigin.ChainRestore, names: broken);
        }

        lock (s_failuresTold)
            s_failuresTold.RemoveWhere(n => manager.Find(n) is not { } p || !OutOfLine(manager, p));
        int outOfLine = manager.Packages.Count(p => OutOfLine(manager, p));
        IReadOnlyList<PackageOperation> operations = manager.Operations;
        int untold = manager.Packages.Count(p => OutOfLine(manager, p) && !FailureTold(p) && !AwaitingReport(operations, p.Name));
        if (untold > s_outOfLineUntold)
            Toasts.Show(Loc.Get("pkg.out_of_line_title"), Loc.GetPlural("pkg.out_of_line_body", outOfLine), ToastType.Info, 8f);
        s_outOfLineUntold = untold;
        UpdateNotices(manager);
    }

    private const string UnreadableNotice = "packages.unreadable", RestoreNotice = "packages.restore";

    /// <summary>Tells the user when the package list can't be read, or packages are missing or not the version the project asks for.</summary>
    private static void UpdateNotices(PackageManager manager)
    {
        if (manager.LoadError is { } error)
            EditorNotices.Set(UnreadableNotice, new EditorNotice(NoticeSeverity.Error, Loc.Get("pkg.status_unreadable"),
                Loc.Get("pkg.status_blocked_tip", new { reason = error }), PackageManagerPanel.Show));
        else
            EditorNotices.Clear(UnreadableNotice);

        // Without the project's list there is nothing to compare the packages with.
        int toRestore = manager.LoadError != null ? 0 : manager.Packages.Count(p => ToRestore(manager, p));
        if (toRestore > 0)
            EditorNotices.Set(RestoreNotice, new EditorNotice(NoticeSeverity.Warning, Loc.GetPlural("pkg.status_restore", toRestore),
                Loc.Get("pkg.status_restore_tip"), ShowFirstToRestore));
        else
            EditorNotices.Clear(RestoreNotice);
    }

    /// <summary>Whether a package has to be restored and nothing is doing so yet.</summary>
    private static bool ToRestore(PackageManager manager, InstalledPackage p)
        => p.Source == PackageSource.Remote && p.State is FolderState.Missing or FolderState.NeedsRestore && manager.OperationFor(p.Name) == null;

    /// <summary>Opens the Package Manager at the first package to restore.</summary>
    private static void ShowFirstToRestore()
    {
        if (PackageManager.Instance is { } manager && manager.Packages.FirstOrDefault(p => ToRestore(manager, p)) is { } first)
            PackageManagerPanel.Reveal(first.Name);
        else
            PackageManagerPanel.Show();
    }

    private static bool OutOfLine(PackageManager manager, InstalledPackage p)
        => p.State is FolderState.NeedsRestore or FolderState.Unlisted && manager.OperationFor(p.Name) == null;

    private static readonly HashSet<string> s_failuresTold = new(StringComparer.OrdinalIgnoreCase);

    private static bool FailureTold(InstalledPackage p)
    {
        lock (s_failuresTold) return s_failuresTold.Contains(p.Name);
    }

    // One done but not yet handed to OperationFinished may still tell its own failure.
    private static readonly ConditionalWeakTable<PackageOperation, object> s_reported = [];

    internal static bool AwaitingReport(IEnumerable<PackageOperation> operations, string name)
        => operations.Any(o => o.IsDone && o.IsFor(name) && !s_reported.TryGetValue(o, out _));

    /// <summary>For a command line build. False when the package files can't be read or a package can't be restored.</summary>
    public static bool RestoreForBuild(Project project)
    {
        BundledPackages.Current?.OfferDefaults(project);
        PackageManager manager = PackageManager.Attach(project, Instance);
        if (manager.LoadError != null)
        {
            Runtime.Debug.LogError($"[Packages] {manager.LoadError}");
            return false;
        }

        if (manager.Packages.FirstOrDefault(p => p.State == FolderState.Invalid && !p.LockOnly) is { } invalid)
        {
            Runtime.Debug.LogError($"[Packages] {invalid.Title}: {invalid.Problem}");
            return false;
        }

        if (manager.Packages.Any(p => p.State is FolderState.Missing or FolderState.NeedsRestore))
        {
            PackageOperation restore = manager.RestoreMissing();
            restore.Completion.GetAwaiter().GetResult();
            if (restore.State != PackageOperationState.Succeeded)
            {
                Runtime.Debug.LogError($"[Packages] {restore.Title} failed: {restore.Error}");
                return false;
            }
        }

        manager.Reload();
        if (manager.RefreshBuilds(OperationOrigin.OnOpen) is { } refresh)
        {
            refresh.Completion.GetAwaiter().GetResult();
            manager.Reload();
        }
        manager.Check();
        List<InstalledPackage> stale = [.. manager.Packages.Where(p => p.State is FolderState.Missing or FolderState.NeedsRestore
            || p.State == FolderState.Modified && !p.Editable)];
        foreach (InstalledPackage package in stale)
            Runtime.Debug.LogError($"[Packages] {package.Title} doesn't match the project's lock file and may hold edits made on this computer, so the build stopped. Restore it in the Package Manager, or discard its changes, then build again.");
        List<InstalledPackage> unlisted = [.. manager.Packages.Where(p => p.State == FolderState.Unlisted && Directory.Exists(p.Folder))];
        foreach (InstalledPackage package in unlisted)
            Runtime.Debug.LogError($"[Packages] {package.Title} is no longer in the project's packages, so the build stopped. Remove it in the Package Manager, then build again.");
        return stale.Count == 0 && unlisted.Count == 0;
    }

    public void ReconcileAssets(string assetPathPrefix, CancellationToken cancel)
        => Dispatch(() => EditorAssetBackend.Instance?.Reconcile(assetPathPrefix), cancel);

    public bool HasUnsavedEdits(string folder)
        => EditorApplication.Instance != null && SaveManager.UnsavedIn(folder).Count > 0;

    // A plain table for the worker thread, since the registries are not thread safe. Null for an extension whose
    // importer uses no .meta, which is also every extension without an importer.
    public Func<string, (string Importer, int Version)?> ImporterLookup()
    {
        var byImporter = new Dictionary<string, (string Importer, int Version)?>(StringComparer.OrdinalIgnoreCase);
        var table = new Dictionary<string, (string Importer, int Version)?>(StringComparer.OrdinalIgnoreCase);
        foreach (string extension in EditorRegistries.RegisteredImporterExtensions.ToList())
        {
            string name = EditorRegistries.GetImporterTypeName(extension);
            if (!byImporter.TryGetValue(name, out (string Importer, int Version)? entry))
            {
                Importers.AssetImporter? importer = EditorRegistries.CreateImporterByName(name);
                byImporter[name] = entry = importer?.UsesMetaFile == false ? null : (name, importer?.Version ?? 1);
            }
            table[extension] = entry;
        }

        return extension =>
        {
            string key = extension.StartsWith('.') ? extension : "." + extension;
            return table.GetValueOrDefault(key);
        };
    }

    public void OperationFinished(PackageOperation operation)
    {
        foreach (string warning in operation.Warnings)
            Runtime.Debug.LogWarning($"[Packages] {operation.Title}: {warning}");
        foreach (string note in operation.Notes)
            Runtime.Debug.Log($"[Packages] {operation.Title}: {note}");

        Action? show = null;
        switch (operation.State)
        {
            case PackageOperationState.Succeeded:
                Runtime.Debug.Log($"[Packages] {operation.Title}: done.");
                if (operation.Warnings.Count > 0)
                    show = () => Toasts.Show(operation.Title, operation.Warnings[0], ToastType.Warning, 6f);
                else if (operation.Notes.Count > 0)
                    show = () => Toasts.Show(operation.Title, string.Join("\n", operation.Notes), ToastType.Info, 6f);
                else if (!operation.Quiet)
                    show = () => Toasts.Show(operation.Title, Loc.Get("pkg.op_done"), ToastType.Success, 3f);
                break;
            case PackageOperationState.Failed:
                Runtime.Debug.LogError($"[Packages] {operation.Title} failed: {operation.Error}");
                if (!operation.ProblemsToConsole)
                    show = () => Toasts.Error(Loc.Get("pkg.op_failed_title", new { title = operation.Title }), operation.Error ?? "");
                break;
            case PackageOperationState.Cancelled:
                Runtime.Debug.Log($"[Packages] {operation.Title}: cancelled.");
                break;
        }

        // Counted as told now, so the out of line count never sees the failure untold before its toast.
        if (operation.State == PackageOperationState.Failed && show != null)
            lock (s_failuresTold)
            {
                s_failuresTold.UnionWith(operation.Covers);
                if (operation.PackageName is { } own) s_failuresTold.Add(own);
            }
        s_reported.AddOrUpdate(operation, operation);
        if (show != null) Toast(show);
    }

    // Not waited on: the main thread may be waiting for this worker.
    private static void Toast(Action show)
    {
        if (Program.BuildMode || EditorApplication.Instance == null) return;
        RunOnMainThread(show);
    }

    public Task<ChangedFilesChoice> AskAboutChangedFilesAsync(string package, IReadOnlyList<string> changedFiles, CancellationToken cancel)
    {
        if (Program.BuildMode || EditorApplication.Instance == null) return Task.FromResult(ChangedFilesChoice.Later);
        var answer = new TaskCompletionSource<ChangedFilesChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
        DialogModal? dialog = null;
        CancellationTokenRegistration called = cancel.Register(() =>
        {
            answer.TrySetCanceled(cancel);
            RunOnMainThread(() => { if (dialog != null) Modal.Remove(dialog); });
        });
        answer.Task.ContinueWith(_ => called.Dispose(), TaskScheduler.Default);

        RunOnMainThread(() =>
        {
            if (answer.Task.IsCompleted) return;
            dialog = Origami.Dialog(Loc.Get("pkg.changed_title", new { name = package }), paper =>
            {
                GUI.Panels.PackageDialogs.Paragraph(paper, "pkd_changed_body", Loc.Get("pkg.changed_body", new { name = package }), Theming.EditorTheme.Ink500);
                for (int i = 0; i < Math.Min(changedFiles.Count, 8); i++)
                    GUI.Panels.PackageDialogs.Note(paper, $"pkd_changed_file{i}", Theming.EditorIcons.Cube, Theming.EditorTheme.Ink400, changedFiles[i]);
                if (changedFiles.Count > 8)
                    GUI.Panels.PackageDialogs.Hint(paper, "pkd_changed_more", Loc.Get("pkg.changed_more", new { count = changedFiles.Count - 8 }));

                Origami.Button(paper, "pkd_changed_keep", Loc.Get("pkg.changed_keep"), () => Pick(ChangedFilesChoice.Keep))
                    .Primary().FullWidth().LeadingIcon(Theming.EditorIcons.PenToSquare).Show();
                Origami.Button(paper, "pkd_changed_local", Loc.Get("pkg.changed_local"), () => Pick(ChangedFilesChoice.MakeLocalCopy))
                    .Outline().FullWidth().LeadingIcon(Theming.EditorIcons.CodeFork).Show();
                Origami.Button(paper, "pkd_changed_discard", Loc.Get("pkg.changed_discard"), () => Pick(ChangedFilesChoice.Discard))
                    .Danger().Outline().FullWidth().LeadingIcon(Theming.EditorIcons.Trash).Show();
            }, 460);

            void Pick(ChangedFilesChoice choice)
            {
                Modal.Remove(dialog!);
                answer.TrySetResult(choice);
            }
            dialog.Button(Loc.Get("pkg.changed_later"), () => Pick(ChangedFilesChoice.Later));
            dialog.CloseOnEscape = false;
            dialog.OnDismissed = _ => answer.TrySetResult(ChangedFilesChoice.Later);
        });
        return answer.Task;
    }

    // Unlike GameTask.Post, a script reload or a change of play mode doesn't drop the work.
    private static Task RunOnMainThread(Action work) => Task.Run(() => GameTask.Run(() =>
    {
        try { work(); }
        catch (Exception ex) { Runtime.Debug.LogException("[Packages] Package work on the main thread failed", ex); }
    }));

    // Waits for the main thread, except while closing or switching project: the main thread then waits for this worker.
    private static void Dispatch(Action action, CancellationToken cancel = default)
    {
        if (Program.BuildMode || EditorApplication.Instance == null || GameTask.IsMainThread)
        {
            action();
            return;
        }
        if (EditorApplication.IsClosing) return;

        Task done = RunOnMainThread(() =>
        {
            // Nobody waits for it any more, and another project may be open by now.
            if (!cancel.IsCancellationRequested) action();
        });
        while (!done.Wait(50))
            if (EditorApplication.IsClosing || cancel.IsCancellationRequested) return;
    }
}
