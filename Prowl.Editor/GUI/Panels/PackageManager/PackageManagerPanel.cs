// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

using Prowl.Editor.Core;
using Prowl.Editor.Packages;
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

public sealed partial class PackageManagerPanel : DockPanel
{
    [MenuItem("Window/Package Manager", priority: 13)]
    static void OpenFromMenu() => EditorApplication.Instance?.TogglePanel<PackageManagerPanel>(1000, 640);

    public override string Title => Loc.Get("pkg.title");
    public override string Icon => EditorIcons.Cubes;

    private const float ToolbarH = 40f;
    private const float RowH = 46f;
    private const float RowGap = 2f;
    private const float GroupH = 28f;
    private const float GroupGap = 4f;
    private const float ListPad = 6f;
    private const float ListOptionsH = 26f + 2 * ListPad;

    // Below this the detail pane puts its buttons under the title instead of beside it.
    private const float NarrowDetail = 560f;

    // An update check talks to GitHub once or twice per package, and GitHub allows 60 anonymous calls an hour.
    private static readonly TimeSpan s_updateCheckInterval = TimeSpan.FromMinutes(30);
    private static DateTime s_lastUpdateCheck = DateTime.MinValue;
    private static Task? s_updateCheck;

    // GitHub is neutral so it reads as neither the accent (updates) nor NuGet's violet. Local is teal, between green
    // and blue, so it never reads as "fine" (green) or "warning" (amber).
    internal static Color GitHubColor => EditorTheme.Ink400;
    internal static Color NuGetColor => EditorTheme.Blue500;
    internal static Color LocalColor => Mix(EditorTheme.Green400, EditorTheme.Blue400);
    internal static Color UpdateColor => EditorTheme.AccentText;
    // A failed update check is the server's fault, not the package's: amber, with a glyph of its own.
    internal static Color CheckFailedColor => EditorTheme.Amber400;
    internal const string CheckFailedIcon = EditorIcons.CloudBolt;

    private static Color Mix(Color a, Color b) => Color.FromArgb((a.A + b.A) / 2, (a.R + b.R) / 2, (a.G + b.G) / 2, (a.B + b.B) / 2);

    private enum Scope { Project, Gallery }

    private enum Group { Repository, NuGet, Local, Default, DefaultNuGet }

    private Scope _scope;
    private string _filter = "";
    private string? _selected;
    private string? _removeRefused;
    private readonly HashSet<Group> _collapsed = [];
    private bool _showDependencies, _showDefaults;

    private bool _keyboard, _searchFocused, _listFocused, _focusSearch, _revealSelection;
    private int _detailId;

    // A dropdown list was open at the end of last frame, and has the keys.
    private bool _popupOpen;

    private float _bannerH;
    private float _galleryBannerH;

    private static string? s_reveal;

    /// <summary>Opens the package manager, or brings it into view if it is already open.</summary>
    public static void Show() => EditorApplication.Instance?.OpenPanel<PackageManagerPanel>(1000, 640);

    public static void Reveal(string packageName)
    {
        s_reveal = packageName;
        Show();
    }

    public override void OnGUI(Paper paper, float width, float height)
    {
        FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;

        if (PackageManager.Instance is not { } manager)
        {
            EditorGUI.EmptyState(paper, "pm_none", Loc.Get("pkg.no_project"), font);
            return;
        }

        Tick(manager);

        float listW = Math.Clamp(width * 0.36f, 230f, 380f);
        float bodyH = Math.Max(0f, height - ToolbarH - 1f);

        using (paper.Column("pm_root").Size(width, height).Clip().Enter())
        {
            // Keys go to the focused panel, as elsewhere in the editor, and an open menu has the arrow keys.
            _keyboard = EditorApplication.IsFocused(this) && !Modal.IsOpen && !ContextMenu.IsOpen && !ShortcutManager.IsRebinding;
            HandleShortcuts(paper, manager);

            DrawToolbar(paper, font, manager, width);
            EditorGUI.Divider(paper, "pm_tb_div");

            using (paper.Row("pm_body").Width(width).Height(bodyH).Clip().Enter())
            {
                using (paper.Column("pm_list").Width(listW).Height(bodyH).Clip().Enter())
                {
                    _listFocused = paper.IsParentFocusWithin;
                    if (_scope == Scope.Project) DrawInstalledList(paper, font, manager, listW, bodyH);
                    else DrawGalleryList(paper, font, manager, listW, bodyH);
                }

                paper.Box("pm_vdiv").Width(1).Height(bodyH).BackgroundColor(EditorTheme.BorderSoft).IsNotInteractable();

                float detailW = Math.Max(0f, width - listW - 1f);
                using (paper.Column("pm_detail").Width(detailW).Height(bodyH).Clip().Enter())
                {
                    _detailId = paper.CurrentParent.Data.ID;
                    if (_scope == Scope.Project) DrawInstalledDetail(paper, font, manager, detailW, bodyH);
                    else DrawGalleryDetail(paper, font, manager, detailW, bodyH);
                }
            }

        }

        _popupOpen = Origami.IsPopupOpen;
    }

    private void Tick(PackageManager manager)
    {
        DateTime now = DateTime.UtcNow;

        if (now - s_lastUpdateCheck > s_updateCheckInterval && !manager.IsCheckingForUpdates && manager.LoadError == null)
        {
            s_lastUpdateCheck = now;
            Forget(s_updateCheck = manager.CheckForUpdatesAsync(unattended: true));
        }
        if (s_updateCheck is null or { IsCompleted: true }) EditorPackageHost.OfferCoreUpdates(manager);

        if (_pendingSelect is { } installed)
        {
            _pendingSelect = null;
            // Only steer the window when the user is still looking at the list the package lands in.
            if (_scope == Scope.Project)
            {
                InstalledPackage? package = manager.Find(installed);
                if (!Matches(package, _filter)) _filter = "";
                if (package != null)
                {
                    _collapsed.Remove(GroupOf(manager, package));
                    Unhide(manager, package);
                }
                _selected = installed;
                _revealSelection = true;
            }
        }

        if (s_reveal is { } name)
        {
            s_reveal = null;
            GoToInstalled(name);
        }
    }

    private static void CheckForUpdatesNow(PackageManager manager)
    {
        s_lastUpdateCheck = DateTime.UtcNow;
        CheckAndReport(manager, null);
    }

    // The editor's own clock format, as the console and undo history show it.
    internal static string ClockTime(DateTime time) => time.ToLocalTime().ToString("T", CultureInfo.CurrentCulture);

    // A check the user asked for says how it went, since nothing on the window changes when it finds nothing.
    internal static void CheckAndReport(PackageManager manager, IReadOnlyCollection<string>? names)
    {
        Task check = manager.CheckForUpdatesAsync(names);
        Forget(check);
        check.ContinueWith(t =>
        {
            if (t.IsFaulted || t.IsCanceled) return;
            var checkedNow = manager.Packages.Where(p => names == null || names.Contains(p.Name, StringComparer.OrdinalIgnoreCase))
                .Select(p => (Package: p, Status: manager.StatusOf(p.Name))).Where(x => x.Status.LastChecked != null).ToList();
            List<string> failures = [.. checkedNow.Where(x => x.Status.UpdateCheckError != null).Select(x => $"{x.Package.Title}: {x.Status.UpdateCheckError}")];
            int updates = checkedNow.Count(x => OffersUpdate(x.Package, x.Status));
            string time = ClockTime(DateTime.UtcNow);

            string title = Loc.Get("pkg.check_title");
            string body;
            ToastType type;
            if (failures.Count > 0)
            {
                body = Loc.GetPlural("pkg.check_failed_count", failures.Count) + "\n" + string.Join("\n", failures.Distinct());
                type = ToastType.Warning;
            }
            else if (updates > 0)
            {
                body = Loc.GetPlural("pkg.updates_count", updates);
                type = ToastType.Info;
            }
            else
            {
                body = Loc.Get("pkg.no_update_found");
                type = ToastType.Success;
            }
            body += "\n" + Loc.Get("pkg.checked_at", new { time });

            Runtime.Debug.Log($"[Packages] {title}: {body.Replace("\n", " ")}");
            EditorApplication.RunOnMainThread(() => Toasts.Show(title, body, type, failures.Count > 0 ? 8f : 4f));
        }, TaskScheduler.Default);
    }

    private static readonly TimedCache<bool> s_exists = new(TimeSpan.FromSeconds(1), p => System.IO.File.Exists(p) || System.IO.Directory.Exists(p));

    internal static bool Exists(string path) => s_exists.Get(path);

    // A task whose failure is shown another way, or not at all: its exception is read so it never reaches the crash reporter.
    internal static T Observed<T>(T task) where T : Task
    {
        task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        return task;
    }

    private static void Forget(Task task)
        => task.ContinueWith(t => Runtime.Debug.LogWarning($"[Packages] {t.Exception?.GetBaseException().Message}"),
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);

    private static bool CanChange(PackageManager manager) => manager.Block == PackageBlock.None;

    internal static bool ChangesStopped(PackageBlock block) => block == PackageBlock.Unreadable;

    internal static string BlockIcon(PackageBlock block) => block == PackageBlock.None ? EditorIcons.Cubes : EditorIcons.CircleXmark;

    internal static Color BlockColor(PackageBlock block) => block == PackageBlock.None ? EditorTheme.Ink300 : EditorTheme.Red400;

    // An update is offered only for a package in line with the project: one to restore or keep first would have
    // what the project asks for written over.
    internal static bool OffersUpdate(InstalledPackage package, PackageStatus status)
        => status.UpdateAvailable && package.State is FolderState.Ok or FolderState.Modified
            && package is not { SourceScheme: "prowl", Pin: not null };

    // The details' Update button: to the newest release, or for a package following a branch (which a repository
    // without tags has no release for), to that branch's newest commit.
    internal static bool ShowsUpdateButton(InstalledPackage package, PackageStatus status)
        => OffersUpdate(package, status) && (FollowsBranch(package) || status.LatestVersion != null);

    private void HandleShortcuts(Paper paper, PackageManager manager)
    {
        if (!_keyboard || _popupOpen) return;

        if (ShortcutManager.IsPressed("PackageManager/Find")) _focusSearch = true;
        if (ShortcutManager.IsPressed("PackageManager/CheckForUpdates") && !manager.IsCheckingForUpdates) CheckForUpdatesNow(manager);

        // As the header does, a local package (the project's own work) is not removed from a key press.
        if (_scope == Scope.Project && _selected != null && manager.Find(_selected) is { } package && IsShown(manager, package)
            && manager.OperationFor(package.Name) == null
            && !(package.Source == PackageSource.Local && !package.IsLocalCopy)
            && CanChange(manager) && ShortcutManager.IsPressed("PackageManager/Remove"))
            RequestRemove(manager, package);
    }

    private bool Navigate(Paper paper, IReadOnlyList<string> ids, ref string? selected)
    {
        if (!_keyboard || _popupOpen || ids.Count == 0) return false;
        // In the details, Home and End scroll them, and a stray arrow should not switch to another package.
        // Asked here, as the list is drawn before the details and a value kept from them would be a frame old.
        if (_detailId != 0 && paper.IsElementFocusWithin(_detailId)) return false;
        // Another text input (a dropdown's search, say) owns the arrows.
        if (paper.WantsCaptureKeyboard && !_searchFocused) return false;

        string? current = selected;
        int index = -1;
        for (int i = 0; i < ids.Count; i++)
            if (ids[i].Equals(current, StringComparison.OrdinalIgnoreCase)) { index = i; break; }

        int next = index;
        if (paper.IsKeyPressedOrRepeating(PaperKey.Down)) next = index < 0 ? 0 : Math.Min(ids.Count - 1, index + 1);
        else if (paper.IsKeyPressedOrRepeating(PaperKey.Up)) next = index < 0 ? 0 : Math.Max(0, index - 1);
        else if (!paper.WantsCaptureKeyboard && paper.IsKeyPressed(PaperKey.Home)) next = 0;
        else if (!paper.WantsCaptureKeyboard && paper.IsKeyPressed(PaperKey.End)) next = ids.Count - 1;
        if (next == index || next < 0) return false;

        selected = ids[next];
        return true;
    }

    private void DrawToolbar(Paper paper, FontFile font, PackageManager manager, float width)
    {
        float searchW = Math.Clamp(width - 560f, 120f, 240f);

        using (paper.Row("pm_tb").Width(width).Height(ToolbarH).Padding(10, 10, 0, 0).Gap(8).Enter())
        {
            Origami.Button(paper, "pm_add", Loc.Get("pkg.add"), () => OpenAddMenu(paper, manager))
                .Primary().Small().Margin(0, UnitValue.StretchOne).TrailingIcon(EditorIcons.ChevronDown)
                .Disabled(!CanChange(manager))
                .Tooltip(CanChange(manager) ? Loc.Get("pkg.add_tooltip") : BlockedTooltip()).Show();

            List<string> catalogs = CatalogSchemes();
            if (_scope == Scope.Gallery && catalogs.Count == 0) _scope = Scope.Project;
            if (_scope == Scope.Gallery && !catalogs.Contains(_galleryScheme, StringComparer.OrdinalIgnoreCase)) SelectGalleryScheme(catalogs[0]);
            int tab = _scope == Scope.Project ? 0 : 1 + catalogs.FindIndex(c => c.Equals(_galleryScheme, StringComparison.OrdinalIgnoreCase));
            using (paper.Box("pm_scope_wrap").Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(4, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
            {
                ButtonGroupBuilder group = Origami.ButtonGroup(paper, "pm_scope", tab, i =>
                    {
                        if (i == 0) SetScope(Scope.Project);
                        else
                        {
                            SelectGalleryScheme(catalogs[i - 1]);
                            SetScope(Scope.Gallery);
                        }
                    })
                    .Height(26)
                    .Item(Loc.Get("pkg.scope_project"), EditorIcons.Cubes, Loc.Get("pkg.scope_project_tooltip"));
                foreach (string scheme in catalogs)
                    group = group.Item(SchemeLabel(scheme), scheme == DefaultScheme ? EditorIcons.BoxOpen : EditorIcons.Globe,
                        scheme == DefaultScheme ? Loc.Get("pkg.scope_default_tooltip") : Loc.Get("pkg.scope_source_tooltip", new { source = SchemeLabel(scheme) }));
                group.Show();
            }

            paper.Box("pm_tb_sp").Width(UnitValue.StretchOne).Height(1).IsNotInteractable();

            string find = ShortcutManager.GetDisplayString(ShortcutManager.GetBinding("PackageManager/Find"));
            string placeholder = _scope == Scope.Project ? Loc.Get("pkg.filter_placeholder", new { shortcut = find })
                : _galleryScheme == "nuget" ? Loc.Get("pkg.gallery_placeholder", new { shortcut = find })
                : BrowsingDefaults ? Loc.Get("pkg.gallery_placeholder_default", new { shortcut = find })
                : Loc.Get("pkg.gallery_placeholder_source", new { source = SchemeLabel(_galleryScheme), shortcut = find });
            using (paper.Row("pm_search_wrap").Width(searchW).Height(26).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
            {
                if (_scope == Scope.Project)
                    Origami.SearchField(paper, "pm_filter", _filter, v => _filter = v, placeholder).Width(searchW).Height(26).AutoFocus(_focusSearch).Show();
                else
                    Origami.SearchField(paper, "pm_gallery_q", _galleryQuery, SetGalleryQuery, placeholder).Width(searchW).Height(26).AutoFocus(_focusSearch).Show();
                _searchFocused = paper.IsParentFocusWithin;

                // Escape empties the box first, and only then lets go of it.
                if (_searchFocused && paper.IsKeyPressed(PaperKey.Escape))
                {
                    if (_scope == Scope.Project && _filter.Length > 0) _filter = "";
                    else if (_scope == Scope.Gallery && _galleryQuery.Length > 0) SetGalleryQuery("");
                    else paper.ClearFocus();
                }
            }
            _focusSearch = false;

            bool checking = manager.IsCheckingForUpdates;
            string refreshKey = ShortcutManager.GetDisplayString(ShortcutManager.GetBinding("PackageManager/CheckForUpdates"));
            Origami.IconButton(paper, "pm_refresh", EditorIcons.ArrowsRotate, () => CheckForUpdatesNow(manager))
                .Height(26).Margin(0, UnitValue.StretchOne).Ghost().Loading(checking).Disabled(checking)
                .Tooltip(checking ? Loc.Get("pkg.checking_updates") : $"{Loc.Get("pkg.check_updates")}  ({refreshKey})").Show();

            EditorGUI.ToolbarIconBtn(paper, "pm_more", EditorIcons.EllipsisVertical, Loc.Get("pkg.more_actions"), () => OpenMoreMenu(paper, manager));
        }
    }

    private void SetScope(Scope scope)
    {
        if (_scope == scope) return;
        _scope = scope;
        if (scope == Scope.Gallery) _focusSearch = true;
    }

    private void OpenAddMenu(Paper paper, PackageManager manager)
        => Origami.ContextMenu((float)paper.PointerPos.X, (float)paper.PointerPos.Y, menu =>
        {
            menu.Item(Loc.Get("pkg.add_github"), () => AddFromAddress(manager), icon: EditorIcons.CodeBranch);
            if (CatalogSchemes().Count > 0)
                menu.Item(Loc.Get("pkg.add_nuget"), () => SetScope(Scope.Gallery), icon: EditorIcons.Globe);
            menu.Item(Loc.Get("pkg.add_disk"), () => AddFromDisk(manager), icon: EditorIcons.HardDrive);
            menu.Separator();
            menu.Item(Loc.Get("pkg.create_new"), () => CreatePackage(manager), icon: EditorIcons.FolderPlus);
        });

    private static string SchemeLabel(string scheme)
        => PackageSources.Descriptors.FirstOrDefault(d => d.Scheme.Equals(scheme, StringComparison.OrdinalIgnoreCase))?.Name ?? BuiltInLabel(scheme);

    internal static string BuiltInLabel(string scheme) => scheme.ToLowerInvariant() switch
    {
        "git" => Loc.Get("pkg.source_git"),
        "github" => Loc.Get("pkg.source_github"),
        "nuget" => Loc.Get("pkg.source_nuget"),
        "folder" => Loc.Get("pkg.source_folder"),
        "zip" => Loc.Get("pkg.source_zip"),
        DefaultScheme => Loc.Get("pkg.source_default"),
        _ => scheme,
    };

    private void OpenMoreMenu(Paper paper, PackageManager manager)
    {
        // Looked up once on opening: the menu is built again every frame it is open.
        string packagesFolder = manager.Project!.PackagesPath;
        bool hasManifest = System.IO.File.Exists(manager.ManifestPath), hasFolder = System.IO.Directory.Exists(packagesFolder), hasBackups = System.IO.Directory.Exists(manager.BackupRoot);
        Origami.ContextMenu((float)paper.PointerPos.X, (float)paper.PointerPos.Y, menu =>
        {
            bool toRestore = manager.Packages.Any(p => (p.State is FolderState.NeedsRestore or FolderState.Missing) && manager.OperationFor(p.Name) == null);
            MenuItem(menu, Loc.Get("pkg.restore_all"), () => manager.RestoreMissing(null), EditorIcons.Download,
                !CanChange(manager) ? BlockedTooltip() : !toRestore ? Loc.Get("pkg.nothing_to_restore") : null);
            IReadOnlyList<string> removed = manager.RemovedDefaults();
            if (removed.Count > 0)
                MenuItem(menu, Loc.Get("pkg.restore_defaults"), () => manager.RestoreDefaults(), EditorIcons.CircleArrowUp,
                    !CanChange(manager) ? BlockedTooltip() : null);
            MenuItem(menu, Loc.Get("pkg.check_updates"), () => CheckForUpdatesNow(manager), EditorIcons.ArrowsRotate,
                manager.IsCheckingForUpdates ? Loc.Get("pkg.checking_updates") : null,
                ShortcutManager.GetDisplayString(ShortcutManager.GetBinding("PackageManager/CheckForUpdates")));
            menu.Separator();
            MenuItem(menu, Loc.Get("pkg.open_manifest"), () => EditorUtils.OpenFile(manager.ManifestPath), EditorIcons.FileCode,
                hasManifest ? null : Loc.Get("pkg.no_manifest_yet"));
            MenuItem(menu, Loc.Get("pkg.show_folder"), () => EditorUtils.OpenFileSystemPath(packagesFolder), EditorIcons.FolderOpen,
                hasFolder ? null : Loc.Get("pkg.no_folder_yet"));
            MenuItem(menu, Loc.Get("pkg.show_backups"), () => EditorUtils.OpenFileSystemPath(manager.BackupRoot), EditorIcons.BoxArchive,
                hasBackups ? null : Loc.Get("pkg.no_backups_yet"));
        });
    }

    // A menu item, disabled when there is a reason why, which it says on hover as a disabled button does.
    private static void MenuItem(ContextBuilder menu, string label, Action act, string icon, string? disabledWhy, string shortcut = "")
        => menu.Item(label, act, enabled: disabledWhy == null, icon: icon, shortcut: shortcut, tooltip: disabledWhy ?? "");

    private void AddFromAddress(PackageManager manager) => AddFromAddressDialog.Open(manager, SelectWhenDone, SwitchFromDialog(manager));

    private void CreatePackage(PackageManager manager) => CreatePackageDialog.Open(manager, SelectWhenDone);

    private void AddFromDisk(PackageManager manager)
        => EditorApplication.OpenFileDialog(FileDialogMode.SelectFolder, folder =>
        {
            if (string.IsNullOrEmpty(folder)) return;
            PackageOperation op = manager.AddFromDisk(folder);
            SelectWhenDone(op);
        });

    // Selects whatever package the operation installed, once it has. Operations finish on a worker thread, so the
    // name waits for the next frame.
    private void SelectWhenDone(PackageOperation op)
        => op.Completion.ContinueWith(_ =>
        {
            if (op.State == PackageOperationState.Succeeded && op.InstalledName is { } name) _pendingSelect = name;
        }, TaskScheduler.Default);

    private volatile string? _pendingSelect;

    private static readonly Group[] s_groupOrder = [Group.Repository, Group.Local, Group.NuGet, Group.Default, Group.DefaultNuGet];

    // An unlisted package still has the marker of the source it came from, so it stays in that source's group.
    private static Group GroupOf(PackageManager manager, InstalledPackage package)
        => package.Source == PackageSource.Local ? Group.Local : package.SourceScheme switch
        {
            "nuget" => OnlyForDefaults(manager, package, 0) ? Group.DefaultNuGet : Group.NuGet,
            "prowl" => Group.Default,
            _ => Group.Repository,
        };

    private static bool OnlyForDefaults(PackageManager manager, InstalledPackage package, int depth)
        => package.AddedFor.Count > 0 && depth < 16 && package.AddedFor.All(n => manager.Find(n) is { Source: PackageSource.Remote } by
            && (by.SourceScheme == "prowl" || by.SourceScheme == "nuget" && OnlyForDefaults(manager, by, depth + 1)));

    internal static (string Icon, Color Color) ProblemGlyph(InstalledPackage package) => package.ProblemLevel switch
    {
        ProblemLevel.Info => (EditorIcons.CircleInfo, EditorTheme.Ink300),
        ProblemLevel.Warning => (EditorIcons.TriangleExclamation, EditorTheme.Amber400),
        _ => (EditorIcons.CircleXmark, EditorTheme.Red400),
    };

    private static string BusyTip(PackageOperation? op, bool busy) => !busy ? "" : Loc.Get(op != null ? "pkg.busy_op" : "pkg.busy_load");

    private static string BlockedTooltip() => Loc.Get("pkg.blocked_by_load_error");

    private static bool Matches(InstalledPackage? package, string filter)
    {
        if (package == null || string.IsNullOrWhiteSpace(filter)) return true;
        string q = filter.Trim();
        return package.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
            || package.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
            || package.Description.Contains(q, StringComparison.OrdinalIgnoreCase)
            || package.Author.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private bool IsShown(PackageManager manager, InstalledPackage package)
        => Matches(package, _filter) && !IsHidden(manager, package) && !_collapsed.Contains(GroupOf(manager, package));

    private static bool IsDefault(PackageManager manager, InstalledPackage package) => GroupOf(manager, package) is Group.Default or Group.DefaultNuGet;

    // A broken package is never hidden, so a missing dependency can't break the build out of sight.
    private bool IsHidden(PackageManager manager, InstalledPackage package)
        => !(package.Problem != null && package.ProblemLevel == ProblemLevel.Error)
            && (!_showDependencies && package.AddedFor.Count > 0 || !_showDefaults && IsDefault(manager, package));

    private void Unhide(PackageManager manager, InstalledPackage package)
    {
        if (package.AddedFor.Count > 0) _showDependencies = true;
        if (IsDefault(manager, package)) _showDefaults = true;
    }

    private List<InstalledPackage> VisiblePackages(PackageManager manager)
        => [.. manager.Packages.Where(p => Matches(p, _filter) && !IsHidden(manager, p))
            .OrderBy(p => Array.IndexOf(s_groupOrder, GroupOf(manager, p))).ThenBy(p => p.Title, StringComparer.OrdinalIgnoreCase)];

    private void DrawInstalledList(Paper paper, FontFile font, PackageManager manager, float width, float height)
    {
        List<InstalledPackage> visible = VisiblePackages(manager);

        if (_selected != null && manager.Find(_selected) is { } current && IsHidden(manager, current)) _selected = null;
        if ((_selected == null || manager.Find(_selected) == null) && visible.Count > 0) _selected = visible[0].Name;

        // The notes' height is measured, so one that wraps never pushes the last rows out of reach.
        int toRestore = manager.Packages.Count(p => p.Source == PackageSource.Remote && p.State is FolderState.NeedsRestore or FolderState.Missing);
        bool manual = PackageManager.RestoreMode == RestoreOnOpenMode.Manual;
        bool restoreNote = toRestore > (manual ? 0 : 1) && manager.LoadError == null;
        if (manager.LoadError != null || restoreNote)
        {
            using (paper.Column("pm_banners").Height(UnitValue.Auto).Padding(0, 0, 8, 0).Gap(8)
                .OnPostLayout((_, rect) => _bannerH = (float)rect.Size.Y).Enter())
            {
                if (manager.LoadError is { } loadError) DrawLoadError(paper, manager, loadError);
                if (restoreNote)
                {
                    PackageOperation? restoring = manager.Operations.FirstOrDefault(o => !o.IsDone && o.Stepwise);
                    string text = manual ? Loc.GetPlural("pkg.need_restore_manual", toRestore) : Loc.GetPlural("pkg.need_restore", toRestore);
                    Callout(paper, "pm_restore_all", EditorIcons.TriangleExclamation, EditorTheme.Amber400, text, () =>
                    {
                        Origami.Button(paper, "pm_restore_all_b", Loc.Get("pkg.restore_all"), () => manager.RestoreMissing(null))
                            .Primary().Small().LeadingIcon(EditorIcons.Download).Disabled(restoring != null || !CanChange(manager)).Loading(restoring != null)
                            .Tooltip(BusyTip(restoring, restoring != null || !CanChange(manager))).Show();
                        if (restoring != null)
                            Origami.Button(paper, "pm_restore_all_x", Loc.Get("common.cancel"), restoring.Cancel).Small().Ghost()
                                .Disabled(!restoring.CanCancel).Tooltip(CancelTooltip(restoring)).Show();
                    });
                }
            }
            height = Math.Max(0f, height - _bannerH);
        }
        else _bannerH = 0f;

        if (manager.Packages.Count == 0)
        {
            if (manager.LoadError == null) DrawEmptyProject(paper, font, manager, width, height);
            return;
        }

        using (paper.Row("pm_list_opts").Height(ListOptionsH).Padding(ListPad, ListPad, ListPad, ListPad).Gap(6).Enter())
        {
            EditorGUI.ToolbarIconBtn(paper, "pm_show_deps", EditorIcons.Sitemap, Loc.Get("pkg.hide_dependencies"),
                () => _showDependencies = !_showDependencies, _showDependencies);
            EditorGUI.ToolbarIconBtn(paper, "pm_show_defaults", EditorIcons.Cubes, Loc.Get("pkg.hide_defaults"),
                () => _showDefaults = !_showDefaults, _showDefaults);
        }
        EditorGUI.Divider(paper, "pm_list_opts_div");
        height = Math.Max(0f, height - ListOptionsH - 1f);

        if (visible.Count == 0 && string.IsNullOrWhiteSpace(_filter))
        {
            DrawCenteredMessage(paper, "pm_allhidden", EditorIcons.EyeSlash, Loc.Get("pkg.all_hidden_title"), Loc.Get("pkg.all_hidden_body"), height,
                () => Origami.Button(paper, "pm_allhidden_show", Loc.Get("pkg.show_all"), () => _showDependencies = _showDefaults = true).Small().Outline().Show());
            return;
        }

        if (visible.Count == 0)
        {
            DrawCenteredMessage(paper, "pm_nomatch", EditorIcons.MagnifyingGlass, Loc.Get("pkg.no_match_title"),
                Loc.Get("pkg.no_match_body", new { query = _filter.Trim() }), height,
                () => Origami.Button(paper, "pm_nomatch_clear", Loc.Get("pkg.clear_filter"), () => _filter = "").Small().Outline().Show());
            return;
        }

        // Rows in the order they're drawn, with where each one sits, so the keyboard can bring the selection into view.
        var rows = new List<(string Name, float Top)>();
        float y = ListPad;
        foreach (Group source in s_groupOrder)
        {
            int count = visible.Count(p => GroupOf(manager, p) == source);
            if (count == 0) continue;
            y += GroupH + GroupGap;
            if (_collapsed.Contains(source)) continue;
            foreach (InstalledPackage package in visible.Where(p => GroupOf(manager, p) == source))
            {
                rows.Add((package.Name, y));
                y += RowH + RowGap;
            }
        }

        if (Navigate(paper, [.. rows.Select(r => r.Name)], ref _selected)) _revealSelection = true;
        if (_revealSelection)
        {
            _revealSelection = false;
            foreach ((string name, float top) in rows)
                if (name.Equals(_selected, StringComparison.OrdinalIgnoreCase))
                    Origami.ScrollIntoView("pm_list_scroll", top - ListPad, top + RowH + ListPad);
        }

        Origami.ScrollView(paper, "pm_list_scroll", width, height).Body(() =>
        {
            using (paper.Column("pm_list_rows").Height(UnitValue.Auto).Padding(ListPad, ListPad, ListPad, ListPad).Enter())
            {
                foreach (Group source in s_groupOrder)
                {
                    List<InstalledPackage> group = [.. visible.Where(p => GroupOf(manager, p) == source)];
                    if (group.Count == 0) continue;

                    DrawGroupHeader(paper, font, manager, source, group);
                    if (_collapsed.Contains(source)) continue;
                    foreach (InstalledPackage package in group)
                        DrawPackageRow(paper, font, manager, package);
                }
            }
        });
    }

    private static void DrawLoadError(Paper paper, PackageManager manager, string error)
        => Callout(paper, "pm_lerr", BlockIcon(manager.Block), BlockColor(manager.Block), error, () =>
            {
                if (manager.LoadErrorFile is { } file)
                {
                    bool gone = !Exists(file);
                    Origami.Button(paper, "pm_lerr_open", Loc.Get("pkg.open_file", new { file = System.IO.Path.GetFileName(file) }),
                            () => EditorUtils.OpenFileSystemPath(file))
                        .Small().Outline().Disabled(gone).Tooltip(gone ? Loc.Get("pkg.file_gone", new { file = System.IO.Path.GetFileName(file) }) : "").Show();
                }
                // Reading again is what picks up a file put right by hand; restoring then goes ahead on its own.
                Origami.Button(paper, "pm_lerr_reload", Loc.Get("pkg.reload"), manager.Reload).Small().Ghost().LeadingIcon(EditorIcons.ArrowsRotate).Show();
            });

    private void DrawGroupHeader(Paper paper, FontFile font, PackageManager manager, Group source, List<InstalledPackage> group)
    {
        bool collapsed = _collapsed.Contains(source);
        FontFile semi = EditorTheme.FontSemiBold ?? font;
        string id = $"pm_grp_{source}";

        using (paper.Row(id).Height(GroupH).Padding(6, 8, 0, 0).Gap(6).Margin(0, 0, GroupGap, 0)
            .Rounded(Origami.Current.Metrics.SmallRounding)
            .Hovered.BackgroundColor(EditorTheme.Hover).End()
            .Cursor(PaperCursor.Pointer)
            .Tooltip(collapsed ? Loc.Get("pkg.group_expand") : Loc.Get("pkg.group_collapse"))
            .OnClick(source, (s, _) => { if (!_collapsed.Remove(s)) _collapsed.Add(s); })
            .Enter())
        {
            paper.Box($"{id}_chev").Width(12).Height(GroupH).IsNotInteractable()
                .Icon(paper, collapsed ? EditorIcons.ChevronRight_I : EditorIcons.ChevronDown_I, EditorTheme.Ink300, size: 10f);
            paper.Box($"{id}_t").Width(UnitValue.Auto).Height(GroupH).IsNotInteractable()
                .Text(SourceGroupLabel(source, group).ToUpperInvariant(), semi).TextColor(EditorTheme.Ink400)
                .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft);
            Pill(paper, $"{id}_n", group.Count.ToString(CultureInfo.CurrentCulture), EditorTheme.Ink300, font);

            int updates = group.Count(p => OffersUpdate(p, manager.StatusOf(p.Name)));
            if (updates > 0)
            {
                paper.Box($"{id}_sp").Width(UnitValue.StretchOne).Height(1).IsNotInteractable();
                Pill(paper, $"{id}_u", $"{EditorIcons.CircleArrowUp} {Loc.GetPlural("pkg.updates_count", updates)}", UpdateColor, font);
            }
        }
    }

    private void DrawPackageRow(Paper paper, FontFile font, PackageManager manager, InstalledPackage package)
    {
        PackageStatus status = manager.StatusOf(package.Name);
        PackageOperation? op = manager.OperationFor(package.Name);
        string id = $"pm_row_{package.Name}";
        (string icon, Color color) = SourceGlyph(package);

        ListRow(paper, id, package.Name.Equals(_selected, StringComparison.OrdinalIgnoreCase), () => _selected = package.Name,
            () => { _selected = package.Name; OpenPackageMenu(paper, manager, package); },
            icon, color, SourceLabel(package), PackageIcons.OnDisk(package.Folder),
            package.Title, package.State == FolderState.Missing ? EditorTheme.Ink300 : EditorTheme.Ink500,
            package.Name, EditorTheme.FontMono ?? font, ShortVersion(package), () =>
        {
            using (paper.Row($"{id}_flags").Width(UnitValue.Auto).Height(14).Margin(UnitValue.StretchOne, 0, 0, 0).Gap(6).Enter())
            {
                if (op != null)
                {
                    using (paper.Box($"{id}_spin_w").Width(UnitValue.Auto).Height(14).Tooltip(OperationLine(op)).Enter())
                        Origami.Spinner(paper, $"{id}_spin").XS().Show();
                }
                else
                {
                    // A change that failed stays on the package until it is dismissed, not only in the status bar.
                    if (LastFailure(manager, package) is { } failure)
                        Flag(paper, $"{id}_f_fail", EditorIcons.CircleXmark, EditorTheme.Red400,
                            Loc.Get("pkg.op_failed", new { title = failure.Title, error = failure.Error ?? "" }));
                    else if (package.State == FolderState.Missing)
                        Flag(paper, $"{id}_f_miss", EditorIcons.TriangleExclamation, EditorTheme.Amber400, Loc.Get("pkg.flag_missing"));
                    else if (package.State is FolderState.NeedsRestore or FolderState.Unlisted)
                        Flag(paper, $"{id}_f_sync", EditorIcons.TriangleExclamation, EditorTheme.Amber400, OutOfLineText(package));
                    else if (package.Problem != null)
                    {
                        (string glyph, Color tint) = ProblemGlyph(package);
                        Flag(paper, $"{id}_f_err", glyph, tint, package.Problem);
                    }
                    if (OffersUpdate(package, status))
                        Flag(paper, $"{id}_f_up", EditorIcons.CircleArrowUp, UpdateColor, Loc.Get("pkg.flag_update", new { version = UpdateTarget(package, status) }));
                    else if (status.UpdateCheckError != null)
                        Flag(paper, $"{id}_f_chk", CheckFailedIcon, CheckFailedColor, Loc.Get("pkg.flag_check_failed", new { error = status.UpdateCheckError }));
                    if (package.State == FolderState.Modified)
                        Flag(paper, $"{id}_f_mod", EditorIcons.PenToSquare, EditorTheme.Amber400, Loc.Get("pkg.flag_modified"));
                    // Only a lock that isn't the usual for its kind is flagged: an editable repository package, a locked local one.
                    if (package.State is not (FolderState.Invalid or FolderState.Missing or FolderState.Unlisted) && package.IsLocked == (package.Source == PackageSource.Local))
                        Flag(paper, $"{id}_f_lock", package.IsLocked ? EditorIcons.Lock : EditorIcons.LockOpen,
                            package.IsLocked ? EditorTheme.Ink300 : EditableColor(package),
                            package.IsLocked ? Loc.Get("pkg.flag_locked")
                            : package.Source == PackageSource.Remote ? Loc.Get("pkg.flag_editable_github") : Loc.Get("pkg.flag_editable"));
                    if (package.EditorOnly)
                        Flag(paper, $"{id}_f_ed", EditorIcons.PenRuler, EditorTheme.Ink300, Loc.Get("pkg.flag_editor_only"));
                    if (package.AddedFor.Count > 0)
                        Flag(paper, $"{id}_f_for", EditorIcons.Sitemap, EditorTheme.Ink300, AddedForText(manager, package));
                }
            }
        });
    }

    private void ListRow(Paper paper, string id, bool selected, Action select, Action? menu, string icon, Color color, string? tooltip, string? image,
        string title, Color titleColor, string subtitle, FontFile subtitleFont, string version, Action flags)
    {
        FontFile font = EditorTheme.DefaultFont!;
        ElementBuilder row = paper.Row(id).Height(RowH).Padding(8, 10, 0, 0).Gap(10).Margin(0, 0, 0, RowGap)
            .Rounded(Origami.Current.Metrics.Rounding)
            .BackgroundColor(selected ? EditorTheme.Selected : Color.Transparent)
            .BorderColor(selected && _listFocused ? EditorTheme.WithAlpha(EditorTheme.AccentText, 150) : Color.Transparent).BorderWidth(1)
            .Hovered.BackgroundColor(selected ? EditorTheme.Selected : EditorTheme.Hover).End()
            .Cursor(PaperCursor.Pointer)
            .OnClick(_ => select());
        if (menu != null) row.OnRightClick(_ => menu());

        using (row.Enter())
        {
            Badge(paper, $"{id}_ic", icon, color, 28f, tooltip, image);

            using (paper.Column($"{id}_txt").Width(UnitValue.StretchOne).Height(UnitValue.Auto)
                .Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Gap(1).IsNotInteractable().Enter())
            {
                paper.Box($"{id}_t").Height(18).IsNotInteractable()
                    .Text(title, EditorTheme.FontSemiBold ?? font).TextColor(titleColor)
                    .FontSize(EditorTheme.FontSize).Alignment(TextAlignment.MiddleLeft).TextTruncate();
                paper.Box($"{id}_n").Height(15).IsNotInteractable()
                    .Text(subtitle, subtitleFont).TextColor(EditorTheme.Ink300)
                    .FontSize(EditorTheme.FontSizeSmall - 1f).Alignment(TextAlignment.MiddleLeft).TextTruncate();
            }

            using (paper.Column($"{id}_meta").Width(UnitValue.Auto).Height(UnitValue.Auto)
                .Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Gap(3).Enter())
            {
                if (version.Length > 0)
                    paper.Box($"{id}_v").Width(UnitValue.Auto).Height(16).Margin(UnitValue.StretchOne, 0, 0, 0).IsNotInteractable()
                        .Text(version, EditorTheme.FontMono ?? font).TextColor(EditorTheme.Ink400)
                        .FontSize(EditorTheme.FontSizeSmall - 1f).Alignment(TextAlignment.MiddleRight);
                flags();
            }
        }
    }

    private static bool TracksChanges(InstalledPackage package) => package.Source == PackageSource.Remote || package.IsLocalCopy;

    private static string OutOfLineText(InstalledPackage package)
        => package.Problem ?? Loc.Get(package.State == FolderState.Unlisted ? "pkg.unlisted_body" : "pkg.needs_restore_body");

    private static string AddedForText(PackageManager manager, InstalledPackage package)
        => Loc.Get("pkg.added_for", new { list = string.Join(", ", package.AddedFor.Select(n => manager.Find(n)?.Title ?? n)) });

    // Unlocked is the risky state for a downloaded package (its edits get replaced), and the normal one for your own.
    private static Color EditableColor(InstalledPackage package)
        => package.Source == PackageSource.Remote ? UnlockedGitHubColor : EditorTheme.Ink400;

    internal static Color UnlockedGitHubColor => Prowl.Editor.GUI.Registries.AssetTypeStyles.UnlockedGitHubPackage.Color;

    private void DrawEmptyProject(Paper paper, FontFile font, PackageManager manager, float width, float height)
        => DrawCenteredMessage(paper, "pm_empty", EditorIcons.Cubes, Loc.Get("pkg.empty_title"), Loc.Get("pkg.empty_body"), height, () =>
        {
            bool can = CanChange(manager);
            string why = can ? "" : BlockedTooltip();
            Origami.Button(paper, "pm_empty_gh", Loc.Get("pkg.add_github"), () => AddFromAddress(manager))
                .Small().Primary().LeadingIcon(EditorIcons.CodeBranch).Disabled(!can).Tooltip(why).Show();
            if (PackageSources.IsEnabled(_galleryScheme))
                Origami.Button(paper, "pm_empty_ng", Loc.Get("pkg.browse_nuget"), () => SetScope(Scope.Gallery))
                    .Small().Outline().LeadingIcon(EditorIcons.Globe).Show();
            Origami.Button(paper, "pm_empty_new", Loc.Get("pkg.create_new"), () => CreatePackage(manager))
                .Small().Ghost().LeadingIcon(EditorIcons.FolderPlus).Disabled(!can).Tooltip(why).Show();
        });

    // The last change to a package, when it failed and that wasn't dismissed. Dismissal is kept on the operation, so
    // closing and reopening the window doesn't bring a failure back.
    private static PackageOperation? LastFailure(PackageManager manager, InstalledPackage package)
        => manager.Operations.LastOrDefault(o => o.IsDone && o.IsFor(package.Name)) is { State: PackageOperationState.Failed, Dismissed: false } failed
            ? failed : null;

    private static IDisposable Centered(Paper paper, string id)
        => paper.Box(id).Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter();

    internal static string OperationLine(PackageOperation op)
        => op.State == PackageOperationState.Queued ? Loc.Get("pkg.op_waiting", new { title = op.Title })
            : string.IsNullOrEmpty(op.Status) ? op.Title : $"{op.Title}  -  {op.Status}";

    private static string Describe(PackageOperation operation)
    {
        var lines = new List<string>();
        if (operation.Error != null) lines.Add(operation.Error);
        lines.AddRange(operation.Warnings.Select(w => "- " + w));
        lines.AddRange(operation.Notes);
        return string.Join("\n\n", lines);
    }

    // Reading warnings or notes puts them away; a failure stays until it is dismissed or put right.
    private static void ShowOperationDetails(PackageOperation operation)
    {
        if (operation.State != PackageOperationState.Failed) operation.Dismissed = true;
        TextReport(operation.Title, Describe(operation));
    }

    private static void TextReport(string title, string text)
    {
        const float DialogW = 520f, BodyW = DialogW - 22f;
        int lines = text.Split('\n').Sum(l => 1 + l.Length / 72);
        float bodyH = Math.Clamp(lines * 18f + 8f, 40f, 360f);

        DialogModal? dialog = null;
        dialog = Origami.Dialog(title, paper =>
        {
            Origami.ScrollView(paper, "pm_rep_scroll", BodyW, bodyH).Body(() =>
            {
                using (paper.Column("pm_rep_body").Height(UnitValue.Auto).Padding(0, 10, 0, 0).Enter())
                    PackageDialogs.Paragraph(paper, "pm_rep_t", text, EditorTheme.Ink500);
            });
        }, DialogW);
        dialog.Button(Loc.Get("pkg.copy_text"), () =>
        {
            EditorApplication.Instance?.PaperInstance?.SetClipboard($"{title}\n\n{text}");
            Toasts.Show(Loc.Get("pkg.copied"), title, ToastType.Info, 2f);
        });
        // The console opens under no dialog.
        dialog.Button(Loc.Get("pkg.open_console"), () =>
        {
            Modal.Remove(dialog);
            EditorApplication.Instance?.OpenPanel<ConsolePanel>();
        });
        dialog.Button(Loc.Get("common.close"), () => Modal.Remove(dialog), OrigamiVariant.Primary);
        dialog.CloseOnEscape = true;
    }

    // A package the add dialog hands over is selected, so the switch is seen running.
    private static Action<InstalledPackage, string?> SwitchFromDialog(PackageManager manager)
        => (package, reference) =>
        {
            Reveal(package.Name);
            ConfirmChangeVersion(manager, package, manager.StatusOf(package.Name), reference);
        };

    // The repositories' group is "GitHub" while every package in it is from there, and "Git" once any isn't.
    private static string SourceGroupLabel(Group group, IEnumerable<InstalledPackage> packages) => group switch
    {
        Group.Repository => Loc.Get(packages.All(p => p.SourceScheme == "github") ? "pkg.source_github" : "pkg.source_git"),
        Group.Local => Loc.Get("pkg.source_local"),
        Group.Default => Loc.Get("pkg.group_default"),
        Group.DefaultNuGet => Loc.Get("pkg.group_default_nuget"),
        _ => Loc.Get("pkg.source_nuget"),
    };

    internal static string SourceLabel(InstalledPackage package) => package switch
    {
        // Installed from a source, but the project no longer lists it: neither the project's own nor a managed package.
        { State: FolderState.Unlisted } => Loc.Get("pkg.source_orphaned"),
        { Source: PackageSource.Remote, SourceScheme: "nuget" } => Loc.Get("pkg.source_nuget"),
        { Source: PackageSource.Remote, SourceScheme: "github" } => Loc.Get("pkg.source_github"),
        { Source: PackageSource.Remote, SourceScheme: "prowl" } => Loc.Get("pkg.source_default"),
        { Source: PackageSource.Remote } => Loc.Get("pkg.source_git"),
        { IsLocalCopy: true } => Loc.Get("pkg.source_local_copy"),
        _ => Loc.Get("pkg.source_local"),
    };

    private static (string Icon, Color Color) SourceGlyph(InstalledPackage package) => package switch
    {
        { Source: PackageSource.Remote, SourceScheme: "nuget" } => (EditorIcons.Cube, NuGetColor),
        { Source: PackageSource.Remote, SourceScheme: "prowl" } => (EditorIcons.Cubes, GitHubColor),
        { Source: PackageSource.Remote } => (EditorIcons.CodeBranch, GitHubColor),
        { IsLocalCopy: true } => (EditorIcons.CodeFork, LocalColor),
        _ => (EditorIcons.HardDrive, LocalColor),
    };

    private static void Badge(Paper paper, string id, string icon, Color color, float size, string? tooltip = null, string? image = null)
    {
        ElementBuilder badge = paper.Box(id).Width(size).Height(size).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne);
        if (PackageIcons.Get(image) is { } texture)
            badge.OnPostLayout((handle, rect) => paper.Draw(ref handle, (canvas, r) =>
                canvas.DrawImageRounded(texture, (float)r.Min.X, (float)r.Min.Y, (float)r.Size.X, (float)r.Size.Y, Origami.Current.Metrics.SmallRounding + 1f)));
        else
            badge.Rounded(Origami.Current.Metrics.SmallRounding + 1f)
                .BackgroundColor(EditorTheme.WithAlpha(color, 38)).BorderColor(EditorTheme.WithAlpha(color, 70)).BorderWidth(1)
                .Text(icon, EditorTheme.DefaultFont!).TextColor(color).FontSize(size * 0.46f).Alignment(TextAlignment.MiddleCenter);
        if (tooltip != null) badge.Tooltip(tooltip); else badge.IsNotInteractable();
    }

    private static string ShortVersion(InstalledPackage package)
    {
        if (package.State == FolderState.Missing) return Loc.Get("pkg.not_installed");
        if (!string.IsNullOrEmpty(package.Version)) return package.Version;
        return ShortResolved(package.Resolved) is { Length: > 0 } resolved ? resolved : "-";
    }

    internal static string ShortResolved(string? resolved)
        => RepositoryLocator.IsCommitHash(resolved) ? resolved![..7] : resolved ?? "";

    private static void Flag(Paper paper, string id, string icon, Color color, string tooltip)
        => paper.Box(id).Width(13).Height(14).Tooltip(tooltip)
            .Text(icon, EditorTheme.DefaultFont!).TextColor(color).FontSize(10.5f).Alignment(TextAlignment.MiddleCenter);

    internal static void Pill(Paper paper, string id, string text, Color color, FontFile font)
        => paper.Box(id).Width(UnitValue.Auto).Height(17).Padding(6, 6, 0, 0).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne)
            .Rounded(8.5f).BackgroundColor(EditorTheme.WithAlpha(color, 34)).IsNotInteractable()
            .Text(text, EditorTheme.FontSemiBold ?? font).TextColor(color).FontSize(EditorTheme.FontSizeSmall - 1.5f)
            .Alignment(TextAlignment.MiddleCenter);

    private static void DrawCenteredMessage(Paper paper, string id, string icon, string title, string body, float height, Action? actions)
    {
        FontFile font = EditorTheme.DefaultFont!;
        using (paper.Column(id).Height(height).Padding(24, 24, 0, 0).Enter())
        using (paper.Column($"{id}_c").Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Gap(8).Enter())
        {
            paper.Box($"{id}_i").Height(40).IsNotInteractable()
                .Text(icon, font).TextColor(EditorTheme.Ink300).FontSize(28f).Alignment(TextAlignment.MiddleCenter);
            paper.Box($"{id}_t").Height(20).IsNotInteractable()
                .Text(title, EditorTheme.FontSemiBold ?? font).TextColor(EditorTheme.Ink500)
                .FontSize(EditorTheme.FontSize).Alignment(TextAlignment.MiddleCenter);
            paper.Box($"{id}_b").Height(UnitValue.Auto).IsNotInteractable()
                .Text(body, font).TextColor(EditorTheme.Ink400).FontSize(EditorTheme.FontSizeSmall)
                .Wrap(TextWrapMode.Wrap).Alignment(TextAlignment.MiddleCenter);
            if (actions != null)
                using (paper.Column($"{id}_a").Height(UnitValue.Auto).Margin(UnitValue.StretchOne, UnitValue.StretchOne, 8, 0).Width(UnitValue.Auto).Gap(6).Enter())
                    actions();
        }
    }
}

/// <summary>A value per path, read again at most once per <c>ttl</c>: draw code asks every frame.</summary>
internal sealed class TimedCache<T>(TimeSpan ttl, Func<string, T> read)
{
    private readonly Dictionary<string, (T Value, DateTime At)> _entries = new(StringComparer.OrdinalIgnoreCase);

    public T Get(string key)
    {
        if (_entries.TryGetValue(key, out var known) && DateTime.UtcNow - known.At < ttl) return known.Value;
        T value = read(key);
        _entries[key] = (value, DateTime.UtcNow);
        return value;
    }
}
