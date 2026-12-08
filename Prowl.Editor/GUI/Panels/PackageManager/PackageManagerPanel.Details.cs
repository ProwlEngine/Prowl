// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Editor.Core;
using Prowl.Editor.GUI.ScriptEditor;
using Prowl.Editor.Packages;
using Prowl.Editor.Projects;
using Prowl.Editor.Theming;
using Prowl.Editor.Utils;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Rosetta;
using Prowl.Scribe;

using Color = System.Drawing.Color;
using TextAlignment = Prowl.PaperUI.TextAlignment;

namespace Prowl.Editor.GUI.Panels;

public sealed partial class PackageManagerPanel
{
    // The version picked in the detail pane's dropdown, per package source, until it is installed or the package changes.
    private readonly Dictionary<string, string?> _versionChoice = new(StringComparer.OrdinalIgnoreCase);

    // A switch the user just flipped shows its new state while the change runs, rather than snapping back until it lands.
    private readonly Dictionary<string, (bool Value, PackageOperation Operation)> _pendingSwitch = new(StringComparer.OrdinalIgnoreCase);

    // Versions fetched for the picker when the update check has not brought them yet.
    private readonly Dictionary<string, Task<IReadOnlyList<string>>> _versionFetches = new(StringComparer.OrdinalIgnoreCase);

    // Stands for "follow the default branch" in a repository package's version list.
    private const string DefaultBranchChoice = "\u0000default";
    private const string OtherRefChoice = "\u0000other";
    // The picker's only item while a package has no versions to offer (loading, or the fetch failed).
    private const string NoChoice = "\u0000none";

    private void DrawInstalledDetail(Paper paper, FontFile font, PackageManager manager, float width, float height)
    {
        InstalledPackage? package = _selected != null ? manager.Find(_selected) : null;
        if (package == null)
        {
            if (manager.Packages.Count > 0)
                DrawCenteredMessage(paper, "pm_nosel", EditorIcons.Cubes, Loc.Get("pkg.no_selection_title"), Loc.Get("pkg.no_selection_body"), height, null);
            else
                DrawCenteredMessage(paper, "pm_nosel", EditorIcons.CircleInfo, Loc.Get("pkg.about_title"), Loc.Get("pkg.about_body"), height, null);
            return;
        }

        PackageStatus status = manager.StatusOf(package.Name);
        PackageOperation? op = manager.OperationFor(package.Name);
        bool busy = op != null || !CanChange(manager);
        bool narrow = width < NarrowDetail;

        Origami.ScrollView(paper, "pm_detail_scroll", width, height).Body(() =>
        {
            using (paper.Column("pm_d").Height(UnitValue.Auto).Padding(0, 0, 16, 16).Gap(12).Enter())
            {
                DrawHeader(paper, font, manager, package, status, busy, narrow || !HeaderFits(paper, font, package, status, width));

                if (op != null) DrawOperationCard(paper, font, op);
                if (package.SourceScheme == "nuget" && package.Version.Length > 0)
                    DrawVulnerabilities(paper, "pm_d_vuln", package.Name, ReleasesFor(package.Spec, out _, Settled(package.Spec)), package.Version);
                if (package.State == FolderState.Missing) DrawMissingCard(paper, manager, package, busy);
                else if (package.State is FolderState.NeedsRestore or FolderState.Unlisted) DrawOutOfLineCard(paper, manager, package, busy);
                else if (package.State == FolderState.Modified) DrawChangedCard(paper, manager, package, busy);
                else if (package.Problem != null)
                {
                    (string glyph, Color tint) = ProblemGlyph(package);
                    // A broken entry is fixed in its file, so the file is a click away: the manifest, or the package's own package.json.
                    string? descriptor = package is { Source: PackageSource.Local, Folder: { } folder } ? Path.Combine(folder, PackageDescriptor.FileName) : null;
                    string? file = package.State == FolderState.Invalid && package.Source == PackageSource.Remote ? manager.ManifestPath
                        : descriptor != null && Exists(descriptor) ? descriptor : null;
                    Callout(paper, "pm_d_problem", glyph, tint, package.Problem, file != null
                        ? () => Origami.Button(paper, "pm_d_problem_open", Loc.Get("pkg.open_file", new { file = Path.GetFileName(file) }), () => EditorUtils.OpenFileSystemPath(file))
                            .Small().Outline().Show()
                        : null);
                }

                // The last change to it failed: said here until dismissed, so it is still there when the package is looked at again.
                if (op == null && LastFailure(manager, package) is { } failure)
                    Callout(paper, "pm_d_failed", EditorIcons.CircleXmark, EditorTheme.Red400,
                        Loc.Get("pkg.op_failed", new { title = failure.Title, error = failure.Error ?? "" }), () =>
                        {
                            using (paper.Column("pm_d_failed_a").Width(UnitValue.Auto).Height(UnitValue.Auto).Gap(6).Enter())
                            {
                                Origami.Button(paper, "pm_d_failed_det", Loc.Get("pkg.details"), () => ShowOperationDetails(failure)).Small().Outline().Show();
                                Origami.Button(paper, "pm_d_failed_x", Loc.Get("pkg.dismiss"), () => failure.Dismissed = true).Small().Ghost().Show();
                            }
                        });

                if (!string.IsNullOrWhiteSpace(package.Description))
                    paper.Box("pm_d_desc").Height(UnitValue.Auto).Margin(Gutter, Gutter, 0, 0).IsNotInteractable()
                        .Text(package.Description, font).TextColor(EditorTheme.Ink400).FontSize(EditorTheme.FontSize)
                        .Wrap(TextWrapMode.Wrap).Alignment(TextAlignment.Left);

                DrawLinks(paper, font, package);

                // The version first, as it is what is looked for most; owning a copy, the rare change, after editing.
                if (package.Source != PackageSource.Local && package.State is not (FolderState.Invalid or FolderState.Unlisted)) DrawVersionSection(paper, font, manager, package, status, busy);

                // An unlisted package is neither the project's own nor managed, and an unusable entry can only be removed
                // or fixed in its file: their cards say what to do, and nothing else applies.
                if (package.State is not (FolderState.Missing or FolderState.Unlisted or FolderState.Invalid))
                {
                    // Only a package from a source can be locked: a local package is the project's own to edit.
                    if (package.Source == PackageSource.Remote) DrawEditingSection(paper, font, manager, package, status, busy);
                    DrawLocalCopySection(paper, font, manager, package, busy);
                }

                DrawInfoSection(paper, font, manager, package);
                DrawDependencySection(paper, font, manager, package);
            }
        });
    }

    private static float Gutter => Origami.Current.Metrics.PaddingLarge;

    // ================================================================
    //  Header
    // ================================================================

    private void DrawHeader(Paper paper, FontFile font, PackageManager manager, InstalledPackage package, PackageStatus status, bool busy, bool narrow)
    {
        FontFile semi = EditorTheme.FontSemiBold ?? font;
        FontFile mono = EditorTheme.FontMono ?? font;
        (string icon, Color color) = SourceGlyph(package);

        // Narrow panes put the actions under the title, so a long name is not squeezed to a few letters.
        using (paper.Column("pm_d_head_col").Height(UnitValue.Auto).Padding(Gutter, Gutter, 0, 0).Gap(10).Enter())
        {
            using (paper.Row("pm_d_head").Height(UnitValue.Auto).Gap(12).Enter())
            {
                Badge(paper, "pm_d_badge", icon, color, 40f, SourceLabel(package), PackageIcons.OnDisk(package.Folder));

                using (paper.Column("pm_d_titles").Width(UnitValue.StretchOne).Height(UnitValue.Auto).Gap(4)
                    .Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                {
                    paper.Box("pm_d_title").Height(UnitValue.Auto).IsNotInteractable()
                        .Text(package.Title, semi).TextColor(EditorTheme.Ink500).FontSize(EditorTheme.FontSizeLarge)
                        .Alignment(TextAlignment.MiddleLeft).Wrap(TextWrapMode.Wrap);

                    using (paper.Row("pm_d_sub").Height(18).Gap(6).Enter())
                    {
                        paper.Box("pm_d_name").Width(UnitValue.Auto).Height(18).Tooltip(Loc.Get("pkg.click_to_copy"))
                            .Text(package.Name, mono).TextColor(EditorTheme.Ink300).FontSize(EditorTheme.FontSizeSmall)
                            .Hovered.TextColor(EditorTheme.Ink500).End()
                            .Alignment(TextAlignment.MiddleLeft).Cursor(PaperCursor.Pointer)
                            .OnClick(package.Name, (n, _) => CopyToClipboard(paper, n));
                        Pill(paper, "pm_d_ver", ShortVersion(package), EditorTheme.Ink400, font);
                        Pill(paper, "pm_d_src", SourceLabel(package), color, font);
                    }
                }

                if (!narrow)
                    using (paper.Row("pm_d_actions").Width(UnitValue.Auto).Height(UnitValue.Auto).Gap(6)
                        .Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                        DrawHeaderActions(paper, manager, package, status, busy);
            }

            if (narrow)
                using (paper.Row("pm_d_actions").Height(UnitValue.Auto).Gap(6).Enter())
                    DrawHeaderActions(paper, manager, package, status, busy);
        }
    }

    // Whether the name line and the actions fit side by side: an Update button can make the actions wider than the
    // name leaves room for, and they would draw over its pills. Measured a little generously, so it errs to a row of its own.
    private static bool HeaderFits(Paper paper, FontFile font, InstalledPackage package, PackageStatus status, float width)
    {
        FontFile mono = EditorTheme.FontMono ?? font, semi = EditorTheme.FontSemiBold ?? font;
        float Text(string text, float size, FontFile f) => (float)paper.MeasureText(text, size, f).X;
        float PillWidth(string text) => Text(text, EditorTheme.FontSizeSmall - 1.5f, semi) + 12f;
        float ButtonWidth(string text) => Text(text, EditorTheme.FontSize, font) + 44f; // icon and padding

        float names = Text(package.Name, EditorTheme.FontSizeSmall, mono) + 6f + PillWidth(ShortVersion(package)) + 6f + PillWidth(SourceLabel(package));
        float actions = 28f; // the menu button
        if (ShowsUpdateButton(package, status)) actions += 6f + ButtonWidth(Loc.Get("pkg.update_to", new { version = UpdateTarget(package, status) }));
        if (!(package.Source == PackageSource.Local && !package.IsLocalCopy)) actions += 6f + ButtonWidth(Loc.Get("pkg.remove_ellipsis"));
        return 2 * Gutter + 40f + 12f + names + 12f + actions <= width;
    }

    private void DrawHeaderActions(Paper paper, PackageManager manager, InstalledPackage package, PackageStatus status, bool busy)
    {
        // Out of line with the project, restoring is the one thing to do: an update would write over the pulled change.
        if (ShowsUpdateButton(package, status))
        {
            string target = UpdateTarget(package, status);
            Origami.Button(paper, "pm_d_update", Loc.Get("pkg.update_to", new { version = target }), () => ConfirmUpdate(manager, package, status, status.LatestVersion))
                .Primary().Small().LeadingIcon(EditorIcons.CircleArrowUp).Disabled(busy).Tooltip(BusyTooltip(manager, package, busy)).Show();
        }

        // A local package is the project's own work, so removing it is kept one step further away, in the menu.
        if (!(package.Source == PackageSource.Local && !package.IsLocalCopy))
            Origami.Button(paper, "pm_d_remove", Loc.Get("pkg.remove_ellipsis"), () => RequestRemove(manager, package))
                .Danger().Outline().Small().LeadingIcon(EditorIcons.Trash).Disabled(busy)
                .Tooltip(busy ? BusyTooltip(manager, package, busy)
                    : Loc.Get("pkg.remove_tooltip", new { shortcut = ShortcutManager.GetDisplayString(ShortcutManager.GetBinding("PackageManager/Remove")) })).Show();

        Origami.IconButton(paper, "pm_d_more", EditorIcons.EllipsisVertical, () => OpenPackageMenu(paper, manager, package))
            .Small().Ghost().Tooltip(Loc.Get("pkg.more_actions")).Show();
    }

    // A package following a branch updates to the branch's newest commit, not to the newest tag.
    private static string UpdateTarget(InstalledPackage package, PackageStatus status)
        => FollowsBranch(package) ? Loc.Get("pkg.latest_commit") : status.LatestVersion ?? "";

    // Whether the package comes from a repository (git or GitHub), where a pin is a tag, a branch or a commit.
    private static bool IsRepository(InstalledPackage package) => package is { Source: PackageSource.Remote, SourceScheme: "git" or "github" };

    private static bool FollowsBranch(InstalledPackage package)
        => IsRepository(package) && (package.Pin == null || !PackageVersion.TryParse(package.Pin, out _));

    // The repository's address, read from the spec; null for a source that is not a repository.
    private static RepositoryLocator? RepositoryOf(InstalledPackage package)
        => IsRepository(package) && RepositoryLocator.TryParse(PackageSources.AddressOf(package.Spec), out RepositoryLocator locator) ? locator : null;

    private void OpenPackageMenu(Paper paper, PackageManager manager, InstalledPackage opened)
        => Origami.ContextMenu((float)paper.PointerPos.X, (float)paper.PointerPos.Y, menu =>
        {
            if (manager.Find(opened.Name) is not { } package)
            {
                ContextMenu.Close();
                return;
            }

            // Actions run on the package as it is when picked, and not at all once it is gone.
            Action Act(Action<InstalledPackage> action) => () =>
            {
                if (manager.Find(opened.Name) is { } current) action(current);
            };

            menu.Title(package.Title);
            // Built every frame it is open, so an operation that starts meanwhile disables what it would clash with.
            bool busy = manager.OperationFor(package.Name) != null || !CanChange(manager);
            // An unusable entry has nothing to copy or export, and one that moved on elsewhere has no install to go back to.
            // A disabled item says why on hover, as a disabled button does.
            string busyTip = BusyTooltip(manager, package, busy);
            string missingTip = package.State == FolderState.Missing ? Loc.Get("pkg.not_installed") : "";
            if (package.Source == PackageSource.Remote && package.State is not (FolderState.Invalid or FolderState.Unlisted))
                menu.Item(Loc.Get("pkg.make_local_copy_ellipsis"), Act(p => ConfirmLocalCopy(manager, p)),
                    enabled: !busy && package.State != FolderState.Missing, icon: EditorIcons.CodeFork,
                    tooltip: busy ? busyTip : package.State == FolderState.Missing ? missingTip : "");
            if (package.State == FolderState.Modified)
                menu.Item(Loc.Get("pkg.review_changes_ellipsis"), Act(p => EditorPackageHost.ReviewChanges(manager, p.Name)), enabled: !busy, icon: EditorIcons.PenToSquare, tooltip: busyTip);
            if (PackageManager.CanRevert(package))
                menu.Item(Loc.Get("pkg.revert_to_origin_ellipsis"), Act(p => ConfirmRevert(manager, p)), enabled: !busy, icon: EditorIcons.RotateLeft, tooltip: busyTip);
            if (package.State != FolderState.Invalid)
                menu.Item(Loc.Get("pkg.export_copy"), Act(p => ExportCopy(manager, p)), enabled: !busy && package.State != FolderState.Missing, icon: EditorIcons.FileExport,
                    tooltip: busy ? busyTip : missingTip);

            menu.Separator();
            if (package.AssetFolder != null)
                menu.Item(Loc.Get("pkg.reveal_in_project"), Act(RevealInProject), enabled: package.State != FolderState.Missing, icon: EditorIcons.FolderOpen, tooltip: missingTip);
            if (package.Folder != null)
            {
                bool there = Exists(package.Folder);
                menu.Item(Loc.Get("pkg.show_in_explorer"), Act(p => EditorUtils.OpenFileSystemPath(p.Folder!)), enabled: there, icon: EditorIcons.FolderTree,
                    tooltip: there ? "" : Loc.Get("pkg.not_installed"));
            }
            if (package.State != FolderState.Invalid)
            {
                bool backups = Exists(manager.BackupRoot);
                menu.Item(Loc.Get("pkg.show_backups"), () => EditorUtils.OpenFileSystemPath(manager.BackupRoot), enabled: backups, icon: EditorIcons.BoxArchive,
                    tooltip: backups ? "" : Loc.Get("pkg.no_backups_yet"));
            }
            menu.Item(Loc.Get("pkg.copy_name"), Act(p => CopyToClipboard(paper, p.Name)), icon: EditorIcons.Copy);
            if (package.Source == PackageSource.Remote && package.Spec.Length > 0)
                menu.Item(Loc.Get("pkg.copy_spec"), Act(p => CopyToClipboard(paper, p.Spec)), icon: EditorIcons.Link);

            if (package.Source == PackageSource.Local && !package.IsLocalCopy)
            {
                menu.Separator();
                menu.Item(Loc.Get("pkg.remove_ellipsis"), Act(p => RequestRemove(manager, p)), enabled: !busy, icon: EditorIcons.Trash, tooltip: busyTip);
            }
        });

    // ================================================================
    //  Cards above the sections
    // ================================================================

    private static void DrawOperationCard(Paper paper, FontFile font, PackageOperation op)
    {
        using (paper.Row("pm_d_op").Height(UnitValue.Auto).Margin(Gutter, Gutter, 0, 0).Padding(12, 12, 10, 10).Gap(10)
            .Rounded(Origami.Current.Metrics.Rounding).BackgroundColor(EditorTheme.WithAlpha(EditorTheme.Accent, 26))
            .BorderColor(EditorTheme.WithAlpha(EditorTheme.Accent, 60)).BorderWidth(1).Enter())
        {
            Origami.Spinner(paper, "pm_d_op_spin").XS().Show();
            using (paper.Column("pm_d_op_txt").Width(UnitValue.StretchOne).Height(UnitValue.Auto).Gap(6).Enter())
            {
                string text = op.State == PackageOperationState.Queued ? Loc.Get("pkg.op_waiting", new { title = op.Title })
                    : string.IsNullOrEmpty(op.Status) ? op.Title : op.Status;
                paper.Box("pm_d_op_t").Height(UnitValue.Auto).IsNotInteractable()
                    .Text(text, font).TextColor(EditorTheme.Ink500).FontSize(EditorTheme.FontSizeSmall)
                    .Wrap(TextWrapMode.Wrap).Alignment(TextAlignment.MiddleLeft);
                ProgressBarBuilder bar = Origami.ProgressBar(paper, "pm_d_op_bar", Math.Clamp(op.Progress, 0f, 1f)).Thin();
                if (op.Progress < 0f) bar.Indeterminate();
                bar.Show();
            }
            using (paper.Box("pm_d_op_c").Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                Origami.Button(paper, "pm_d_op_cancel", Loc.Get("common.cancel"), op.Cancel).Small().Ghost().Disabled(!op.CanCancel)
                    .Tooltip(CancelTooltip(op)).Show();
        }
    }

    // A restore of several packages stops between them, so what it has done by then stays done.
    internal static string CancelTooltip(PackageOperation op)
        => !op.CanCancel ? Loc.Get("pkg.cancel_too_late") : op.Stepwise ? Loc.Get("pkg.cancel_stepwise_tooltip") : Loc.Get("pkg.cancel_tooltip");

    // Why a disabled action can't be used now, or nothing when it can.
    private static string BusyTooltip(PackageManager manager, InstalledPackage package, bool busy)
        => !busy ? "" : manager.OperationFor(package.Name) != null ? Loc.Get("pkg.busy_op") : BlockedShort(manager);

    // Only a package from a source can be missing: a local one is its folder.
    private static void DrawMissingCard(Paper paper, PackageManager manager, InstalledPackage package, bool busy)
        // Nothing on disk, so nothing to lose: restoring just this package needs no asking. After a failed try it says Retry.
        => Callout(paper, "pm_d_missing", EditorIcons.TriangleExclamation, EditorTheme.Amber400, Loc.Get("pkg.missing_body"),
            () => Origami.Button(paper, "pm_d_restore", Loc.Get(LastFailure(manager, package) != null ? "pkg.retry" : "pkg.restore"), () => Restore(manager, package.Name))
                .Primary().Small().LeadingIcon(EditorIcons.Download).Disabled(busy).Tooltip(BusyTooltip(manager, package, busy)).Show());

    // Restores the packages that need it (just one, when named). Nothing is asked: a package with edits of its own is asked about by the restore itself.
    private static void Restore(PackageManager manager, string? only) => manager.RestoreMissing(only);

    // Its files were changed on this computer: Review asks whether to keep the changes, discard them or make a local copy.
    private static void DrawChangedCard(Paper paper, PackageManager manager, InstalledPackage package, bool busy)
        => Callout(paper, "pm_d_changed", EditorIcons.PenToSquare, EditorTheme.Amber400, Loc.Get("pkg.changed_card_body"),
            () => Origami.Button(paper, "pm_d_review", Loc.Get("pkg.review_changes"), () => EditorPackageHost.ReviewChanges(manager, package.Name))
                .Primary().Small().LeadingIcon(EditorIcons.PenToSquare).Disabled(busy).Tooltip(BusyTooltip(manager, package, busy)).Show());

    // The project's files and this computer's disagree, as after a pull: one step puts them back in line.
    private void DrawOutOfLineCard(Paper paper, PackageManager manager, InstalledPackage package, bool busy)
    {
        if (package.State == FolderState.NeedsRestore)
            Callout(paper, "pm_d_sync", EditorIcons.TriangleExclamation, EditorTheme.Amber400, OutOfLineText(package),
                () => Origami.Button(paper, "pm_d_sync_b", Loc.Get(LastFailure(manager, package) != null ? "pkg.retry" : "pkg.restore"), () => Restore(manager, package.Name))
                    .Primary().Small().LeadingIcon(EditorIcons.Download).Disabled(busy).Tooltip(BusyTooltip(manager, package, busy)).Show());
        else
            Callout(paper, "pm_d_orphan", EditorIcons.TriangleExclamation, EditorTheme.Amber400, OutOfLineText(package), () =>
            {
                using (paper.Column("pm_d_orphan_a").Width(UnitValue.Auto).Height(UnitValue.Auto).Gap(6).Enter())
                {
                    // Most often a teammate removed it on purpose, so neither way is pushed.
                    Origami.Button(paper, "pm_d_orphan_keep", Loc.Get("pkg.keep_as_local"), () => manager.KeepAsLocal(package.Name))
                        .Outline().Small().LeadingIcon(EditorIcons.HardDrive).Disabled(busy)
                        .Tooltip(busy ? BusyTooltip(manager, package, busy) : Loc.Get("pkg.keep_as_local_tooltip")).Show();
                    Origami.Button(paper, "pm_d_orphan_b", Loc.Get("pkg.remove_ellipsis"), () => RequestRemove(manager, package))
                        .Danger().Outline().Small().LeadingIcon(EditorIcons.Trash).Disabled(busy).Tooltip(BusyTooltip(manager, package, busy)).Show();
                }
            });
    }

    /// <summary>A tinted note with an icon and, optionally, the button that resolves it.</summary>
    internal static void Callout(Paper paper, string id, string icon, Color color, string text, Action? action)
    {
        FontFile font = EditorTheme.DefaultFont!;
        using (paper.Row(id).Height(UnitValue.Auto).Margin(Gutter, Gutter, 0, 0).Padding(12, 12, 9, 9).Gap(10)
            .Rounded(Origami.Current.Metrics.Rounding).BackgroundColor(EditorTheme.WithAlpha(color, 24))
            .BorderColor(EditorTheme.WithAlpha(color, 64)).BorderWidth(1).Enter())
        {
            paper.Box($"{id}_i").Width(14).Height(18).IsNotInteractable()
                .Text(icon, font).TextColor(color).FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter);
            paper.Box($"{id}_t").Width(UnitValue.StretchOne).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).IsNotInteractable()
                .Text(text, font).TextColor(EditorTheme.Ink500).FontSize(EditorTheme.FontSizeSmall)
                .Wrap(TextWrapMode.Wrap).Alignment(TextAlignment.MiddleLeft);
            if (action != null)
                using (paper.Box($"{id}_a").Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                    action();
        }
    }

    private void DrawLinks(Paper paper, FontFile font, InstalledPackage package)
    {
        var links = new List<(string Id, string Icon, string Label, Action Click)>();
        // A repository reached over SSH or on disk has no page to open.
        if (RepositoryOf(package) is { WebUrl: { } page } locator)
            links.Add(("gh", EditorIcons.ArrowUpRightFromSquare, Loc.Get(locator.IsGitHub ? "pkg.view_on_github" : "pkg.open_repository"), () => EditorUtils.OpenUrl(page)));
        if (package.Source == PackageSource.Remote && package.SourceScheme == "nuget")
            links.Add(("ng", EditorIcons.ArrowUpRightFromSquare, Loc.Get("pkg.view_on_nuget"), () => EditorUtils.OpenUrl(NuGetClient.GalleryUrl(package.Name, package.Version))));
        if (IsWebUrl(package.DocumentationUrl))
            links.Add(("doc", EditorIcons.Book, Loc.Get("pkg.documentation"), () => EditorUtils.OpenUrl(package.DocumentationUrl)));
        if (package.AssetFolder != null && package.State != FolderState.Missing)
            links.Add(("rev", EditorIcons.FolderOpen, Loc.Get("pkg.reveal_in_project"), () => RevealInProject(package)));
        if (links.Count == 0) return;

        using (paper.Row("pm_d_links").Height(24).Padding(Gutter, Gutter, 0, 0).Gap(14).Enter())
            foreach ((string id, string icon, string label, Action click) in links)
                LinkButton(paper, $"pm_d_link_{id}", icon, label, click, font);
    }

    private static void LinkButton(Paper paper, string id, string icon, string label, Action click, FontFile font)
        => paper.Box(id).Width(UnitValue.Auto).Height(24).Cursor(PaperCursor.Pointer)
            .Text($"{icon}  {label}", font).TextColor(EditorTheme.AccentText).FontSize(EditorTheme.FontSizeSmall)
            .Hovered.TextColor(EditorTheme.AccentBright).End()
            .Alignment(TextAlignment.MiddleLeft)
            .OnClick(_ => click());

    // Only links a browser should open: a package.json is someone else's file.
    private static bool IsWebUrl(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    // ================================================================
    //  Sections
    // ================================================================

    private void DrawEditingSection(Paper paper, FontFile font, PackageManager manager, InstalledPackage package, PackageStatus status, bool busy)
    {
        EditorGUI.Group(paper, "pm_d_edit", Loc.Get("pkg.section_editing"), () =>
        {
            bool editable = SwitchValue(package.Name, package.Editable);
            string body = Loc.Get(editable ? "pkg.editable_body_github" : "pkg.locked_body");
            SwitchRow(paper, "pm_d_edit_sw", editable ? EditorIcons.LockOpen : EditorIcons.Lock, Loc.Get("pkg.allow_editing"), body,
                editable, v => SetEditable(manager, package, v), busy, font,
                onColor: UnlockedGitHubColor, disabledTip: BusyTooltip(manager, package, busy));
            EditorGUI.Note(paper, "pm_d_edit_shared", Loc.Get("pkg.editing_shared_hint"));

            // Editing a downloaded package in place is allowed, but the next update or restore puts its files back. The
            // Local Copy section is where to act on that, so this only says it.
            if (package.Editable)
                Callout(paper, "pm_d_edit_warn", EditorIcons.TriangleExclamation, EditorTheme.Amber400, Loc.Get("pkg.edit_in_place_warning"), null);

            if (TracksChanges(package))
            {
                (string icon, Color color, string text) = status.Modified switch
                {
                    true => (EditorIcons.PenToSquare, EditorTheme.Amber400,
                        package.IsLocalCopy ? Loc.Get("pkg.changed_since_copy") : Loc.Get("pkg.changed_since_install")),
                    false => (EditorIcons.CircleCheck, EditorTheme.Green400,
                        package.IsLocalCopy ? Loc.Get("pkg.unchanged_since_copy") : Loc.Get("pkg.unchanged_since_install")),
                    null => UnknownChanges(manager, package),
                };
                EditorGUI.Row(paper, "pm_d_edit_mod", Loc.Get("pkg.files"), () =>
                {
                    using (paper.Row("pm_d_edit_mod_r").Height(UnitValue.Auto).Gap(8).Enter())
                    {
                        ValueText(paper, "pm_d_edit_mod_t", $"{icon}  {text}", color: color);
                        if (package.State == FolderState.Modified)
                            Origami.Button(paper, "pm_d_edit_review", Loc.Get("pkg.review_changes_ellipsis"), () => EditorPackageHost.ReviewChanges(manager, package.Name))
                                .Small().Ghost().Disabled(busy).Tooltip(BusyTooltip(manager, package, busy)).Show();
                    }
                });
            }
        }, EditorIcons.PenToSquare);
    }

    // Who owns the package's files: a downloaded package can be copied into the project, and a copy put back.
    private void DrawLocalCopySection(Paper paper, FontFile font, PackageManager manager, InstalledPackage package, bool busy)
    {
        // A package made here is not a copy of anything: for it the section is about sharing it.
        string heading = package.Source == PackageSource.Local && !package.IsLocalCopy ? Loc.Get("pkg.section_sharing") : Loc.Get("pkg.section_local_copy");
        EditorGUI.Group(paper, "pm_d_copy", heading, () =>
        {
            (string text, string label, string icon, Action act) = package switch
            {
                { IsLocalCopy: true } when PackageManager.CanRevert(package) => (Loc.Get("pkg.copy_is_copy", new { origin = OriginText(package) }),
                    Loc.Get("pkg.revert_to_origin_ellipsis"), EditorIcons.RotateLeft, (Action)(() => ConfirmRevert(manager, package))),
                // A copy whose record of where it came from can't be read: still the project's own, to share.
                { IsLocalCopy: true } => (Loc.Get("pkg.copy_origin_unknown"),
                    Loc.Get("pkg.export_copy"), EditorIcons.FileExport, (Action)(() => ExportCopy(manager, package))),
                { Source: PackageSource.Local } => (Loc.Get("pkg.copy_is_local"),
                    Loc.Get("pkg.export_copy"), EditorIcons.FileExport, (Action)(() => ExportCopy(manager, package))),
                _ => (Loc.Get("pkg.copy_github_body"),
                    Loc.Get("pkg.make_local_copy_ellipsis"), EditorIcons.CodeFork, (Action)(() => ConfirmLocalCopy(manager, package))),
            };

            OrigamiMetrics m = Origami.Current.Metrics;
            using (paper.Row("pm_d_copy_r").Height(UnitValue.Auto).Padding(m.PaddingLarge, m.PaddingLarge, 4, 8).Gap(12).Enter())
            {
                paper.Box("pm_d_copy_t").Width(UnitValue.StretchOne).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne)
                    .IsNotInteractable().Text(text, font).TextColor(EditorTheme.Ink400).FontSize(EditorTheme.FontSizeSmall)
                    .Wrap(TextWrapMode.Wrap).Alignment(TextAlignment.Left);
                using (paper.Box("pm_d_copy_a").Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                {
                    Origami.Button(paper, "pm_d_copy_b", label, act).Small().Outline().LeadingIcon(icon).Disabled(busy)
                        .Tooltip(busy ? BusyTooltip(manager, package, busy) : "").Show();
                }
            }
        }, EditorIcons.CodeFork);
    }

    private bool SwitchValue(string name, bool actual)
    {
        if (_pendingSwitch.TryGetValue(name, out (bool Value, PackageOperation Operation) pending))
        {
            if (!pending.Operation.IsDone) return pending.Value;
            _pendingSwitch.Remove(name);
        }
        return actual;
    }

    private void FlipSwitch(string name, bool value, PackageOperation operation) => _pendingSwitch[name] = (value, operation);

    // Locking makes the files read-only, so scripts open on them with unsaved changes are saved first, after asking.
    private void SetEditable(PackageManager manager, InstalledPackage package, bool editable)
    {
        if (editable)
            PackageDialogs.Unlock(manager, package, () => FlipSwitch(package.Name, true, manager.SetEditable(package.Name, true)));
        else
            ConfirmLock(manager, package, op => FlipSwitch(package.Name, false, op));
    }

    /// <summary>Locks a package from outside the Package Manager, as from the Project panel.</summary>
    internal static void LockPackage(InstalledPackage package)
    {
        if (PackageManager.Instance is { } manager) ConfirmLock(manager, package, null);
    }

    /// <summary>A package's folder as the project has it: Packages/&lt;name&gt;.</summary>
    internal static string FolderShown(InstalledPackage package)
        => (package.AssetFolder ?? package.Name).Replace(":/", "/");

    // Locking makes the files read-only, so scripts open on them with unsaved changes are saved first, after asking.
    private static void ConfirmLock(PackageManager manager, InstalledPackage package, Action<PackageOperation>? started)
    {
        void Lock()
        {
            PackageOperation op = manager.SetEditable(package.Name, false);
            started?.Invoke(op);
        }

        IReadOnlyList<string> unsaved = UnsavedScripts(package);
        if (unsaved.Count == 0)
        {
            Lock();
            return;
        }
        PackageDialogs.Confirm(Loc.Get("pkg.lock_unsaved_title", new { name = package.Title }),
            Loc.Get("pkg.lock_unsaved_body", new { list = string.Join(", ", unsaved) }), [],
            Loc.Get("pkg.save_and_lock"), danger: false, () => WithScriptsSaved(package, Lock));
    }

    private static IReadOnlyList<string> UnsavedScripts(InstalledPackage package)
        => package.Folder != null ? ScriptEditorWindow.UnsavedFilesIn(package.Folder) : [];

    /// <summary>
    /// Saves the package's open scripts that have unsaved changes, then runs <paramref name="then"/>. If any can't be
    /// saved it says so and runs nothing, so no change locks or replaces edits that were never written.
    /// </summary>
    private static void WithScriptsSaved(InstalledPackage package, Action then) => WithScriptsSaved([package], then);

    private static void WithScriptsSaved(IReadOnlyList<InstalledPackage> packages, Action then)
    {
        List<string> failed = [.. packages.Where(p => p.Folder != null).SelectMany(p => ScriptEditorWindow.SaveFilesIn(p.Folder!))];
        if (failed.Count > 0)
        {
            Toasts.Show(Loc.Get("pkg.scripts_not_saved_title"), Loc.Get("pkg.scripts_not_saved_body", new { list = string.Join(", ", failed) }), ToastType.Warning, 8f);
            return;
        }
        then();
    }

    // The line a confirmation adds when scripts open on the package have unsaved changes.
    private static void AddUnsavedNote(List<string> notes, InstalledPackage package)
    {
        IReadOnlyList<string> unsaved = UnsavedScripts(package);
        if (unsaved.Count > 0) notes.Insert(0, Loc.Get("pkg.saves_scripts_first", new { list = string.Join(", ", unsaved) }));
    }

    // An icon, a title with a line of explanation under it, and the switch that changes it. The icon and the text
    // flip the switch too; the switch is a separate target, so one click never reaches both.
    private static void SwitchRow(Paper paper, string id, string icon, string title, string body, bool value, Action<bool> set, bool busy, FontFile font,
        Color? onColor = null, string? disabledTip = null)
    {
        OrigamiMetrics m = Origami.Current.Metrics;
        ElementBuilder row = paper.Row(id).Height(UnitValue.Auto).Padding(m.PaddingLarge, m.PaddingLarge, 6, 8).Gap(12).Rounded(m.SmallRounding);
        if (!busy) row.Hovered.BackgroundColor(EditorTheme.Hover).End();
        else if (!string.IsNullOrEmpty(disabledTip)) row.Tooltip(disabledTip);

        using (row.Enter())
        {
            ElementBuilder glyph = paper.Box($"{id}_i").Width(16).Height(20)
                .Text(icon, font).TextColor(value ? onColor ?? EditorTheme.Green400 : EditorTheme.Ink400).FontSize(EditorTheme.FontSize).Alignment(TextAlignment.MiddleCenter);
            ElementBuilder text = paper.Column($"{id}_txt").Width(UnitValue.StretchOne).Height(UnitValue.Auto).Gap(2);
            if (busy)
            {
                glyph.IsNotInteractable();
                text.IsNotInteractable();
            }
            else
            {
                glyph.Cursor(PaperCursor.Pointer).OnClick(_ => set(!value));
                text.Cursor(PaperCursor.Pointer).OnClick(_ => set(!value));
            }

            using (text.Enter())
            {
                paper.Box($"{id}_t").Height(20).IsNotInteractable()
                    .Text(title, EditorTheme.FontSemiBold ?? font).TextColor(busy ? EditorTheme.Ink300 : EditorTheme.Ink500).FontSize(EditorTheme.FontSize)
                    .Alignment(TextAlignment.MiddleLeft);
                paper.Box($"{id}_b").Height(UnitValue.Auto).IsNotInteractable()
                    .Text(body, font).TextColor(EditorTheme.Ink400).FontSize(EditorTheme.FontSizeSmall)
                    .Wrap(TextWrapMode.Wrap).Alignment(TextAlignment.Left);
            }
            using (paper.Box($"{id}_sw_wrap").Width(UnitValue.Auto).Height(20).Enter())
                Origami.Switch(paper, $"{id}_sw", value, set).NoLabel().Disabled(busy).Show();
        }
    }

    private void DrawVersionSection(Paper paper, FontFile font, PackageManager manager, InstalledPackage package, PackageStatus status, bool busy)
    {
        EditorGUI.Group(paper, "pm_d_ver_g", Loc.Get("pkg.section_version"), () =>
        {
            string installed = package.State == FolderState.Missing ? Loc.Get("pkg.not_installed") : InstalledText(package);
            InfoRow(paper, "pm_d_ver_inst", Loc.Get("pkg.installed"), installed, mono: package.State != FolderState.Missing, tooltip: package.Resolved);

            if (IsRepository(package))
                InfoRow(paper, "pm_d_ver_ref", Loc.Get("pkg.follows"), FollowsText(package), tooltip: Loc.Get("pkg.follows_tooltip"));

            // Out of line with the project, the version is the project's to say: restoring it comes first, as the note
            // above the details offers.
            if (package.State == FolderState.NeedsRestore)
            {
                EditorGUI.Note(paper, "pm_d_ver_first", Loc.Get("pkg.version_restore_first"));
                return;
            }

            EditorGUI.Row(paper, "pm_d_ver_latest", Loc.Get("pkg.latest"), () => DrawUpdateStatus(paper, manager, package, status));

            if (package.State != FolderState.Missing) DrawVersionPicker(paper, manager, package, status, busy);
        }, EditorIcons.Tag);
    }

    // The version, and the exact id it resolved to when that tells something more (a commit).
    private static string InstalledText(InstalledPackage package)
    {
        string resolved = ShortResolved(package.Resolved);
        if (package.Version.Length == 0) return resolved;
        return resolved.Length == 0 || resolved == package.Version ? package.Version : $"{package.Version}  -  {resolved}";
    }

    // Whether a package's files were changed isn't known: being looked for, or not looked for, and why.
    private static (string Icon, Color Color, string Text) UnknownChanges(PackageManager manager, InstalledPackage package)
        => package.InstalledHash == null ? (EditorIcons.CircleQuestion, EditorTheme.Ink300, Loc.Get("pkg.changes_unknown"))
            : ChangesStopped(manager.Block) ? (EditorIcons.CirclePause, EditorTheme.Ink300, Loc.Get("pkg.changes_not_checked"))
            : (EditorIcons.Clock, EditorTheme.Ink300, Loc.Get("pkg.checking_changes"));

    private static string FollowsText(InstalledPackage package) => package.Pin switch
    {
        null => Loc.Get("pkg.follows_default"),
        { } r when RepositoryLocator.IsCommitHash(r) => Loc.Get("pkg.follows_commit", new { commit = r[..Math.Min(7, r.Length)] }),
        { } r when PackageVersion.TryParse(r, out _) => Loc.Get("pkg.follows_tag", new { tag = r }),
        { } r => Loc.Get("pkg.follows_branch", new { branch = r }),
    };

    private static void DrawUpdateStatus(Paper paper, PackageManager manager, InstalledPackage package, PackageStatus status)
    {
        (string icon, Color color, string text, string? tooltip) = status switch
        {
            // Rate limited: the time it lifts is said here, since the Retry button can't be used before then.
            { UpdateCheckError: { } error, RetryAfter: { } until } when until > DateTimeOffset.Now
                => (CheckFailedIcon, CheckFailedColor, Loc.Get("pkg.check_limited", new { time = until.ToLocalTime().ToString("t") }), error),
            { UpdateCheckError: { } error } => (CheckFailedIcon, CheckFailedColor, Loc.Get("pkg.update_check_failed"), error),
            { LastChecked: null } when manager.IsCheckingForUpdates => (EditorIcons.Clock, EditorTheme.Ink300, Loc.Get("pkg.checking_updates"), (string?)null),
            { LastChecked: null } => (EditorIcons.Clock, EditorTheme.Ink300, Loc.Get("pkg.not_checked"), null),
            { UpdateAvailable: true } when FollowsBranch(package) => (EditorIcons.CircleArrowUp, UpdateColor, Loc.Get("pkg.update_available_commit"), null),
            { UpdateAvailable: true } => (EditorIcons.CircleArrowUp, UpdateColor, Loc.Get("pkg.update_available", new { version = UpdateTarget(package, status) }), null),
            _ => (EditorIcons.CircleCheck, EditorTheme.Green400,
                status.LatestVersion is { } latest ? Loc.Get("pkg.up_to_date_latest", new { version = latest }) : Loc.Get("pkg.up_to_date"), null),
        };

        using (paper.Row("pm_d_upd").Height(UnitValue.Auto).Gap(8).Enter())
        {
            ElementBuilder label = paper.Box("pm_d_upd_t").Width(UnitValue.StretchOne).Height(UnitValue.Auto).MinHeight(Origami.Current.Metrics.RowHeight)
                .Text($"{icon}  {text}", EditorTheme.DefaultFont!).TextColor(color).FontSize(EditorTheme.FontSizeSmall)
                .Wrap(TextWrapMode.Wrap).Alignment(TextAlignment.MiddleLeft);
            if (tooltip != null) label.Tooltip(tooltip); else label.IsNotInteractable();

            if (status.UpdateCheckError != null || status.LastChecked == null)
            {
                // Asking again before GitHub's limit lifts only fails the same way.
                bool limited = status.RetryAfter is { } until && until > DateTimeOffset.Now;
                using (paper.Box("pm_d_upd_retry_w").Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                    Origami.Button(paper, "pm_d_upd_retry", status.UpdateCheckError != null ? Loc.Get("pkg.retry") : Loc.Get("pkg.check_now"),
                        () => Forget(manager.CheckForUpdatesAsync([package.Name])))
                        .Small().Ghost().Disabled(manager.IsCheckingForUpdates || limited)
                        .Tooltip(limited ? Loc.Get("pkg.retry_after", new { time = status.RetryAfter!.Value.ToLocalTime().ToString("t") })
                            : manager.IsCheckingForUpdates ? Loc.Get("pkg.checking_updates") : Loc.Get("pkg.check_now_tooltip"))
                        .Show();
            }
        }
    }

    private void DrawVersionPicker(Paper paper, PackageManager manager, InstalledPackage package, PackageStatus status, bool busy)
    {
        bool repo = IsRepository(package);
        string? current = repo ? package.Pin : package.Pin ?? (package.Version.Length > 0 ? package.Version : null);

        // Versions come with the update check; until then they are fetched for the picker alone.
        IReadOnlyList<string> available = status.AvailableVersions;
        bool loading = false;
        string? fetchError = null;
        if (available.Count == 0 && package.Spec.Length > 0)
        {
            // Asked for once the selection settles, so moving through the list doesn't spend requests.
            if (!_versionFetches.TryGetValue(package.Spec, out Task<IReadOnlyList<string>>? fetch) && Settled(package.Spec))
                _versionFetches[package.Spec] = fetch = Observed(FetchVersions(manager, package.Spec));
            if (fetch == null) loading = true;
            else if (fetch.IsCompletedSuccessfully) available = fetch.Result;
            else if (fetch.IsCompleted) fetchError = fetch.Exception?.GetBaseException().Message ?? "";
            else loading = true;
        }

        // Choices: newest first, with the default branch and a free-form ref for repository packages.
        var choices = new List<string>();
        if (repo) choices.Add(DefaultBranchChoice);
        choices.AddRange(available);
        if (current != null && !choices.Contains(current, StringComparer.OrdinalIgnoreCase)) choices.Insert(repo ? 1 : 0, current);
        if (repo) choices.Add(OtherRefChoice);
        if (choices.Count == 0) choices.Add(NoChoice);

        IReadOnlyList<ReleaseInfo> releases = ReleasesFor(package.Spec, out string? releaseProblem, Settled(package.Spec));
        string selfChoice = current ?? (repo ? DefaultBranchChoice : NoChoice);
        _versionChoice.TryGetValue(package.Spec, out string? picked);
        picked ??= selfChoice;
        int index = Math.Max(0, choices.FindIndex(c => c.Equals(picked, StringComparison.OrdinalIgnoreCase)));
        bool changed = picked != NoChoice && !picked.Equals(selfChoice, StringComparison.OrdinalIgnoreCase);

        EditorGUI.Row(paper, "pm_d_ver_pick", Loc.Get("pkg.change_version"), () =>
        {
            using (paper.Row("pm_d_ver_pick_r").Height(UnitValue.Auto).Gap(8).Enter())
            {
                using (paper.Box("pm_d_ver_dd_w").Width(UnitValue.StretchOne).Height(UnitValue.Auto).Enter())
                {
                    DropdownBuilder<int> dd = Origami.Dropdown(paper, "pm_d_ver_dd", index, i =>
                    {
                        string choice = choices[i];
                        if (choice == OtherRefChoice) PromptForRef(manager, package);
                        else if (choice != NoChoice) _versionChoice[package.Spec] = choice;
                    }, [.. choices.Select(c => ChoiceLabel(c, c != NoChoice && c.Equals(selfChoice, StringComparison.OrdinalIgnoreCase), ReleaseOf(releases, c)))]);
                    if (choices.Count > 12) dd.Searchable(Loc.Get("pkg.find_version"));
                    if (busy || loading) Origami.BeginReadOnly();
                    try { dd.Show(); }
                    finally { if (busy || loading) Origami.EndReadOnly(); }
                }

                using (paper.Box("pm_d_ver_go_w").Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                    Origami.Button(paper, "pm_d_ver_go", changed ? Loc.Get("pkg.switch_to", new { version = ButtonLabel(picked) })
                        : Loc.Get("pkg.install_version"), () =>
                    {
                        string? target = picked == DefaultBranchChoice ? null : picked;
                        _versionChoice.Remove(package.Spec);
                        ConfirmChangeVersion(manager, package, status, target);
                    }).Small().Primary().Disabled(busy || !changed)
                    .Tooltip(busy ? BusyTooltip(manager, package, busy)
                        : changed ? Loc.Get("pkg.install_version_tooltip", new { version = ButtonLabel(picked) })
                        : loading ? Loc.Get("pkg.loading_versions")
                        : fetchError != null ? Loc.Get("pkg.versions_failed")
                        : Loc.Get("pkg.pick_a_version")).Show();
            }
        });

        // Unchanged, the notes are those of the exact version installed, not of a range the pin may be.
        string? exact = package.Resolved is { Length: > 0 } resolved ? resolved : package.Version.Length > 0 ? package.Version : null;
        DrawReleaseNotes(paper, "pm_d_rel", releases, !changed && !repo && exact != null ? exact : picked, releaseProblem);

        if (loading)
            EditorGUI.Note(paper, "pm_d_ver_loading", Loc.Get("pkg.loading_versions"));
        else if (fetchError != null)
            using (paper.Row("pm_d_ver_err").Height(UnitValue.Auto).Padding(Origami.Current.Metrics.PaddingLarge, Origami.Current.Metrics.PaddingLarge, 2, 6).Gap(8).Enter())
            {
                paper.Box("pm_d_ver_err_t").Width(UnitValue.StretchOne).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne)
                    .Tooltip(fetchError.Length > 0 ? fetchError : Loc.Get("pkg.versions_failed"))
                    .Text($"{CheckFailedIcon}  {Loc.Get("pkg.versions_failed")}", EditorTheme.DefaultFont!).TextColor(CheckFailedColor)
                    .FontSize(EditorTheme.FontSizeSmall).Wrap(TextWrapMode.Wrap).Alignment(TextAlignment.MiddleLeft);
                using (paper.Box("pm_d_ver_err_w").Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                    Origami.Button(paper, "pm_d_ver_retry", Loc.Get("pkg.retry"), () => _versionFetches.Remove(package.Spec)).Small().Ghost().Show();
            }
        else if (available.Count == 0 && repo)
            EditorGUI.Note(paper, "pm_d_ver_notags", Loc.Get("pkg.no_tags"));
    }

    // A source that is switched off throws on lookup; the picker shows that as a failed fetch.
    internal static Task<IReadOnlyList<string>> FetchVersions(PackageManager manager, string spec)
    {
        try { return manager.VersionsAsync(spec); }
        catch (PackageException ex) { return Task.FromException<IReadOnlyList<string>>(ex); }
    }

    private static string ChoiceLabel(string choice, bool current, ReleaseInfo? release = null)
    {
        string label = choice switch
        {
            DefaultBranchChoice => Loc.Get("pkg.default_branch"),
            OtherRefChoice => Loc.Get("pkg.other_ref"),
            NoChoice => Loc.Get("pkg.no_version"),
            // Seven characters tell a commit apart, as everywhere else in the window.
            _ when RepositoryLocator.IsCommitHash(choice) => choice[..7],
            _ => choice,
        };
        if (release != null)
            label += release.IsTag ? Loc.Get("pkg.release_tag") : !release.Listed ? Loc.Get("pkg.release_unlisted") : release.PreRelease ? Loc.Get("pkg.release_prerelease") : "";
        return current ? Loc.Get("pkg.choice_current", new { label }) : label;
    }

    // Short enough for a button: "Switch to Default Branch".
    private static string ButtonLabel(string choice)
        => choice == DefaultBranchChoice ? Loc.Get("pkg.default_branch_short") : ChoiceLabel(choice, false);

    private void PromptForRef(PackageManager manager, InstalledPackage package)
        => TextPromptDialog.Open(Loc.Get("pkg.other_ref_title"), Loc.Get("pkg.other_ref_label"), package.Pin ?? "", "main, v2.0.0, 1a2b3c4...",
            text => RepositoryLocator.IsValidRef(text.Trim()) ? null : Loc.Get("pkg.other_ref_invalid"),
            Loc.Get("pkg.install_version"),
            text => ConfirmChangeVersion(manager, package, manager.StatusOf(package.Name), text.Trim()));

    private static void DrawInfoSection(Paper paper, FontFile font, PackageManager manager, InstalledPackage package)
    {
        EditorGUI.Group(paper, "pm_d_info", Loc.Get("pkg.section_details"), () =>
        {
            if (package.Author.Length > 0) InfoRow(paper, "pm_d_i_author", Loc.Get("pkg.author"), package.Author);
            if (package.License.Length > 0) InfoRow(paper, "pm_d_i_license", Loc.Get("pkg.license"), package.License);
            InfoRow(paper, "pm_d_i_src", Loc.Get("pkg.source"), SourceLabel(package));
            if (package.Spec.Length > 0) InfoRow(paper, "pm_d_i_spec", Loc.Get("pkg.spec"), package.Spec, mono: true);
            if (package.Origin != null) InfoRow(paper, "pm_d_i_origin", Loc.Get("pkg.copied_from"), OriginText(package), mono: true);
            if (package.AssetFolder != null)
                InfoRow(paper, "pm_d_i_folder", Loc.Get("pkg.folder"), FolderShown(package), mono: true, tooltip: Loc.Get("pkg.folder_outside_tooltip"));
        }, EditorIcons.CircleInfo);
    }

    private static string OriginText(InstalledPackage package)
    {
        string origin = package.Origin ?? "";
        if (package.OriginResolved is { Length: > 0 } resolved) return $"{origin}  -  {ShortResolved(resolved)}";
        return origin;
    }

    private void DrawDependencySection(Paper paper, FontFile font, PackageManager manager, InstalledPackage package)
    {
        IReadOnlyList<InstalledPackage> usedBy = manager.DependentsOf(package.Name);
        if (package.Dependencies.Count == 0 && package.AddedFor.Count == 0 && usedBy.Count == 0) return;

        EditorGUI.Group(paper, "pm_d_deps", Loc.Get("pkg.section_dependencies"), () =>
        {
            foreach ((string name, PackageDependency dependency) in package.Dependencies)
            {
                InstalledPackage? dep = manager.Find(name);
                string detail = dependency.Version is { Length: > 0 } version ? $"{dependency.Source}  {version}" : dependency.Source;
                DependencyRow(paper, $"pm_d_dep_{name}", dep?.Title ?? name, detail, dep != null && dep.State != FolderState.Missing, dep != null ? () => GoToInstalled(dep.Name) : null, font);
            }

            // A dependency lists who it was installed for, which is also who removing it would affect.
            foreach (string name in package.AddedFor)
            {
                InstalledPackage? owner = manager.Find(name);
                DependencyRow(paper, $"pm_d_for_{name}", owner?.Title ?? name, Loc.Get("pkg.added_for_row"), installed: null, owner != null ? () => GoToInstalled(owner.Name) : null, font);
            }

            if (usedBy.Count > 0)
            {
                if (package.Dependencies.Count + package.AddedFor.Count > 0) EditorGUI.Divider(paper, "pm_d_deps_div", 6f);
                foreach (InstalledPackage user in usedBy.DistinctBy(p => p.Name))
                    DependencyRow(paper, $"pm_d_used_{user.Name}", user.Title, Loc.Get("pkg.depends_on_this"), installed: null, () => GoToInstalled(user.Name), font);
            }
        }, EditorIcons.Sitemap);
    }

    // One dependency: what it is, what is asked for, whether the project has it, and a click through to it.
    private static void DependencyRow(Paper paper, string id, string title, string detail, bool? installed, Action? select, FontFile font)
    {
        OrigamiMetrics m = Origami.Current.Metrics;
        ElementBuilder row = paper.Row(id).Height(30).Padding(m.PaddingLarge, m.PaddingLarge, 0, 0).Gap(8)
            .Rounded(m.SmallRounding);
        if (select != null)
            row.Hovered.BackgroundColor(EditorTheme.Hover).End().Cursor(PaperCursor.Pointer).OnClick(_ => select()).Tooltip(Loc.Get("pkg.go_to_package"));

        using (row.Enter())
        {
            paper.Box($"{id}_t").Width(UnitValue.Auto).Height(30).IsNotInteractable()
                .Text(title, font).TextColor(EditorTheme.Ink500).FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft);
            paper.Box($"{id}_d").Width(UnitValue.StretchOne).Height(30).IsNotInteractable()
                .Text(detail, EditorTheme.FontMono ?? font).TextColor(EditorTheme.Ink300).FontSize(EditorTheme.FontSizeSmall - 1f)
                .Alignment(TextAlignment.MiddleLeft).TextTruncate();
            if (installed is { } has)
                Pill(paper, $"{id}_s", has ? Loc.Get("pkg.dep_installed") : Loc.Get("pkg.dep_missing"),
                    has ? EditorTheme.Green400 : EditorTheme.Amber400, font);
            if (select != null)
                paper.Box($"{id}_go").Width(12).Height(30).IsNotInteractable()
                    .Icon(paper, EditorIcons.ChevronRight_I, EditorTheme.Ink300, size: 9f);
        }
    }

    internal static void InfoRow(Paper paper, string id, string label, string value, bool mono = false, string? tooltip = null)
        => EditorGUI.Row(paper, id, label, () => ValueText(paper, $"{id}_v", value, mono, tooltip: tooltip));

    private static void ValueText(Paper paper, string id, string text, bool mono = false, Color? color = null, string? tooltip = null)
    {
        FontFile font = mono ? EditorTheme.FontMono ?? EditorTheme.DefaultFont! : EditorTheme.DefaultFont!;
        ElementBuilder box = paper.Box(id).Width(UnitValue.Auto).Height(UnitValue.Auto).MinHeight(Origami.Current.Metrics.RowHeight)
            .Text(text, font).TextColor(color ?? EditorTheme.Ink500).FontSize(EditorTheme.FontSizeSmall)
            .Wrap(TextWrapMode.Wrap).Alignment(TextAlignment.MiddleLeft);
        if (tooltip != null) box.Tooltip(tooltip); else box.IsNotInteractable();
    }

    private static void CopyToClipboard(Paper paper, string text)
    {
        paper.SetClipboard(text);
        Toasts.Show(Loc.Get("pkg.copied"), text, ToastType.Info, 2f);
    }

    private static void RevealInProject(InstalledPackage package)
    {
        if (package.AssetFolder == null || EditorApplication.Instance is not { } app) return;
        app.OpenPanel<ProjectPanel>().NavigateTo(package.AssetFolder);
    }

    private static void ExportCopy(PackageManager manager, InstalledPackage package, Action? then = null)
        => EditorApplication.OpenFileDialog(FileDialogMode.SelectFolder, folder =>
        {
            if (string.IsNullOrEmpty(folder)) return;
            PackageOperation export = manager.ExportCopy(package.Name, folder);
            if (then != null)
                export.Completion.ContinueWith(_ =>
                {
                    if (export.State == PackageOperationState.Succeeded) EditorApplication.RunOnMainThread(then);
                }, TaskScheduler.Default);
        });

    // ================================================================
    //  Confirmations: anything that loses work says so before doing it
    // ================================================================

    // Where kept files go, as the user would find it from the project folder.
    private static string BackupFolder(PackageManager manager)
        => Path.GetRelativePath(manager.Project.RootPath, manager.BackupRoot).Replace('\\', '/');

    // A package others need is never removed: the first try says who needs it, the next goes to the top of that chain.
    private void RequestRemove(PackageManager manager, InstalledPackage package)
    {
        IReadOnlyList<InstalledPackage> dependents = manager.DependentsOf(package.Name);
        if (dependents.Count == 0)
        {
            _removeRefused = null;
            ConfirmRemove(manager, package);
            return;
        }

        IReadOnlyList<InstalledPackage> top = manager.TopLevelDependentsOf(package.Name);
        InstalledPackage owner = top.Count > 0 ? top[0] : dependents[0];
        void ShowOwner()
        {
            _removeRefused = null;
            // Through the filter and any collapsed group, so the row is there to show.
            GoToInstalled(owner.Name);
        }

        if (package.Name.Equals(_removeRefused, StringComparison.OrdinalIgnoreCase))
        {
            ShowOwner();
            return;
        }
        _removeRefused = package.Name;
        PackageDialogs.Confirm(Loc.Get("pkg.remove_needed_title", new { name = package.Title }),
            Loc.Get("pkg.remove_needed_body", new { name = package.Title, list = string.Join(", ", dependents.Select(d => d.Title)), top = owner.Title }),
            [], Loc.Get("pkg.remove_needed_show", new { top = owner.Title }), danger: false, ShowOwner);
    }

    private static void ConfirmRemove(PackageManager manager, InstalledPackage package)
    {
        PackageStatus status = manager.StatusOf(package.Name);
        string folder = FolderShown(package);
        string body = package switch
        {
            { State: FolderState.Missing } => Loc.Get("pkg.remove_missing_body"),
            { State: FolderState.Unlisted } => Loc.Get("pkg.remove_orphan_body", new { folder }),
            { IsLocalCopy: true } => Loc.Get("pkg.remove_local_copy_body", new { folder }),
            { Source: PackageSource.Local } => Loc.Get("pkg.remove_local_body", new { folder }),
            _ => Loc.Get("pkg.remove_github_body", new { folder }),
        };

        var notes = new List<string>();
        var info = new List<string>();
        bool unsaved = UnsavedScripts(package).Count > 0;
        bool hasEdits = package.Source == PackageSource.Remote && package.State != FolderState.Missing
            && (package.State == FolderState.Modified || package.Editable && status.Modified == null || unsaved);
        if (package.State is not (FolderState.Invalid or FolderState.Missing) && (package.Source == PackageSource.Local || hasEdits))
            info.Add(Loc.Get("pkg.remove_keeps_backup", new { folder = BackupFolder(manager) }));
        AddUnsavedNote(info, package);

        // The safer way out, where there is one: keep an unlisted package as the project's own, keep edits by owning
        // the package, keep using a copied package by putting the original back, or keep the project's own work by exporting it.
        (string, Action)? alternative = package switch
        {
            { State: FolderState.Unlisted } => (Loc.Get("pkg.keep_as_local"), () => manager.KeepAsLocal(package.Name)),
            { IsLocalCopy: true } when package.State != FolderState.Missing && PackageManager.CanRevert(package) =>
                (Loc.Get("pkg.revert_instead"), () => ConfirmRevert(manager, package)),
            { Source: PackageSource.Local, IsLocalCopy: false } =>
                (Loc.Get("pkg.export_first"), () => WithScriptsSaved(package, () => ExportCopy(manager, package, then: () => ConfirmRemove(manager, package)))),
            _ when hasEdits => LocalCopyInstead(manager, package, info),
            _ => null,
        };

        PackageDialogs.Confirm(Loc.Get("pkg.remove_title", new { name = package.Title }), body, notes,
            Loc.Get("pkg.remove"), danger: true, () => WithScriptsSaved(package, () => manager.Remove(package.Name)), alternative: alternative, info: info);
    }

    // Owning the package keeps its edits, but that is a change for the whole project, so the dialog says what it means.
    private static (string, Action) LocalCopyInstead(PackageManager manager, InstalledPackage package, List<string> info)
    {
        info.Add(Loc.Get("pkg.local_copy_alt_note"));
        return (Loc.Get("pkg.make_local_copy_instead"), () => WithScriptsSaved(package, () => manager.MakeLocalCopy(package.Name)));
    }

    private static void ConfirmUpdate(PackageManager manager, InstalledPackage package, PackageStatus status, string? latest)
    {
        // A branch follows its newest commit; a pinned release moves to the newest release.
        ConfirmChangeVersion(manager, package, status, FollowsBranch(package) ? package.Pin : latest);
    }

    private static void ConfirmChangeVersion(PackageManager manager, InstalledPackage package, PackageStatus status, string? target)
    {
        // An unlocked package whose changes are not known yet is treated as changed: finding out after is too late.
        // So are scripts open on it with unsaved edits, which the new files would leave nowhere to save to.
        bool unsaved = UnsavedScripts(package).Count > 0;
        bool mayHaveEdits = package.Source == PackageSource.Remote && (package.State == FolderState.Modified || package.Editable && status.Modified == null || unsaved);
        if (!mayHaveEdits)
        {
            manager.ChangeVersion(package.Name, target);
            return;
        }

        var info = new List<string> { Loc.Get("pkg.update_keeps_backup", new { folder = BackupFolder(manager) }) };
        AddUnsavedNote(info, package);
        (string, Action) alternative = LocalCopyInstead(manager, package, info);
        PackageDialogs.Confirm(Loc.Get("pkg.update_modified_title", new { name = package.Title }),
            package.State == FolderState.Modified || unsaved ? Loc.Get("pkg.update_modified_body") : Loc.Get("pkg.update_maybe_modified_body"), [],
            Loc.Get("pkg.update_anyway"), danger: true,
            () => WithScriptsSaved(package, () => manager.ChangeVersion(package.Name, target, overwriteChanges: true)), alternative: alternative, info: info);
    }

    private static void ConfirmRevert(PackageManager manager, InstalledPackage package)
    {
        var info = new List<string> { Loc.Get("pkg.update_keeps_backup", new { folder = BackupFolder(manager) }) };
        AddUnsavedNote(info, package);
        PackageDialogs.Confirm(Loc.Get("pkg.revert_title", new { name = package.Title }),
            Loc.Get("pkg.revert_body", new { origin = OriginText(package) }), [],
            Loc.Get("pkg.revert"), danger: true, () => WithScriptsSaved(package, () => manager.RevertToOrigin(package.Name)), info: info);
    }

    /// <summary>The Make Local Copy confirmation for a GitHub package, from elsewhere in the editor (the Project panel's chip).</summary>
    internal static void MakeLocalCopy(InstalledPackage package)
    {
        if (PackageManager.Instance is { } manager && package.Source == PackageSource.Remote) ConfirmLocalCopy(manager, package);
    }

    private static void ConfirmLocalCopy(PackageManager manager, InstalledPackage package)
    {
        var info = new List<string>();
        AddUnsavedNote(info, package);
        PackageDialogs.Confirm(Loc.Get("pkg.local_copy_title", new { name = package.Title }), Loc.Get("pkg.local_copy_body"), [],
            Loc.Get("pkg.make_local_copy"), danger: false, () => WithScriptsSaved(package, () => manager.MakeLocalCopy(package.Name)), info: info);
    }
}
