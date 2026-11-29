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
    // The version picked in the detail pane's dropdown, per package, until it is installed or the package changes.
    private readonly Dictionary<string, string?> _versionChoice = new(StringComparer.OrdinalIgnoreCase);

    // A switch the user just flipped shows its new state while the change runs, rather than snapping back until it lands.
    private readonly Dictionary<string, (bool Value, PackageOperation Operation)> _pendingSwitch = new(StringComparer.OrdinalIgnoreCase);

    // NuGet versions fetched for the picker when the update check has not brought them yet.
    private readonly Dictionary<string, Task<IReadOnlyList<string>>> _nugetVersions = new(StringComparer.OrdinalIgnoreCase);

    // Stands for "follow the default branch" in a GitHub package's version list.
    private const string DefaultBranchChoice = "\u0000default";
    private const string OtherRefChoice = "\u0000other";
    // The picker's only item while a NuGet package with no version has none to offer (loading, or the fetch failed).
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
                if (package.IsMissing) DrawMissingCard(paper, manager, package, busy);
                else if (package.OutOfSync || package.Orphaned) DrawOutOfLineCard(paper, manager, package, busy);
                // A missing version is said where it matters, in the Version section, with the file and the picker.
                else if (package.Problem != null && !HasNoVersion(package))
                {
                    (string glyph, Color tint) = ProblemGlyph(package);
                    // A broken entry is fixed in its file, so the file is a click away: the manifest, or the package's own package.json.
                    string? descriptor = package is { Source: PackageSource.Local, Folder: { } folder } ? Path.Combine(folder, PackageDescriptor.FileName) : null;
                    string? file = package.Unusable && package.Source == PackageSource.GitHub ? manager.ManifestPath
                        : descriptor != null && File.Exists(descriptor) ? descriptor : null;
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
                if (package.Source != PackageSource.Local && !package.Unusable) DrawVersionSection(paper, font, manager, package, status, busy);

                // An orphan is neither the project's own nor managed, and an unusable entry can only be removed or fixed
                // in its file: their cards say what to do, and nothing else applies.
                if (!package.IsMissing && !package.Orphaned && !package.Unusable)
                {
                    if (package.IsSourcePackage) DrawEditingSection(paper, font, manager, package, status, busy);
                    else DrawNuGetScopeSection(paper, manager, package, busy);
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
                Badge(paper, "pm_d_badge", icon, color, 40f, SourceLabel(package));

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
            Origami.Button(paper, "pm_d_remove", Loc.Get("pkg.remove_ellipsis"), () => ConfirmRemove(manager, package))
                .Danger().Outline().Small().LeadingIcon(EditorIcons.Trash).Disabled(busy)
                .Tooltip(busy ? BusyTooltip(manager, package, busy)
                    : Loc.Get("pkg.remove_tooltip", new { shortcut = ShortcutManager.GetDisplayString(ShortcutManager.GetBinding("PackageManager/Remove")) })).Show();

        Origami.IconButton(paper, "pm_d_more", EditorIcons.EllipsisVertical, () => OpenPackageMenu(paper, manager, package, status, busy))
            .Small().Ghost().Tooltip(Loc.Get("pkg.more_actions")).Show();
    }

    // A GitHub package following a branch updates to the branch's newest commit, not to the newest tag.
    private static string UpdateTarget(InstalledPackage package, PackageStatus status)
        => FollowsBranch(package) ? Loc.Get("pkg.latest_commit") : status.LatestVersion ?? "";

    private static bool FollowsBranch(InstalledPackage package)
        => package is { Source: PackageSource.GitHub, GitHub: { } locator } && (locator.Ref == null || !PackageVersion.TryParse(locator.Ref, out _));

    // A NuGet package whose version can't be changed here: central package management sets it above the project. One
    // with no version anywhere the project owns gets one from the picker.
    private static bool IsCentrallyVersioned(InstalledPackage package) => package is { Source: PackageSource.NuGet, VersionSetAbove: true };

    // A NuGet package with no version the Package Manager can see, so nothing exact to copy or keep.
    private static bool HasNoVersion(InstalledPackage package) => package is { Source: PackageSource.NuGet, Version.Length: 0 };

    private void OpenPackageMenu(Paper paper, PackageManager manager, InstalledPackage package, PackageStatus status, bool busy)
        => Origami.ContextMenu((float)paper.PointerPos.X, (float)paper.PointerPos.Y, menu =>
        {
            menu.Title(package.Title);
            // An unusable entry has nothing to copy or export, and one that moved on elsewhere has no install to go back to.
            // A disabled item says why on hover, as a disabled button does.
            string busyTip = BusyTooltip(manager, package, busy);
            string missingTip = package.IsMissing ? Loc.Get("pkg.not_installed") : "";
            if (package.Source is PackageSource.GitHub or PackageSource.NuGet && !package.Unusable)
                menu.Item(Loc.Get("pkg.make_local_copy_ellipsis"), () => ConfirmLocalCopy(manager, package),
                    enabled: !busy && !package.IsMissing && !NoExactVersion(package), icon: EditorIcons.CodeFork,
                    tooltip: busy ? busyTip : package.IsMissing ? missingTip : NoExactVersion(package) ? CopyNeedsTip(manager, package) : "");
            if (package.Source == PackageSource.GitHub && !package.Unusable && !package.OutOfSync)
                menu.Item(Loc.Get("pkg.discard_changes_ellipsis"), () => ConfirmDiscard(manager, package), enabled: !busy && status.Modified == true, icon: EditorIcons.RotateLeft,
                    tooltip: busy ? busyTip : status.Modified switch { true => "", false => Loc.Get("pkg.no_changes_to_discard"), null => UnknownChanges(manager, package).Text });
            if (PackageManager.CanRevert(package))
                menu.Item(Loc.Get("pkg.revert_to_origin_ellipsis"), () => ConfirmRevert(manager, package), enabled: !busy, icon: EditorIcons.RotateLeft, tooltip: busyTip);
            if (package.IsSourcePackage && !package.Unusable)
                menu.Item(Loc.Get("pkg.export_copy"), () => ExportCopy(manager, package), enabled: !busy && !package.IsMissing, icon: EditorIcons.FileExport,
                    tooltip: busy ? busyTip : missingTip);
            if (package.IsSourcePackage && !package.Unusable)
                menu.Item(Loc.Get(package.InAssets ? "pkg.move_out_of_assets" : "pkg.move_into_assets"), () => MovePackage(package),
                    enabled: !busy && !package.IsMissing,
                    icon: package.InAssets ? EditorIcons.ArrowRightFromBracket : EditorIcons.ArrowRightToBracket,
                    tooltip: busy ? busyTip : package.IsMissing ? missingTip : Loc.Get(package.InAssets ? "pkg.move_out_of_assets_tooltip" : "pkg.move_into_assets_tooltip"));

            menu.Separator();
            if (package.AssetFolder != null)
                menu.Item(Loc.Get("pkg.reveal_in_project"), () => RevealInProject(package), enabled: !package.IsMissing, icon: EditorIcons.FolderOpen, tooltip: missingTip);
            if (package.Folder != null)
            {
                bool there = Directory.Exists(package.Folder);
                menu.Item(Loc.Get("pkg.show_in_explorer"), () => EditorUtils.OpenFileSystemPath(package.Folder), enabled: there, icon: EditorIcons.FolderTree,
                    tooltip: there ? "" : Loc.Get("pkg.not_installed"));
            }
            if (package.IsSourcePackage)
            {
                bool backups = Directory.Exists(manager.BackupRoot);
                menu.Item(Loc.Get("pkg.show_backups"), () => EditorUtils.OpenFileSystemPath(manager.BackupRoot), enabled: backups, icon: EditorIcons.BoxArchive,
                    tooltip: backups ? "" : Loc.Get("pkg.no_backups_yet"));
            }
            menu.Item(Loc.Get("pkg.copy_name"), () => CopyToClipboard(paper, package.Name), icon: EditorIcons.Copy);
            if (package.Source == PackageSource.GitHub && package.Spec.Length > 0)
                menu.Item(Loc.Get("pkg.copy_spec"), () => CopyToClipboard(paper, package.Spec), icon: EditorIcons.Link);

            if (package.Source == PackageSource.Local && !package.IsLocalCopy)
            {
                menu.Separator();
                menu.Item(Loc.Get("pkg.remove_ellipsis"), () => ConfirmRemove(manager, package), enabled: !busy, icon: EditorIcons.Trash, tooltip: busyTip);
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

    // Only a GitHub package can be missing: a local one is its folder.
    private static void DrawMissingCard(Paper paper, PackageManager manager, InstalledPackage package, bool busy)
        // Nothing on disk, so nothing to lose: restoring just this package needs no asking.
        => Callout(paper, "pm_d_missing", EditorIcons.TriangleExclamation, EditorTheme.Amber400, Loc.Get("pkg.missing_body"),
            () => Origami.Button(paper, "pm_d_restore", Loc.Get("pkg.restore"), () => manager.RestoreMissing(package.Name))
                .Primary().Small().LeadingIcon(EditorIcons.Download).Disabled(busy).Tooltip(BusyTooltip(manager, package, busy)).Show());

    // The project's files and this computer's disagree, as after a pull: one step puts them back in line.
    private static void DrawOutOfLineCard(Paper paper, PackageManager manager, InstalledPackage package, bool busy)
    {
        if (package.OutOfSync)
            Callout(paper, "pm_d_sync", EditorIcons.TriangleExclamation, EditorTheme.Amber400, package.Problem ?? "",
                () => Origami.Button(paper, "pm_d_sync_b", Loc.Get("pkg.restore"), () => ConfirmRestore(manager, [package], package.Name))
                    .Primary().Small().LeadingIcon(EditorIcons.Download).Disabled(busy).Tooltip(BusyTooltip(manager, package, busy)).Show());
        else
            Callout(paper, "pm_d_orphan", EditorIcons.TriangleExclamation, EditorTheme.Amber400, package.Problem ?? "", () =>
            {
                using (paper.Column("pm_d_orphan_a").Width(UnitValue.Auto).Height(UnitValue.Auto).Gap(6).Enter())
                {
                    // Most often a teammate removed it on purpose, so neither way is pushed.
                    Origami.Button(paper, "pm_d_orphan_add", Loc.Get("pkg.add_back"), () => manager.AddBack(package.Name))
                        .Outline().Small().LeadingIcon(EditorIcons.Plus).Disabled(busy)
                        .Tooltip(busy ? BusyTooltip(manager, package, busy) : Loc.Get("pkg.add_back_tooltip")).Show();
                    Origami.Button(paper, "pm_d_orphan_b", Loc.Get("pkg.remove_ellipsis"), () => ConfirmRemove(manager, package))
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
        if (package.GitHub is { WebUrl: { } page } locator)
            links.Add(("gh", EditorIcons.ArrowUpRightFromSquare, Loc.Get(locator.IsGitHub ? "pkg.view_on_github" : "pkg.open_repository"), () => EditorUtils.OpenUrl(page)));
        if (package.Source == PackageSource.NuGet)
            links.Add(("ng", EditorIcons.ArrowUpRightFromSquare, Loc.Get("pkg.view_on_nuget"), () => EditorUtils.OpenUrl(NuGetClient.GalleryUrl(package.Name, package.Version))));
        if (IsWebUrl(package.DocumentationUrl))
            links.Add(("doc", EditorIcons.Book, Loc.Get("pkg.documentation"), () => EditorUtils.OpenUrl(package.DocumentationUrl)));
        if (package.AssetFolder != null && !package.IsMissing)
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
            string body = (editable, package.Source) switch
            {
                (true, PackageSource.GitHub) => Loc.Get("pkg.editable_body_github"),
                (true, _) => Loc.Get("pkg.editable_body"),
                (false, PackageSource.GitHub) => Loc.Get("pkg.locked_body"),
                (false, _) => Loc.Get("pkg.locked_body_local"),
            };
            SwitchRow(paper, "pm_d_edit_sw", editable ? EditorIcons.LockOpen : EditorIcons.Lock, Loc.Get("pkg.allow_editing"), body,
                editable, v => SetEditable(manager, package, v), busy, font,
                onColor: package.Source == PackageSource.GitHub ? UnlockedGitHubColor : EditorTheme.Green400, disabledTip: BusyTooltip(manager, package, busy));
            EditorGUI.Note(paper, "pm_d_edit_shared", Loc.Get("pkg.editing_shared_hint"));

            // Editing a downloaded package in place is allowed, but the next update or restore puts its files back. The
            // Local Copy section is where to act on that, so this only says it.
            if (package.Editable && package.Source == PackageSource.GitHub)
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
                        // Out of line with the lock file, there is no install to go back to; its card offers Restore instead.
                        if (status.Modified == true && package.Source == PackageSource.GitHub && !package.OutOfSync)
                            Origami.Button(paper, "pm_d_edit_discard", Loc.Get("pkg.discard_changes_ellipsis"), () => ConfirmDiscard(manager, package))
                                .Small().Ghost().Disabled(busy).Tooltip(BusyTooltip(manager, package, busy)).Show();
                    }
                });
            }
        }, EditorIcons.PenToSquare);
    }

    private void DrawNuGetScopeSection(Paper paper, PackageManager manager, InstalledPackage package, bool busy)
    {
        EditorGUI.Group(paper, "pm_d_scope", Loc.Get("pkg.section_scope"), () =>
        {
            bool editorOnly = SwitchValue(package.Name, package.EditorOnly);
            SwitchRow(paper, "pm_d_scope_sw", EditorIcons.PenRuler, Loc.Get("pkg.editor_only_title"),
                editorOnly ? Loc.Get("pkg.editor_only_on") : Loc.Get("pkg.editor_only_off"),
                editorOnly, v => ConfirmEditorOnly(manager, package, v), busy || package.Version.Length == 0, EditorTheme.DefaultFont!,
                disabledTip: busy ? BusyTooltip(manager, package, busy) : package.Version.Length == 0 ? NeedsVersionTip(manager, package) : null);
        }, EditorIcons.Sitemap);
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
                { Source: PackageSource.NuGet } => (Loc.Get("pkg.copy_nuget_body"),
                    Loc.Get("pkg.make_local_copy_ellipsis"), EditorIcons.CodeFork, (Action)(() => ConfirmLocalCopy(manager, package))),
                _ => (Loc.Get("pkg.copy_github_body"),
                    Loc.Get("pkg.make_local_copy_ellipsis"), EditorIcons.CodeFork, (Action)(() => ConfirmLocalCopy(manager, package))),
            };
            // Copying needs one exact version: not none, nor a range or a floating one.
            bool cpm = NoExactVersion(package);

            OrigamiMetrics m = Origami.Current.Metrics;
            using (paper.Row("pm_d_copy_r").Height(UnitValue.Auto).Padding(m.PaddingLarge, m.PaddingLarge, 4, 8).Gap(12).Enter())
            {
                paper.Box("pm_d_copy_t").Width(UnitValue.StretchOne).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne)
                    .IsNotInteractable().Text(text, font).TextColor(EditorTheme.Ink400).FontSize(EditorTheme.FontSizeSmall)
                    .Wrap(TextWrapMode.Wrap).Alignment(TextAlignment.Left);
                using (paper.Box("pm_d_copy_a").Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                {
                    Origami.Button(paper, "pm_d_copy_b", label, act).Small().Outline().LeadingIcon(icon).Disabled(busy || cpm)
                        .Tooltip(busy ? BusyTooltip(manager, package, busy) : cpm ? CopyNeedsTip(manager, package) : "").Show();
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

    /// <summary>A package's folder as the project has it: Packages/&lt;name&gt;, or Assets/Packages/&lt;name&gt; when it's kept in Assets.</summary>
    internal static string FolderShown(InstalledPackage package)
        => package.InAssets ? $"Assets/{package.AssetFolder}" : package.AssetFolder ?? package.Name;

    /// <summary>
    /// Moves a package's folder into Assets/Packages, or out to the project's Packages folder, after saving its open
    /// scripts: a script open on a file that moves follows it, but unsaved edits are written first, where they were.
    /// </summary>
    internal static void MovePackage(InstalledPackage package)
    {
        if (PackageManager.Instance is not { } manager || manager.OperationFor(package.Name) != null) return;
        WithScriptsSaved(package, () => manager.MoveIntoAssets(package.Name, !package.InAssets));
    }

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
            bool cpm = IsCentrallyVersioned(package);
            bool unseen = HasNoVersion(package);
            string installed = package.IsMissing ? Loc.Get("pkg.not_installed")
                : unseen ? Loc.Get("pkg.version_cpm")
                : package.Commit is { Length: >= 7 } commit && package.Source == PackageSource.GitHub
                    ? (package.Version.Length > 0 ? $"{package.Version}  ·  {commit[..7]}" : commit[..7])
                    : package.Version;
            InfoRow(paper, "pm_d_ver_inst", Loc.Get("pkg.installed"), installed, mono: !unseen, tooltip: package.Commit);

            if (package.GitHub is { } locator)
                InfoRow(paper, "pm_d_ver_ref", Loc.Get("pkg.follows"), FollowsText(locator), tooltip: Loc.Get("pkg.follows_tooltip"));

            string? file = manager.NuGetVersions.CentralFile;
            if (unseen)
            {
                // No version it can see: as the row's flag says, it won't restore as it is. The file is a click away, and
                // one the project owns gets a version from the picker, said here as "below".
                (string glyph, Color tint) = ProblemGlyph(package);
                string open = file ?? manager.PropsPath;
                string text = cpm ? package.Problem ?? Loc.Get("pkg.cpm_note")
                    : file != null ? Loc.Get("pkg.no_version_below_file", new { file = CentralFileLabel(manager) })
                    : Loc.Get("pkg.no_version_below");
                Callout(paper, "pm_d_ver_cpm", glyph, tint, text, () => OpenFileButton(paper, "pm_d_ver_cpm_open", open));
                if (cpm)
                {
                    // The version to add there: the newest, said plainly.
                    LatestRow(paper, status);
                    return;
                }
            }
            // Set above the project, it's changed there: what's newest is still said, for raising it there.
            else if (cpm)
            {
                Callout(paper, "pm_d_ver_cpm", EditorIcons.CircleInfo, EditorTheme.Ink300, Loc.Get("pkg.cpm_note_above", new { file = CentralFileLabel(manager) }),
                    file != null ? () => OpenFileButton(paper, "pm_d_ver_cpm_open", file) : null);
                LatestRow(paper, status);
                return;
            }

            // Out of line with the project, the version is the project's to say: restoring it comes first, as the note
            // above the details offers. (An orphan has no Version section: it isn't the project's to version.)
            if (package.OutOfSync)
            {
                EditorGUI.Note(paper, "pm_d_ver_first", Loc.Get("pkg.version_restore_first"));
                return;
            }

            // With no version yet, or one that isn't exact (a range, a floating version), there is nothing to be up to
            // date with that the Package Manager can tell: what's newest is only said.
            if (NoExactVersion(package)) LatestRow(paper, status);
            else EditorGUI.Row(paper, "pm_d_ver_latest", Loc.Get("pkg.latest"), () => DrawUpdateStatus(paper, manager, package, status));

            if (!package.IsMissing) DrawVersionPicker(paper, manager, package, status, busy);
        }, EditorIcons.Tag);
    }

    // The newest release, said plainly for a version the Package Manager doesn't compare against.
    private static void LatestRow(Paper paper, PackageStatus status)
    {
        string latest = status.UpdateCheckError != null ? Loc.Get("pkg.update_check_failed") : status.LatestVersion ?? Loc.Get("pkg.not_checked");
        InfoRow(paper, "pm_d_ver_latest", Loc.Get("pkg.latest"), latest, mono: status is { UpdateCheckError: null, LatestVersion: not null }, tooltip: status.UpdateCheckError);
    }

    // Why something needing an exact version is off for a package with none: it's picked under Version, or set above the project.
    private static string NeedsVersionTip(PackageManager manager, InstalledPackage package)
        => package.VersionSetAbove ? Loc.Get("pkg.needs_version_above", new { file = CentralFileLabel(manager) }) : Loc.Get("pkg.needs_version_first");

    // A NuGet package without one exact version to copy: none, or a range, a floating version or a property.
    private static bool NoExactVersion(InstalledPackage package)
        => package.Source == PackageSource.NuGet && !PackageVersion.TryParse(package.Version, out _);

    private static string CopyNeedsTip(PackageManager manager, InstalledPackage package)
        => package.Version.Length > 0 ? Loc.Get("pkg.copy_not_exact", new { version = package.Version }) : NeedsVersionTip(manager, package);

    private static void OpenFileButton(Paper paper, string id, string file)
        => Origami.Button(paper, id, Loc.Get("pkg.open_file", new { file = Path.GetFileName(file) }), () => EditorUtils.OpenFileSystemPath(file))
            .Small().Outline().Show();

    /// <summary>Where the project's central NuGet versions are set, as a path from the project, for saying so.</summary>
    internal static string CentralFileLabel(PackageManager manager)
        => manager.NuGetVersions.CentralFile is { } file
            ? Path.GetRelativePath(Path.GetDirectoryName(manager.PropsPath)!, file).Replace('\\', '/')
            : NuGetPropsFile.CentralFileName;

    // Whether a package's files were changed isn't known: being looked for, or not looked for, and why.
    private static (string Icon, Color Color, string Text) UnknownChanges(PackageManager manager, InstalledPackage package)
        => package.InstalledHash == null ? (EditorIcons.CircleQuestion, EditorTheme.Ink300, Loc.Get("pkg.changes_unknown"))
            : !manager.OwnsPackages || ChangesStopped(manager.Block) ? (EditorIcons.CirclePause, EditorTheme.Ink300, Loc.Get("pkg.changes_not_checked"))
            : (EditorIcons.Clock, EditorTheme.Ink300, Loc.Get("pkg.checking_changes"));

    private static string FollowsText(GitHubLocator locator) => locator.Ref switch
    {
        null => Loc.Get("pkg.follows_default"),
        { } r when GitHubLocator.IsCommitHash(r) => Loc.Get("pkg.follows_commit", new { commit = r[..Math.Min(7, r.Length)] }),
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
        bool github = package.Source == PackageSource.GitHub;
        // A NuGet package with no version has none to mark as current: any one picked sets it.
        string? current = github ? package.GitHub?.Ref : package.Version is { Length: > 0 } version ? version : null;
        bool noVersion = !github && current == null;

        // A NuGet package's versions come with the update check; until then they are fetched for the picker alone.
        IReadOnlyList<string> available = status.AvailableVersions;
        bool loading = false;
        string? fetchError = null;
        if (!github && available.Count == 0)
        {
            if (!_nugetVersions.TryGetValue(package.Name, out Task<IReadOnlyList<string>>? fetch))
                _nugetVersions[package.Name] = fetch = manager.NuGetVersionsAsync(package.Name, CancellationToken.None);
            if (fetch.IsCompletedSuccessfully) available = fetch.Result;
            else if (fetch.IsCompleted) fetchError = fetch.Exception?.GetBaseException().Message ?? "";
            else loading = true;
        }

        // Choices: newest first, with the default branch and a free-form ref for GitHub packages.
        var choices = new List<string>();
        if (github) choices.Add(DefaultBranchChoice);
        choices.AddRange(available);
        if (current != null && !choices.Contains(current, StringComparer.OrdinalIgnoreCase)) choices.Insert(github ? 1 : 0, current);
        if (github) choices.Add(OtherRefChoice);
        if (choices.Count == 0) choices.Add(NoChoice);

        // With no version yet, the newest stable release is picked to start with, so one click sets it.
        string? startWith = !noVersion ? null
            : status.LatestVersion is { } latest && available.Contains(latest, StringComparer.OrdinalIgnoreCase) ? latest
            : PackageVersion.Latest(available) ?? available.FirstOrDefault();
        string selfChoice = current ?? (github ? DefaultBranchChoice : NoChoice);
        _versionChoice.TryGetValue(package.Name, out string? picked);
        picked ??= startWith ?? selfChoice;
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
                        else if (choice != NoChoice) _versionChoice[package.Name] = choice;
                    }, [.. choices.Select(c => ChoiceLabel(c, c != NoChoice && c.Equals(selfChoice, StringComparison.OrdinalIgnoreCase)))]);
                    if (choices.Count > 12) dd.Searchable(Loc.Get("pkg.find_version"));
                    if (busy || loading) Origami.BeginReadOnly();
                    try { dd.Show(); }
                    finally { if (busy || loading) Origami.EndReadOnly(); }
                }

                using (paper.Box("pm_d_ver_go_w").Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                    Origami.Button(paper, "pm_d_ver_go", changed ? Loc.Get(noVersion ? "pkg.use_version" : "pkg.switch_to", new { version = ButtonLabel(picked) })
                        : Loc.Get(noVersion ? "pkg.use" : "pkg.install_version"), () =>
                    {
                        string? target = picked == DefaultBranchChoice ? null : picked;
                        _versionChoice.Remove(package.Name);
                        ConfirmChangeVersion(manager, package, status, target);
                    }).Small().Primary().Disabled(busy || !changed)
                    .Tooltip(busy ? BusyTooltip(manager, package, busy)
                        : changed ? Loc.Get(noVersion ? "pkg.use_version_tooltip" : "pkg.install_version_tooltip", new { version = ButtonLabel(picked) })
                        : loading ? Loc.Get("pkg.loading_versions")
                        : fetchError != null ? Loc.Get("pkg.versions_failed")
                        : Loc.Get("pkg.pick_a_version")).Show();
            }
        });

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
                    Origami.Button(paper, "pm_d_ver_retry", Loc.Get("pkg.retry"), () => _nugetVersions.Remove(package.Name)).Small().Ghost().Show();
            }
        else if (available.Count == 0 && status.LastChecked != null && status.UpdateCheckError == null && github)
            EditorGUI.Note(paper, "pm_d_ver_notags", Loc.Get("pkg.no_tags"));
    }

    private static string ChoiceLabel(string choice, bool current)
    {
        string label = choice switch
        {
            DefaultBranchChoice => Loc.Get("pkg.default_branch"),
            OtherRefChoice => Loc.Get("pkg.other_ref"),
            NoChoice => Loc.Get("pkg.no_version"),
            // Seven characters tell a commit apart, as everywhere else in the window.
            _ when GitHubLocator.IsCommitHash(choice) => choice[..7],
            _ => choice,
        };
        return current ? Loc.Get("pkg.choice_current", new { label }) : label;
    }

    // Short enough for a button: "Switch to Default Branch".
    private static string ButtonLabel(string choice)
        => choice == DefaultBranchChoice ? Loc.Get("pkg.default_branch_short") : ChoiceLabel(choice, false);

    private void PromptForRef(PackageManager manager, InstalledPackage package)
        => TextPromptDialog.Open(Loc.Get("pkg.other_ref_title"), Loc.Get("pkg.other_ref_label"), package.GitHub?.Ref ?? "", "main, v2.0.0, 1a2b3c4…",
            text => GitHubLocator.IsValidRef(text.Trim()) ? null : Loc.Get("pkg.other_ref_invalid"),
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
                InfoRow(paper, "pm_d_i_folder", Loc.Get("pkg.folder"), FolderShown(package), mono: true,
                    tooltip: Loc.Get(package.InAssets ? "pkg.folder_in_assets_tooltip" : "pkg.folder_outside_tooltip"));
            // The reference is in Directory.Build.props; under central package management its version is where that is set.
            if (package.Source == PackageSource.NuGet)
                InfoRow(paper, "pm_d_i_props", Loc.Get("pkg.declared_in"), manager.NuGetVersions.CentralFile != null
                    ? $"Directory.Build.props, {CentralFileLabel(manager)}" : "Directory.Build.props", mono: true);
        }, EditorIcons.CircleInfo);
    }

    private static string OriginText(InstalledPackage package)
    {
        string origin = package.Origin ?? "";
        if (origin.StartsWith("nuget:", StringComparison.Ordinal)) return Loc.Get("pkg.origin_nuget", new { id = origin["nuget:".Length..] });
        if (package.OriginCommit is { Length: >= 7 } commit) return $"{origin}  ·  {commit[..7]}";
        return origin;
    }

    private void DrawDependencySection(Paper paper, FontFile font, PackageManager manager, InstalledPackage package)
    {
        IReadOnlyList<InstalledPackage> usedBy = manager.DependentsOf(package.Name);
        List<InstalledPackage> addedBy = package.Source == PackageSource.NuGet
            ? [.. manager.Packages.Where(p => p.IntroducedNuGet.Contains(package.Name, StringComparer.OrdinalIgnoreCase))]
            : [];
        if (package.Dependencies.Count == 0 && package.NuGetDependencies.Count == 0 && usedBy.Count == 0 && addedBy.Count == 0) return;

        EditorGUI.Group(paper, "pm_d_deps", Loc.Get("pkg.section_dependencies"), () =>
        {
            foreach ((string name, string spec) in package.Dependencies)
            {
                InstalledPackage? dep = manager.Find(name);
                DependencyRow(paper, $"pm_d_dep_{name}", dep?.Title ?? name, spec, dep is { IsMissing: false }, dep != null ? () => GoToInstalled(dep.Name) : null, font);
            }
            foreach ((string id, string version) in package.NuGetDependencies)
            {
                InstalledPackage? dep = manager.Find(id);
                DependencyRow(paper, $"pm_d_ndep_{id}", id, $"NuGet {version}", dep != null, dep != null ? () => GoToInstalled(dep.Name) : null, font);
            }

            if (usedBy.Count > 0 || addedBy.Count > 0)
            {
                if (package.Dependencies.Count + package.NuGetDependencies.Count > 0) EditorGUI.Divider(paper, "pm_d_deps_div", 6f);
                foreach (InstalledPackage user in usedBy.Concat(addedBy).DistinctBy(p => p.Name))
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

    private static void ConfirmRemove(PackageManager manager, InstalledPackage package)
    {
        PackageStatus status = manager.StatusOf(package.Name);
        string folder = FolderShown(package);
        string body = package switch
        {
            { IsMissing: true } => Loc.Get("pkg.remove_missing_body"),
            { Orphaned: true } => Loc.Get("pkg.remove_orphan_body", new { folder }),
            { IsLocalCopy: true } => Loc.Get("pkg.remove_local_copy_body", new { folder }),
            { Source: PackageSource.Local } => Loc.Get("pkg.remove_local_body", new { folder }),
            { Source: PackageSource.GitHub } => Loc.Get("pkg.remove_github_body", new { folder }),
            _ => Loc.Get("pkg.remove_nuget_body"),
        };

        var notes = new List<string>();
        var info = new List<string>();
        bool unsaved = UnsavedScripts(package).Count > 0;
        bool hasEdits = package.Source == PackageSource.GitHub && !package.IsMissing
            && (status.Modified == true || package.Editable && status.Modified == null || unsaved);
        if (package.IsSourcePackage && !package.IsMissing && (package.Source == PackageSource.Local || hasEdits))
            info.Add(Loc.Get("pkg.remove_keeps_backup", new { folder = BackupFolder(manager) }));
        AddUnsavedNote(info, package);

        IReadOnlyList<string> packages = manager.PackagesRemovedWith(package.Name);
        if (packages.Count > 0) notes.Add(Loc.Get("pkg.remove_takes_packages", new { list = string.Join(", ", packages.Select(n => manager.Find(n)?.Title ?? n)) }));

        IReadOnlyList<string> nuget = manager.NuGetRemovedWith(package.Name);
        if (nuget.Count > 0) notes.Add(Loc.Get("pkg.remove_takes_nuget", new { list = string.Join(", ", nuget) }));

        IReadOnlyList<InstalledPackage> dependents = manager.DependentsOf(package.Name);
        if (dependents.Count > 0) notes.Add(Loc.Get("pkg.remove_breaks", new { list = string.Join(", ", dependents.Select(d => d.Title)) }));

        // The safer way out, where there is one: keep edits by owning the package, keep using a copied package by
        // putting the original back, or keep the project's own work by exporting it.
        (string, Action)? alternative = package switch
        {
            { IsLocalCopy: true, IsMissing: false } when PackageManager.CanRevert(package) =>
                (Loc.Get("pkg.revert_instead"), () => ConfirmRevert(manager, package)),
            { Source: PackageSource.Local, IsLocalCopy: false, IsMissing: false, Orphaned: false } =>
                (Loc.Get("pkg.export_first"), () => WithScriptsSaved(package, () => ExportCopy(manager, package, then: () => ConfirmRemove(manager, package)))),
            _ when hasEdits => LocalCopyInstead(manager, package, info),
            _ => null,
        };

        PackageDialogs.Confirm(Loc.Get("pkg.remove_title", new { name = package.Title }), body, notes,
            Loc.Get("pkg.remove"), danger: true, () => WithScriptsSaved(package, () => manager.Remove(package.Name, packages, nuget)), alternative: alternative, info: info);
    }

    // A GitHub package that may hold edits: changed since it was installed, unlocked and not looked at yet, or with
    // scripts open on it that have unsaved changes.
    private static bool MayHaveEdits(PackageManager manager, InstalledPackage package)
    {
        PackageStatus status = manager.StatusOf(package.Name);
        return package.Source == PackageSource.GitHub && !package.IsMissing
            && (status.Modified == true || package.Editable && status.Modified == null || UnsavedScripts(package).Count > 0);
    }

    /// <summary>
    /// Restores <paramref name="packages"/> (just <paramref name="only"/>, when given). One whose folder is there and
    /// may hold edits is replaced, so that asks first, as an update does; the rest go ahead.
    /// </summary>
    private static void ConfirmRestore(PackageManager manager, IReadOnlyList<InstalledPackage> packages, string? only)
    {
        // Just the packages shown, by name: one that came to need restoring since, or was left out while it was busy,
        // isn't replaced unasked.
        List<string> shown = [.. packages.Select(p => p.Name)];
        List<InstalledPackage> atRisk = [.. packages.Where(p => p.OutOfSync && MayHaveEdits(manager, p))];
        if (atRisk.Count == 0)
        {
            manager.RestoreMissing(only, names: shown);
            return;
        }

        var info = new List<string> { Loc.Get(atRisk.Count > 1 ? "pkg.update_keeps_backup_many" : "pkg.update_keeps_backup", new { folder = BackupFolder(manager) }) };
        foreach (InstalledPackage package in atRisk) AddUnsavedNote(info, package);

        // Restoring them all, the others are the point: the way out of overwriting these restores just those, by
        // name, so none that came to need restoring meanwhile is restored unasked.
        List<InstalledPackage> rest = only == null ? [.. packages.Except(atRisk)] : [];
        (string, Action)? alternative;
        if (rest.Count > 0)
        {
            List<string> restNames = [.. rest.Select(p => p.Name)];
            info.Add(Loc.GetPlural("pkg.restore_others_note", rest.Count,
                new { names = string.Join(", ", rest.Select(p => p.Title)), risky = string.Join(", ", atRisk.Select(p => p.Title)) }));
            alternative = (Loc.GetPlural("pkg.restore_others", rest.Count, new { name = rest[0].Title }),
                () => manager.RestoreMissing(automatic: true, names: restNames));
        }
        else alternative = atRisk.Count == 1 ? LocalCopyInstead(manager, atRisk[0], info) : null;
        string title = only != null ? Loc.Get("pkg.restore_title", new { name = atRisk[0].Title }) : Loc.Get("pkg.restore_all_title");
        PackageDialogs.Confirm(title, Loc.Get("pkg.restore_modified_body", new { list = string.Join(", ", atRisk.Select(p => p.Title)) }), [],
            Loc.Get("pkg.restore_anyway"), danger: true, () => WithScriptsSaved(atRisk, () => manager.RestoreMissing(only, names: shown)), alternative: alternative, info: info);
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
        string? target = package is { Source: PackageSource.GitHub, GitHub: { } locator } && (locator.Ref == null || !PackageVersion.TryParse(locator.Ref, out _))
            ? locator.Ref
            : latest;
        ConfirmChangeVersion(manager, package, status, target);
    }

    private static void ConfirmChangeVersion(PackageManager manager, InstalledPackage package, PackageStatus status, string? target)
    {
        // An unlocked package whose changes are not known yet is treated as changed: finding out after is too late.
        // So are scripts open on it with unsaved edits, which the new files would leave nowhere to save to.
        bool unsaved = UnsavedScripts(package).Count > 0;
        bool mayHaveEdits = package.Source == PackageSource.GitHub && (status.Modified == true || package.Editable && status.Modified == null || unsaved);
        if (!mayHaveEdits)
        {
            if (package.Source == PackageSource.NuGet) manager.AddNuGet(package.Name, target, package.EditorOnly);
            else manager.ChangeVersion(package.Name, target);
            return;
        }

        var info = new List<string> { Loc.Get("pkg.update_keeps_backup", new { folder = BackupFolder(manager) }) };
        AddUnsavedNote(info, package);
        (string, Action) alternative = LocalCopyInstead(manager, package, info);
        PackageDialogs.Confirm(Loc.Get("pkg.update_modified_title", new { name = package.Title }),
            status.Modified == true || unsaved ? Loc.Get("pkg.update_modified_body") : Loc.Get("pkg.update_maybe_modified_body"), [],
            Loc.Get("pkg.update_anyway"), danger: true,
            () => WithScriptsSaved(package, () => manager.ChangeVersion(package.Name, target, overwriteChanges: true)), alternative: alternative, info: info);
    }

    private static void ConfirmDiscard(PackageManager manager, InstalledPackage package)
    {
        var info = new List<string> { Loc.Get("pkg.update_keeps_backup", new { folder = BackupFolder(manager) }) };
        AddUnsavedNote(info, package);
        PackageDialogs.Confirm(Loc.Get("pkg.discard_title", new { name = package.Title }), Loc.Get("pkg.discard_body"), [],
            Loc.Get("pkg.discard_changes"), danger: true, () => WithScriptsSaved(package, () => manager.DiscardChanges(package.Name)), info: info);
    }

    private static void ConfirmRevert(PackageManager manager, InstalledPackage package)
    {
        bool nuget = package.Origin?.StartsWith("nuget:", StringComparison.Ordinal) == true;
        var info = new List<string> { Loc.Get("pkg.update_keeps_backup", new { folder = BackupFolder(manager) }) };
        AddUnsavedNote(info, package);
        PackageDialogs.Confirm(Loc.Get("pkg.revert_title", new { name = package.Title }),
            Loc.Get(nuget ? "pkg.revert_nuget_body" : "pkg.revert_body", new { origin = OriginText(package) }), [],
            Loc.Get("pkg.revert"), danger: true, () => WithScriptsSaved(package, () => manager.RevertToOrigin(package.Name)), info: info);
    }

    private void ConfirmLocalCopy(PackageManager manager, InstalledPackage package)
    {
        if (package.Source == PackageSource.NuGet)
        {
            PackageDialogs.Confirm(Loc.Get("pkg.local_copy_title", new { name = package.Title }),
                Loc.Get("pkg.vendor_body", new { version = package.Version, folder = $"{PackageManager.InstallFolderName}/" }), [],
                Loc.Get("pkg.make_local_copy"), danger: false, () => SelectWhenDone(manager.MakeLocalCopyOfNuGet(package.Name)));
            return;
        }

        ConfirmGitHubLocalCopy(manager, package);
    }

    /// <summary>The Make Local Copy confirmation for a GitHub package, from elsewhere in the editor (the Project panel's chip).</summary>
    internal static void MakeLocalCopy(InstalledPackage package)
    {
        if (PackageManager.Instance is { } manager && package.Source == PackageSource.GitHub) ConfirmGitHubLocalCopy(manager, package);
    }

    private static void ConfirmGitHubLocalCopy(PackageManager manager, InstalledPackage package)
    {
        var info = new List<string>();
        AddUnsavedNote(info, package);
        PackageDialogs.Confirm(Loc.Get("pkg.local_copy_title", new { name = package.Title }), Loc.Get("pkg.local_copy_body"), [],
            Loc.Get("pkg.make_local_copy"), danger: false, () => WithScriptsSaved(package, () => manager.MakeLocalCopy(package.Name)), info: info);
    }

    // Making a package editor only stops runtime scripts that use it from compiling, so that direction asks first.
    private void ConfirmEditorOnly(PackageManager manager, InstalledPackage package, bool editorOnly)
    {
        if (!editorOnly)
        {
            FlipSwitch(package.Name, false, manager.SetNuGetEditorOnly(package.Name, false));
            return;
        }

        PackageDialogs.Confirm(Loc.Get("pkg.editor_only_confirm_title", new { name = package.Name }), Loc.Get("pkg.editor_only_confirm_body"), [],
            Loc.Get("pkg.editor_only_confirm"), danger: false, () => FlipSwitch(package.Name, true, manager.SetNuGetEditorOnly(package.Name, true)));
    }
}
