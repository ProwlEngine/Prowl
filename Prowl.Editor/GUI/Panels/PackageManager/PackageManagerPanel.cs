// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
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

/// <summary>
/// The Package Manager window. The left side lists the project's packages grouped by where they come from (or, in
/// the NuGet tab, search results from nuget.org); the right side shows the selected one with everything that can be
/// done to it. Every change goes through <see cref="PackageManager"/>, which runs one operation at a time in the
/// background, so the window only ever reads its state and queues work.
/// </summary>
public sealed partial class PackageManagerPanel : DockPanel
{
    [MenuItem("Window/Package Manager", priority: 50)]
    static void OpenFromMenu() => Show();

    public override string Title => Loc.Get("pkg.title");
    public override string Icon => EditorIcons.Cubes;

    private const float ToolbarH = 40f;
    private const float StatusH = 30f;
    private const float RowH = 46f;
    private const float RowGap = 2f;
    private const float GroupH = 28f;
    private const float GroupGap = 4f;
    private const float ListPad = 6f;

    // Below this the detail pane puts its buttons under the title instead of beside it.
    private const float NarrowDetail = 560f;

    // An update check talks to GitHub once or twice per package, and GitHub allows 60 anonymous calls an hour.
    private static readonly TimeSpan s_updateCheckInterval = TimeSpan.FromMinutes(30);
    private static DateTime s_lastUpdateCheck = DateTime.MinValue;

    // Where a package comes from, told by colour as well as by icon. GitHub is neutral so it reads as neither the
    // accent (updates) nor NuGet's violet.
    // Local packages are teal, between green and blue, so they never read as "fine" (green) or "warning" (amber).
    internal static Color GitHubColor => EditorTheme.Ink400;
    internal static Color NuGetColor => EditorTheme.Blue500;
    internal static Color LocalColor => Mix(EditorTheme.Green400, EditorTheme.Blue400);
    internal static Color LocalCopyColor => LocalColor;
    internal static Color UpdateColor => EditorTheme.AccentText;
    // A failed update check is worth a look, not an error in the package itself, and has a glyph of its own: the
    // server could not be asked, which is not the package's fault.
    internal static Color CheckFailedColor => EditorTheme.Amber400;
    internal const string CheckFailedIcon = EditorIcons.CloudBolt;

    private static Color Mix(Color a, Color b) => Color.FromArgb((a.A + b.A) / 2, (a.R + b.R) / 2, (a.G + b.G) / 2, (a.B + b.B) / 2);

    private enum Scope { Project, Gallery }

    // The list's groups: packages from a repository, from NuGet, and the project's own.
    private enum Group { Repository, NuGet, Local }

    private Scope _scope;
    private string _filter = "";
    private string? _selected;
    private string? _removeRefused;
    private readonly HashSet<Group> _collapsed = [];
    private DateTime _nextReload, _nextModifiedScan;

    // Keyboard: whether the window has the pointer or the focus, whether the search box or the list has the focus,
    // and a request to focus the search box (Ctrl+F, or switching to the gallery).
    private bool _keyboard, _pointerOver, _searchFocused, _listFocused, _focusSearch, _revealSelection;

    // A dropdown or popup was open at the end of last frame, and has the arrow keys.
    private bool _popupOpen;

    // The height the notes above the installed list took last frame.
    private float _bannerH;
    private float _galleryBannerH;

    private static string? s_reveal;

    /// <summary>Opens the window, or brings it forward when it is open already.</summary>
    public static void Show()
    {
        if (EditorApplication.Instance is not { } app) return;
        if (app.FindOpenPanel<PackageManagerPanel>() != null) app.OpenPanel<PackageManagerPanel>();
        else app.OpenPanelInstance(new PackageManagerPanel(), 1000, 640);
    }

    /// <summary>Opens the window with <paramref name="packageName"/> selected.</summary>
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
        float bodyH = Math.Max(0f, height - ToolbarH - StatusH - 2f);

        using (paper.Column("pm_root").Size(width, height).Clip().Enter())
        {
            // An open menu has the arrow keys, and Delete only acts on the list under the pointer, as elsewhere in the editor.
            _pointerOver = paper.IsParentHovered;
            _keyboard = (_pointerOver || paper.IsParentFocusWithin) && !Modal.IsOpen && !ContextMenu.IsOpen && !ShortcutManager.IsRebinding;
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
                    if (_scope == Scope.Project) DrawInstalledDetail(paper, font, manager, detailW, bodyH);
                    else DrawGalleryDetail(paper, font, manager, detailW, bodyH);
                }
            }

            EditorGUI.Divider(paper, "pm_st_div");
            DrawStatusBar(paper, font, manager, width);
        }

        _popupOpen = IsPopupOpen(paper);
    }

    // Whether a dropdown or other popup is open: Origami says so, or a backdrop or popover on the popup layers has the pointer.
    internal static bool IsPopupOpen(Paper paper)
    {
        if (Origami.IsPopupOpen) return true;
        for (ElementHandle e = paper.FindElementHandleByID(paper.HoveredElementId); e.IsValid; e = e.GetParentHandle())
            if (e.Data.Layer >= Origami.PopupLayer - 1) return true;
        return false;
    }

    // Housekeeping that keeps the window current without the user pressing anything.
    private void Tick(PackageManager manager)
    {
        DateTime now = DateTime.UtcNow;

        // Picks up a manifest changed by hand or by version control.
        if (now >= _nextReload && !manager.IsBusy)
        {
            _nextReload = now.AddSeconds(2);
            try { manager.ReloadIfChanged(); }
            catch (Exception e) { Runtime.Debug.LogWarning($"[Packages] {e.Message}"); }
        }

        // Cheap when nothing changed: files are only hashed again when their sizes or times moved.
        if (now >= _nextModifiedScan && !manager.IsBusy)
        {
            _nextModifiedScan = now.AddSeconds(5);
            Forget(manager.RefreshModifiedAsync());
        }

        if (now - s_lastUpdateCheck > s_updateCheckInterval && !manager.IsCheckingForUpdates && manager.LoadError == null)
        {
            s_lastUpdateCheck = now;
            Forget(manager.CheckForUpdatesAsync(unattended: true));
        }

        if (_pendingSelect is { } installed)
        {
            _pendingSelect = null;
            // Only steer the window when the user is still looking at the list the package lands in.
            if (_scope == Scope.Project)
            {
                InstalledPackage? package = manager.Find(installed);
                if (!Matches(package, _filter)) _filter = "";
                if (package != null) _collapsed.Remove(GroupOf(package));
                _selected = installed;
                _revealSelection = true;
            }
        }

        if (s_reveal is { } name)
        {
            s_reveal = null;
            _scope = Scope.Project;
            _filter = "";
            _selected = name;
            _collapsed.Clear();
            _revealSelection = true;
        }
    }

    private static void CheckForUpdatesNow(PackageManager manager)
    {
        s_lastUpdateCheck = DateTime.UtcNow;
        Forget(manager.CheckForUpdatesAsync());
    }

    private static readonly Dictionary<string, (bool Exists, DateTime At)> s_exists = new(StringComparer.OrdinalIgnoreCase);

    // Whether a file or folder is there, looked up at most once a second: draw code asks every frame.
    internal static bool Exists(string path)
    {
        if (s_exists.TryGetValue(path, out var known) && DateTime.UtcNow - known.At < TimeSpan.FromSeconds(1)) return known.Exists;
        bool exists = System.IO.File.Exists(path) || System.IO.Directory.Exists(path);
        s_exists[path] = (exists, DateTime.UtcNow);
        return exists;
    }

    // A task whose failure is shown another way, or not at all: its exception is read so it never reaches the crash reporter.
    internal static T Observed<T>(T task) where T : Task
    {
        task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        return task;
    }

    // Background work reports through the manager's state; a failure here has nowhere better to go than the log.
    private static void Forget(Task task)
        => task.ContinueWith(t => Runtime.Debug.LogWarning($"[Packages] {t.Exception?.GetBaseException().Message}"),
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);

    // Changes are refused while the package files couldn't be read: the list may be showing the wrong thing.
    private static bool CanChange(PackageManager manager) => manager.Block == PackageBlock.None;

    /// <summary>Whether package changes are stopped until something is put right, rather than only for a build.</summary>
    internal static bool ChangesStopped(PackageBlock block) => block == PackageBlock.Unreadable;

    /// <summary>
    /// Why a package's lock can't be changed now, as the Unlock buttons elsewhere in the editor say: a change to it is
    /// running, or package changes are paused or blocked. Null when it can.
    /// </summary>
    internal static string? LockChangeBlocked(InstalledPackage package)
    {
        PackageManager? manager = PackageManager.Instance;
        if (manager == null) return null;
        if (manager.OperationFor(package.Name) != null) return Loc.Get("pkg.busy_op");
        return CanChange(manager) ? null : BlockedShort(manager);
    }

    /// <summary>
    /// How a protected package file is labelled, by the Project panel's chip and the Script Editor alike: by the
    /// package's own lock, or by why package changes are stopped, when that is why.
    /// </summary>
    internal static (string Icon, string Label) ProtectionLabel(PackageBlock block) => ChangesStopped(block)
        ? (BlockIcon(block), Loc.Get("project.protected_chip"))
        : (EditorIcons.Lock, Loc.Get("project.locked_chip"));

    /// <summary>The glyph for why package changes are blocked, as the window and the status bar show it.</summary>
    internal static string BlockIcon(PackageBlock block) => block switch
    {
        PackageBlock.None => EditorIcons.Cubes,
        PackageBlock.Busy => EditorIcons.Clock,
        _ => EditorIcons.CircleXmark,
    };

    // A build is routine; a file that can't be read is not.
    internal static Color BlockColor(PackageBlock block) => block switch
    {
        PackageBlock.None or PackageBlock.Busy => EditorTheme.Ink300,
        _ => EditorTheme.Red400,
    };

    // An update is offered only for a package in line with the project: one to restore or keep first would have
    // what the project asks for written over.
    internal static bool OffersUpdate(InstalledPackage package, PackageStatus status)
        => status.UpdateAvailable && package.State is FolderState.Ok or FolderState.Modified;

    // The details' Update button: to the newest release, or for a package following a branch (which a repository
    // without tags has no release for), to that branch's newest commit.
    internal static bool ShowsUpdateButton(InstalledPackage package, PackageStatus status)
        => OffersUpdate(package, status) && (FollowsBranch(package) || status.LatestVersion != null);

    // ================================================================
    //  Keyboard
    // ================================================================

    private void HandleShortcuts(Paper paper, PackageManager manager)
    {
        if (!_keyboard || _popupOpen) return;

        if (ShortcutManager.IsPressed("PackageManager/Find")) _focusSearch = true;
        if (ShortcutManager.IsPressed("PackageManager/CheckForUpdates") && !manager.IsCheckingForUpdates) CheckForUpdatesNow(manager);

        // As the header does, a local package (the project's own work) is not removed from a key press.
        if (_scope == Scope.Project && _pointerOver && _selected != null && manager.Find(_selected) is { } package && IsShown(package)
            && manager.OperationFor(package.Name) == null
            && !(package.Source == PackageSource.Local && !package.IsLocalCopy)
            && CanChange(manager) && ShortcutManager.IsPressed("PackageManager/Remove"))
            RequestRemove(manager, package);
    }

    /// <summary>
    /// Up and Down (also from the search box), Home and End move through <paramref name="ids"/> while the window has
    /// the pointer or the keyboard. Returns the new selection, and whether it moved.
    /// </summary>
    private bool Navigate(Paper paper, IReadOnlyList<string> ids, ref string? selected)
    {
        if (!_keyboard || _popupOpen || ids.Count == 0) return false;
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

    // ================================================================
    //  Toolbar
    // ================================================================

    private void DrawToolbar(Paper paper, FontFile font, PackageManager manager, float width)
    {
        // The search box gives up width first when the window is docked narrow.
        float searchW = Math.Clamp(width - 470f, 120f, 240f);

        using (paper.Row("pm_tb").Width(width).Height(ToolbarH).Padding(10, 10, 0, 0).Gap(8).Enter())
        {
            using (paper.Box("pm_add_wrap").Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                Origami.Button(paper, "pm_add", Loc.Get("pkg.add"), () => OpenAddMenu(paper, manager))
                    .Primary().Small().LeadingIcon(EditorIcons.Plus)
                    .Disabled(!CanChange(manager))
                    .Tooltip(CanChange(manager) ? Loc.Get("pkg.add_tooltip") : BlockedTooltip(manager)).Show();

            // In Project, then one tab for each source that has a catalog to browse.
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
                    group = group.Item(SchemeLabel(scheme), EditorIcons.Globe, Loc.Get("pkg.scope_source_tooltip", new { source = SchemeLabel(scheme) }));
                group.Show();
            }

            paper.Box("pm_tb_sp").Width(UnitValue.StretchOne).Height(1).IsNotInteractable();

            string find = ShortcutManager.GetDisplayString(ShortcutManager.GetBinding("PackageManager/Find"));
            string placeholder = _scope == Scope.Project ? Loc.Get("pkg.filter_placeholder", new { shortcut = find })
                : _galleryScheme == "nuget" ? Loc.Get("pkg.gallery_placeholder", new { shortcut = find })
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
            using (paper.Box("pm_refresh_wrap").Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                Origami.IconButton(paper, "pm_refresh", EditorIcons.ArrowsRotate, () => CheckForUpdatesNow(manager))
                    .Small().Ghost().Loading(checking).Disabled(checking)
                    .Tooltip(checking ? Loc.Get("pkg.checking_updates") : $"{Loc.Get("pkg.check_updates")}  ({refreshKey})").Show();

            using (paper.Box("pm_more_wrap").Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                Origami.IconButton(paper, "pm_more", EditorIcons.EllipsisVertical, () => OpenMoreMenu(paper, manager))
                    .Small().Ghost().Tooltip(Loc.Get("pkg.more_actions")).Show();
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
            menu.Item(Loc.Get("pkg.add_github"), () => AddFromAddressDialog.Open(manager, SelectWhenDone, SwitchFromDialog(manager)), icon: EditorIcons.CodeBranch);
            if (CatalogSchemes().Count > 0)
                menu.Item(Loc.Get("pkg.add_nuget"), () => SetScope(Scope.Gallery), icon: EditorIcons.Globe);
            menu.Item(Loc.Get("pkg.add_disk"), () => AddFromDisk(manager), icon: EditorIcons.HardDrive);
            menu.Separator();
            menu.Item(Loc.Get("pkg.create_new"), () => CreatePackageDialog.Open(manager, SelectWhenDone), icon: EditorIcons.FolderPlus);
        });

    private static string SchemeLabel(string scheme)
        => PackageSources.Descriptors.FirstOrDefault(d => d.Scheme.Equals(scheme, StringComparison.OrdinalIgnoreCase))?.Name ?? BuiltInLabel(scheme);

    private static string BuiltInLabel(string scheme) => scheme switch
    {
        "git" => Loc.Get("pkg.source_git"),
        "github" => Loc.Get("pkg.source_github"),
        "nuget" => Loc.Get("pkg.source_nuget"),
        _ => scheme,
    };

    private void OpenMoreMenu(Paper paper, PackageManager manager)
    {
        // Looked up once on opening: the menu is built again every frame it is open.
        string packagesFolder = manager.Project!.PackagesPath;
        bool hasManifest = System.IO.File.Exists(manager.ManifestPath), hasFolder = System.IO.Directory.Exists(packagesFolder), hasBackups = System.IO.Directory.Exists(manager.BackupRoot);
        Origami.ContextMenu((float)paper.PointerPos.X, (float)paper.PointerPos.Y, menu =>
        {
            // A disabled item says why on hover, as a disabled button does.
            List<InstalledPackage> toRestore = [.. manager.Packages.Where(p => (p.State is FolderState.NeedsRestore or FolderState.Missing) && manager.OperationFor(p.Name) == null)];
            menu.Item(Loc.Get("pkg.restore_missing"), () => Restore(manager, null), enabled: toRestore.Count > 0 && CanChange(manager), icon: EditorIcons.Download,
                tooltip: !CanChange(manager) ? BlockedTooltip(manager) : toRestore.Count == 0 ? Loc.Get("pkg.nothing_to_restore") : "");
            menu.Item(Loc.Get("pkg.check_updates"), () => CheckForUpdatesNow(manager), enabled: !manager.IsCheckingForUpdates,
                shortcut: ShortcutManager.GetDisplayString(ShortcutManager.GetBinding("PackageManager/CheckForUpdates")), icon: EditorIcons.ArrowsRotate,
                tooltip: manager.IsCheckingForUpdates ? Loc.Get("pkg.checking_updates") : "");
            menu.Separator();
            menu.Item(Loc.Get("pkg.open_manifest"), () => EditorUtils.OpenFileSystemPath(manager.ManifestPath),
                enabled: hasManifest, icon: EditorIcons.FileCode, tooltip: hasManifest ? "" : Loc.Get("pkg.no_manifest_yet"));
            menu.Item(Loc.Get("pkg.show_folder"), () => EditorUtils.OpenFileSystemPath(packagesFolder),
                enabled: hasFolder, icon: EditorIcons.FolderOpen, tooltip: hasFolder ? "" : Loc.Get("pkg.no_folder_yet"));
            menu.Item(Loc.Get("pkg.show_backups"), () => EditorUtils.OpenFileSystemPath(manager.BackupRoot),
                enabled: hasBackups, icon: EditorIcons.BoxArchive, tooltip: hasBackups ? "" : Loc.Get("pkg.no_backups_yet"));
            menu.Separator();
            bool hasHistory = manager.Operations.Any(o => o.IsDone);
            menu.Item(Loc.Get("pkg.history"), () => ShowHistory(manager), enabled: hasHistory, icon: EditorIcons.ClockRotateLeft,
                tooltip: hasHistory ? "" : Loc.Get("pkg.no_history_yet"));
        });
    }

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

    // ================================================================
    //  Installed list
    // ================================================================

    private static readonly Group[] s_groupOrder = [Group.Repository, Group.Local, Group.NuGet];

    // An unlisted package still has the marker of the source it came from, so it stays in that source's group.
    private static Group GroupOf(InstalledPackage package)
        => package.Source == PackageSource.Local ? Group.Local : package.SourceScheme == "nuget" ? Group.NuGet : Group.Repository;

    // A problem's glyph says how much it matters: something to know, something off, or something broken.
    internal static (string Icon, Color Color) ProblemGlyph(InstalledPackage package) => package.ProblemLevel switch
    {
        ProblemLevel.Info => (EditorIcons.CircleInfo, EditorTheme.Ink300),
        ProblemLevel.Warning => (EditorIcons.TriangleExclamation, EditorTheme.Amber400),
        _ => (EditorIcons.CircleXmark, EditorTheme.Red400),
    };

    // Why the gallery's Add or Switch can't be used now, or nothing when it can.
    private static string GalleryBusyTip(PackageOperation? op, bool busy)
        => !busy ? "" : op != null ? Loc.Get("pkg.busy_op") : BlockedShort(PackageManager.Instance);

    // Why nothing can be changed now, for a disabled button's tooltip: a build is reading the project, or the files can't be read.
    internal static string BlockedShort(PackageManager? manager) => manager?.Block switch
    {
        PackageBlock.Busy => Loc.Get("pkg.busy_building"),
        _ => Loc.Get("pkg.busy_load"),
    };

    // The same, at more length, for the toolbar's Add.
    private static string BlockedTooltip(PackageManager manager) => manager.Block switch
    {
        PackageBlock.Busy => Loc.Get("pkg.blocked_building"),
        _ => Loc.Get("pkg.blocked_by_load_error"),
    };

    private static bool Matches(InstalledPackage? package, string filter)
    {
        if (package == null || string.IsNullOrWhiteSpace(filter)) return true;
        string q = filter.Trim();
        return package.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
            || package.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
            || package.Description.Contains(q, StringComparison.OrdinalIgnoreCase)
            || package.Author.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    // Whether a package has a row in the list now: the filter matches it and its group is open.
    private bool IsShown(InstalledPackage package) => Matches(package, _filter) && !_collapsed.Contains(GroupOf(package));

    private List<InstalledPackage> VisiblePackages(PackageManager manager)
        => [.. manager.Packages.Where(p => Matches(p, _filter))
            .OrderBy(p => Array.IndexOf(s_groupOrder, GroupOf(p))).ThenBy(p => p.Title, StringComparer.OrdinalIgnoreCase)];

    private void DrawInstalledList(Paper paper, FontFile font, PackageManager manager, float width, float height)
    {
        List<InstalledPackage> visible = VisiblePackages(manager);

        // Keep a selection while there is anything to select, so the detail pane is never blank for no reason.
        if ((_selected == null || manager.Find(_selected) == null) && visible.Count > 0) _selected = visible[0].Name;

        // Notes above the list: the package files can't be read (above everything, since the list can't be trusted),
        // or several packages need restoring after a pull. Their height is measured, so one that wraps never pushes
        // the last rows out of reach.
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
                        using (paper.Column("pm_restore_all_a").Width(UnitValue.Auto).Height(UnitValue.Auto).Gap(6).Enter())
                        {
                            Origami.Button(paper, "pm_restore_all_b", Loc.Get("pkg.restore_all"), () => Restore(manager, null))
                                .Primary().Small().LeadingIcon(EditorIcons.Download).Disabled(restoring != null || !CanChange(manager)).Loading(restoring != null)
                                .Tooltip(restoring != null ? Loc.Get("pkg.busy_op") : !CanChange(manager) ? BlockedShort(manager) : "").Show();
                            if (restoring != null)
                                Origami.Button(paper, "pm_restore_all_x", Loc.Get("common.cancel"), restoring.Cancel).Small().Ghost()
                                    .Disabled(!restoring.CanCancel).Tooltip(CancelTooltip(restoring)).Show();
                        }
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
            int count = visible.Count(p => GroupOf(p) == source);
            if (count == 0) continue;
            y += GroupH + GroupGap;
            if (_collapsed.Contains(source)) continue;
            foreach (InstalledPackage package in visible.Where(p => GroupOf(p) == source))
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
                    List<InstalledPackage> group = [.. visible.Where(p => GroupOf(p) == source)];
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
                using (paper.Column("pm_lerr_a").Width(UnitValue.Auto).Height(UnitValue.Auto).Gap(6).Enter())
                {
                    // The file that couldn't be read, so it can be fixed by hand.
                    if (manager.LoadErrorFile is { } file)
                    {
                        bool gone = !Exists(file);
                        Origami.Button(paper, "pm_lerr_open", Loc.Get("pkg.open_file", new { file = System.IO.Path.GetFileName(file) }),
                                () => EditorUtils.OpenFileSystemPath(file))
                            .Small().Outline().Disabled(gone).Tooltip(gone ? Loc.Get("pkg.file_gone", new { file = System.IO.Path.GetFileName(file) }) : "").Show();
                    }
                    // Reading again is what picks up a file put right by hand; restoring then goes ahead on its own.
                    Origami.Button(paper, "pm_lerr_reload", Loc.Get("pkg.reload"), manager.Reload).Small().Ghost().LeadingIcon(EditorIcons.ArrowsRotate).Show();
                }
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
            Pill(paper, $"{id}_n", group.Count.ToString(), EditorTheme.Ink300, font);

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
        bool selected = package.Name.Equals(_selected, StringComparison.OrdinalIgnoreCase);
        PackageStatus status = manager.StatusOf(package.Name);
        PackageOperation? op = manager.OperationFor(package.Name);
        FontFile semi = EditorTheme.FontSemiBold ?? font;
        FontFile mono = EditorTheme.FontMono ?? font;
        string id = $"pm_row_{package.Name}";

        using (paper.Row(id).Height(RowH).Padding(8, 10, 0, 0).Gap(10).Margin(0, 0, 0, RowGap)
            .Rounded(Origami.Current.Metrics.Rounding)
            .BackgroundColor(selected ? EditorTheme.Selected : Color.Transparent)
            .BorderColor(selected && _listFocused ? EditorTheme.WithAlpha(EditorTheme.AccentText, 150) : Color.Transparent).BorderWidth(1)
            .Hovered.BackgroundColor(selected ? EditorTheme.Selected : EditorTheme.Hover).End()
            .Cursor(PaperCursor.Pointer)
            .OnClick(package.Name, (n, _) => _selected = n)
            // The same menu as the detail pane's more button, for the package under the pointer.
            .OnRightClick(_ =>
            {
                _selected = package.Name;
                OpenPackageMenu(paper, manager, package);
            })
            .Enter())
        {
            SourceBadge(paper, $"{id}_ic", package, 28f);

            using (paper.Column($"{id}_txt").Width(UnitValue.StretchOne).Height(UnitValue.Auto)
                .Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Gap(1).IsNotInteractable().Enter())
            {
                paper.Box($"{id}_t").Height(18).IsNotInteractable()
                    .Text(package.Title, semi).TextColor((package.State == FolderState.Missing) ? EditorTheme.Ink300 : EditorTheme.Ink500)
                    .FontSize(EditorTheme.FontSize).Alignment(TextAlignment.MiddleLeft).TextTruncate();
                paper.Box($"{id}_n").Height(15).IsNotInteractable()
                    .Text(package.Name, mono).TextColor(EditorTheme.Ink300)
                    .FontSize(EditorTheme.FontSizeSmall - 1f).Alignment(TextAlignment.MiddleLeft).TextTruncate();
            }

            using (paper.Column($"{id}_meta").Width(UnitValue.Auto).Height(UnitValue.Auto)
                .Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Gap(3).Enter())
            {
                paper.Box($"{id}_v").Width(UnitValue.Auto).Height(16).Margin(UnitValue.StretchOne, 0, 0, 0).IsNotInteractable()
                    .Text(ShortVersion(package), mono).TextColor(EditorTheme.Ink400)
                    .FontSize(EditorTheme.FontSizeSmall - 1f).Alignment(TextAlignment.MiddleRight);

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
            }
        }
    }

    // A package whose files the lock file remembers, so editing them is something to point out.
    private static bool TracksChanges(InstalledPackage package) => package.Source == PackageSource.Remote || package.IsLocalCopy;

    // Why a package listed as out of line is: not restored yet, or no longer listed.
    private static string OutOfLineText(InstalledPackage package)
        => package.Problem ?? Loc.Get(package.State == FolderState.Unlisted ? "pkg.unlisted_body" : "pkg.needs_restore_body");

    private static string AddedForText(PackageManager manager, InstalledPackage package)
        => Loc.Get("pkg.added_for", new { list = string.Join(", ", package.AddedFor.Select(n => manager.Find(n)?.Title ?? n)) });

    // Unlocked is the risky state for a downloaded package (its edits get replaced), and the normal one for your own.
    private static Color EditableColor(InstalledPackage package)
        => package.Source == PackageSource.Remote ? UnlockedGitHubColor : EditorTheme.Ink400;

    /// <summary>An unlocked GitHub package, whose edits stay on this computer: the same color wherever it is shown.</summary>
    internal static Color UnlockedGitHubColor => Prowl.Editor.GUI.Registries.AssetTypeStyles.UnlockedGitHubPackage.Color;

    private void DrawEmptyProject(Paper paper, FontFile font, PackageManager manager, float width, float height)
        => DrawCenteredMessage(paper, "pm_empty", EditorIcons.Cubes, Loc.Get("pkg.empty_title"), Loc.Get("pkg.empty_body"), height, () =>
        {
            // During a build nothing can be added yet; browsing can go ahead.
            bool can = CanChange(manager);
            string why = can ? "" : BlockedTooltip(manager);
            Origami.Button(paper, "pm_empty_gh", Loc.Get("pkg.add_github_short"), () => AddFromAddressDialog.Open(manager, SelectWhenDone, SwitchFromDialog(manager)))
                .Small().Primary().LeadingIcon(EditorIcons.CodeBranch).Disabled(!can).Tooltip(why).Show();
            if (PackageSources.IsEnabled(GalleryScheme))
                Origami.Button(paper, "pm_empty_ng", Loc.Get("pkg.browse_nuget"), () => SetScope(Scope.Gallery))
                    .Small().Outline().LeadingIcon(EditorIcons.Globe).Show();
            Origami.Button(paper, "pm_empty_new", Loc.Get("pkg.create_new_short"), () => CreatePackageDialog.Open(manager, SelectWhenDone))
                .Small().Ghost().LeadingIcon(EditorIcons.FolderPlus).Disabled(!can).Tooltip(why).Show();
        });

    // ================================================================
    //  Status bar
    // ================================================================

    // The last change to a package, when it failed and that wasn't dismissed. Dismissal is kept on the operation, so
    // closing and reopening the window doesn't bring a failure back.
    // One turned away as "not now" (a build started, the other editor still has the packages) isn't a failure of the
    // package, and was told as a warning.
    private static PackageOperation? LastFailure(PackageManager manager, InstalledPackage package)
        => manager.Operations.LastOrDefault(o => o.IsDone && o.IsFor(package.Name)) is { State: PackageOperationState.Failed, Dismissed: false, Refused: false } failed
            ? failed : null;

    // Failures and cancels stay in the status bar until they're dismissed, or put right.
    private static List<PackageOperation> Unresolved(PackageManager manager, IReadOnlyList<PackageOperation> operations)
        => [.. operations.Where((o, i) => o.State is PackageOperationState.Failed or PackageOperationState.Cancelled && !o.Dismissed && !o.Refused
                && !PutRight(manager, o, operations.Skip(i + 1)))
            .OrderByDescending(o => o.State == PackageOperationState.Failed)];

    // A change to a package is put right by a later one to the same package that worked. One to the packages as a
    // whole (restoring them all) by a later one of its kind that worked.
    private static bool PutRight(PackageManager manager, PackageOperation failed, IEnumerable<PackageOperation> later)
    {
        if (failed.PackageName is { } name) return later.Any(l => l.State == PackageOperationState.Succeeded && l.IsFor(name));
        return later.Any(l => l.State == PackageOperationState.Succeeded && l.PackageName == null && l.Title == failed.Title);
    }

    private void DrawStatusBar(Paper paper, FontFile font, PackageManager manager, float width)
    {
        FontFile mono = EditorTheme.FontMono ?? font;
        IReadOnlyList<PackageOperation> operations = manager.Operations;
        PackageOperation? active = manager.ActiveOperation;
        List<PackageOperation> queued = [.. operations.Where(o => o.State == PackageOperationState.Queued && o != active)];
        List<PackageOperation> unresolved = Unresolved(manager, operations);

        using (paper.Row("pm_status").Width(width).Height(StatusH).Padding(12, 10, 0, 0).Gap(8).Enter())
        {
            if (active != null)
            {
                Origami.Spinner(paper, "pm_st_spin").XS().Show();
                StatusText(paper, "pm_st_t", OperationLine(active), EditorTheme.Ink400, font);

                using (paper.Box("pm_st_pb").Width(140).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                {
                    ProgressBarBuilder bar = Origami.ProgressBar(paper, "pm_st_bar", Math.Clamp(active.Progress, 0f, 1f)).Thin().Width(140);
                    if (active.Progress < 0f) bar.Indeterminate();
                    bar.Show();
                }
                if (queued.Count > 0)
                    paper.Box("pm_st_q").Width(UnitValue.Auto).Height(StatusH)
                        .Tooltip(string.Join("\n", queued.Select(q => q.Title)))
                        .Text(Loc.Get("pkg.queued", new { count = queued.Count }), font).TextColor(EditorTheme.Ink300)
                        .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft);

                using (paper.Box("pm_st_cancel_wrap").Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                    Origami.Button(paper, "pm_st_cancel", Loc.Get("common.cancel"), active.Cancel).Small().Ghost()
                        .Disabled(!active.CanCancel).Tooltip(CancelTooltip(active)).Show();
            }
            else if (unresolved.Count > 0)
            {
                PackageOperation last = unresolved[0];
                bool failed = last.State == PackageOperationState.Failed;
                // A block in force stays in view beside the failure, which otherwise has the bar to itself.
                PackageBlock blocked = manager.Block;
                if (blocked != PackageBlock.None)
                    paper.Box("pm_st_blk").Width(14).Height(StatusH).Tooltip(EditorPackageHost.BlockLabel(blocked))
                        .Text(BlockIcon(blocked), font).TextColor(BlockColor(blocked)).FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter);
                StatusIcon(paper, "pm_st_i", failed ? EditorIcons.CircleXmark : EditorIcons.CircleInfo, failed ? EditorTheme.Red400 : EditorTheme.Ink300, font);
                string text = failed ? Loc.Get("pkg.op_failed", new { title = last.Title, error = last.Error ?? "" })
                                     : Loc.Get("pkg.op_cancelled", new { title = last.Title });
                StatusText(paper, "pm_st_t", text, failed ? EditorTheme.Red300 : EditorTheme.Ink400, font);
                if (unresolved.Count > 1)
                    StatusButton(paper, "pm_st_more", Loc.Get("pkg.more_problems", new { count = unresolved.Count - 1 }), () => ShowProblems(unresolved));
                if (failed) StatusButton(paper, "pm_st_det", Loc.Get("pkg.details"), () => ShowOperationDetails(last));
                using (paper.Box("pm_st_x_wrap").Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                    Origami.IconButton(paper, "pm_st_x", EditorIcons.Xmark, () => { foreach (PackageOperation o in unresolved) o.Dismissed = true; })
                        .Small().Ghost().Tooltip(unresolved.Count > 1 ? Loc.Get("pkg.dismiss_all") : Loc.Get("pkg.dismiss")).Show();
            }
            else
            {
                int total = manager.Packages.Count;
                int updates = manager.Packages.Count(p => OffersUpdate(p, manager.StatusOf(p.Name)));
                string summary = Loc.GetPlural("pkg.count", total);
                if (updates > 0) summary += "  -  " + Loc.GetPlural("pkg.updates_count", updates);
                PackageBlock block = manager.Block;
                if (block != PackageBlock.None) summary = EditorPackageHost.BlockLabel(block);
                StatusIcon(paper, "pm_st_i", BlockIcon(block), BlockColor(block), font);
                StatusText(paper, "pm_st_t", summary, EditorTheme.Ink400, font);

                // The last change's warnings, or the notes it left (a step to take by hand, say), until they're read.
                PackageOperation? told = operations.LastOrDefault(o => o.State == PackageOperationState.Succeeded && (o.Warnings.Count > 0 || o.Notes.Count > 0));
                if (told is { Dismissed: false })
                    using (paper.Box("pm_st_warn_wrap").Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                        Origami.Button(paper, "pm_st_warn",
                                told.Warnings.Count > 0 ? Loc.GetPlural("pkg.warnings", told.Warnings.Count) : Loc.GetPlural("pkg.notes", told.Notes.Count),
                                () => ShowOperationDetails(told))
                            .Small().Ghost().LeadingIcon(told.Warnings.Count > 0 ? EditorIcons.TriangleExclamation : EditorIcons.CircleInfo).Show();

                DrawCheckSummary(paper, manager, mono);
            }
        }
    }

    // What the last update check found, honestly: when it worked, and when (and why) it didn't.
    private static void DrawCheckSummary(Paper paper, PackageManager manager, FontFile mono)
    {
        if (manager.IsCheckingForUpdates)
        {
            StatusNote(paper, "pm_st_chk", Loc.Get("pkg.checking_updates"), EditorTheme.Ink300, null, mono);
            return;
        }

        List<(InstalledPackage Package, PackageStatus Status)> checkedPackages =
            [.. manager.Packages.Select(p => (p, manager.StatusOf(p.Name))).Where(x => x.Item2.LastChecked != null)];
        List<string> failures = [.. checkedPackages.Where(x => x.Status.UpdateCheckError != null).Select(x => $"{x.Package.Title}: {x.Status.UpdateCheckError}")];

        if (failures.Count > 0)
        {
            StatusNote(paper, "pm_st_chk", $"{CheckFailedIcon}  {Loc.GetPlural("pkg.check_failed_count", failures.Count)}",
                CheckFailedColor, string.Join("\n", failures.Distinct()), mono);
            return;
        }

        DateTime? when = checkedPackages.Select(x => x.Status.LastChecked).Max();
        if (when is { } time)
            StatusNote(paper, "pm_st_chk", Loc.Get("pkg.checked_at", new { time = time.ToLocalTime().ToShortTimeString() }), EditorTheme.Ink300, null, mono);
    }

    private static void StatusNote(Paper paper, string id, string text, Color color, string? tooltip, FontFile mono)
    {
        ElementBuilder box = paper.Box(id).Width(UnitValue.Auto).Height(StatusH).Margin(UnitValue.StretchOne, 0, 0, 0)
            .Text(text, mono).TextColor(color).FontSize(EditorTheme.FontSizeSmall - 1f).Alignment(TextAlignment.MiddleRight);
        if (tooltip != null) box.Tooltip(tooltip); else box.IsNotInteractable();
    }

    private static void StatusButton(Paper paper, string id, string label, Action click)
    {
        using (paper.Box($"{id}_wrap").Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
            Origami.Button(paper, id, label, click).Small().Ghost().Show();
    }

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

    private static void ShowProblems(List<PackageOperation> problems)
    {
        TextReport(Loc.Get("pkg.problems_title"), string.Join("\n\n", problems.Select(o =>
            o.State == PackageOperationState.Failed ? $"{o.Title}\n{o.Error}" : Loc.Get("pkg.op_cancelled", new { title = o.Title }))));
    }

    private static void ShowHistory(PackageManager manager)
    {
        IEnumerable<string> lines = manager.Operations.Where(o => o.IsDone).Reverse().Select(o =>
        {
            string state = o.State switch
            {
                PackageOperationState.Succeeded => Loc.Get("pkg.history_done"),
                // Turned away before it changed anything: not a failure, as the list of problems doesn't count it one.
                PackageOperationState.Failed when o.Refused => Loc.Get("pkg.history_refused"),
                PackageOperationState.Failed => Loc.Get("pkg.history_failed"),
                _ => Loc.Get("pkg.history_cancelled"),
            };
            string line = $"{o.Started.ToLocalTime().ToShortTimeString()}  {o.Title} ({state})";
            if (o.Error != null) line += $"\n{o.Error}";
            foreach (string warning in o.Warnings) line += $"\n- {warning}";
            foreach (string note in o.Notes) line += $"\n{note}";
            return line;
        });
        TextReport(Loc.Get("pkg.history"), string.Join("\n\n", lines));
    }

    // A dialog with text worth copying: errors go to bug reports and chat.
    private static void TextReport(string title, string text)
    {
        // A long report scrolls rather than being cut off; a short one takes only the room it needs.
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
        // As the editor's other dialogs: the actions first, the one that closes it last.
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

    // The Add from GitHub dialog hands over a package the project already has, to switch through the usual checks.
    // It is selected, so the switch is seen running.
    private static Action<InstalledPackage, string?> SwitchFromDialog(PackageManager manager)
        => (package, reference) =>
        {
            Reveal(package.Name);
            ConfirmChangeVersion(manager, package, manager.StatusOf(package.Name), reference);
        };

    // ================================================================
    //  Small shared pieces
    // ================================================================

    // The repositories' group is "GitHub" while every package in it is from there, and "Git" once any isn't.
    private static string SourceGroupLabel(Group group, IEnumerable<InstalledPackage> packages) => group switch
    {
        Group.Repository => Loc.Get(packages.All(p => p.SourceScheme == "github") ? "pkg.group_github" : "pkg.group_git"),
        Group.Local => Loc.Get("pkg.group_local"),
        _ => Loc.Get("pkg.group_nuget"),
    };

    internal static string SourceLabel(InstalledPackage package) => package switch
    {
        // Installed from a source, but the project no longer lists it: neither the project's own nor a managed package.
        { State: FolderState.Unlisted } => Loc.Get("pkg.source_orphaned"),
        { Source: PackageSource.Remote, SourceScheme: "nuget" } => Loc.Get("pkg.source_nuget"),
        { Source: PackageSource.Remote, SourceScheme: "github" } => Loc.Get("pkg.source_github"),
        { Source: PackageSource.Remote } => Loc.Get("pkg.source_git"),
        { IsLocalCopy: true } => Loc.Get("pkg.source_local_copy"),
        _ => Loc.Get("pkg.source_local"),
    };

    private static (string Icon, Color Color) SourceGlyph(InstalledPackage package) => package switch
    {
        { Source: PackageSource.Remote, SourceScheme: "nuget" } => (EditorIcons.Cube, NuGetColor),
        { Source: PackageSource.Remote } => (EditorIcons.CodeBranch, GitHubColor),
        { IsLocalCopy: true } => (EditorIcons.CodeFork, LocalCopyColor),
        _ => (EditorIcons.HardDrive, LocalColor),
    };

    // The tinted square that says at a glance where a package comes from.
    private static void SourceBadge(Paper paper, string id, InstalledPackage package, float size)
    {
        (string icon, Color color) = SourceGlyph(package);
        Badge(paper, id, icon, color, size, SourceLabel(package), PackageIcons.OnDisk(package.Folder));
    }

    // An icon image, when there is one, replaces the glyph.
    private static void Badge(Paper paper, string id, string icon, Color color, float size, string? tooltip = null, string? image = null)
    {
        if (PackageIcons.Get(image) is { } texture)
        {
            ElementBuilder pic = paper.Box(id).Width(size).Height(size).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne)
                .OnPostLayout((handle, rect) => paper.Draw(ref handle, (canvas, r) =>
                    canvas.DrawImageRounded(texture, (float)r.Min.X, (float)r.Min.Y, (float)r.Size.X, (float)r.Size.Y, Origami.Current.Metrics.SmallRounding + 1f)));
            if (tooltip != null) pic.Tooltip(tooltip); else pic.IsNotInteractable();
            return;
        }

        ElementBuilder badge = paper.Box(id).Width(size).Height(size).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne)
            .Rounded(Origami.Current.Metrics.SmallRounding + 1f)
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

    /// <summary>An exact id as shown: a commit in seven characters, a version or anything else as it is.</summary>
    internal static string ShortResolved(string? resolved)
        => resolved != null && RepositoryLocator.IsCommitHash(resolved) ? resolved[..7] : resolved ?? "";

    private static void Flag(Paper paper, string id, string icon, Color color, string tooltip)
        => paper.Box(id).Width(13).Height(14).Tooltip(tooltip)
            .Text(icon, EditorTheme.DefaultFont!).TextColor(color).FontSize(10.5f).Alignment(TextAlignment.MiddleCenter);

    internal static void Pill(Paper paper, string id, string text, Color color, FontFile font)
        => paper.Box(id).Width(UnitValue.Auto).Height(17).Padding(6, 6, 0, 0).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne)
            .Rounded(8.5f).BackgroundColor(EditorTheme.WithAlpha(color, 34)).IsNotInteractable()
            .Text(text, EditorTheme.FontSemiBold ?? font).TextColor(color).FontSize(EditorTheme.FontSizeSmall - 1.5f)
            .Alignment(TextAlignment.MiddleCenter);

    private static void StatusIcon(Paper paper, string id, string icon, Color color, FontFile font)
        => paper.Box(id).Width(14).Height(StatusH).IsNotInteractable()
            .Text(icon, font).TextColor(color).FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter);

    private static void StatusText(Paper paper, string id, string text, Color color, FontFile font)
        => paper.Box(id).Width(UnitValue.StretchOne).Height(StatusH).Tooltip(text)
            .Text(text, font).TextColor(color).FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft).TextTruncate();

    // An empty state with an icon, a line of explanation and the buttons that get the user out of it.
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
