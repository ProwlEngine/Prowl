// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Editor.Packages;
using Prowl.Editor.Theming;
using Prowl.Editor.Utils;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Rosetta;
using Prowl.Scribe;

using TextAlignment = Prowl.PaperUI.TextAlignment;

namespace Prowl.Editor.GUI.Panels;

public sealed partial class PackageManagerPanel
{
    // Typing waits this long before searching, so a search runs per pause rather than per key.
    private static readonly TimeSpan SearchDelay = TimeSpan.FromMilliseconds(350);

    private string _galleryQuery = "";
    private bool _includePrerelease;
    private DateTime _searchDue = DateTime.MinValue;
    private CancellationTokenSource? _searchCancel;
    private Task<IReadOnlyList<NuGetSearchResult>>? _searchTask;
    private (string Query, bool PreRelease)? _searched;
    private IReadOnlyList<NuGetSearchResult> _results = [];
    private string _resultsQuery = "";
    private string? _searchError;
    private string? _gallerySelected;
    private readonly Dictionary<string, string> _galleryVersion = new(StringComparer.OrdinalIgnoreCase);
    // The editor-only choice for a package not added yet, per package, so one package's choice is not another's default.
    private readonly HashSet<string> _galleryEditorOnly = new(StringComparer.OrdinalIgnoreCase);

    private void SetGalleryQuery(string query)
    {
        _galleryQuery = query;
        _searchDue = DateTime.UtcNow + SearchDelay;
    }

    private void PollSearch(PackageManager manager)
    {
        if (_searchTask is { IsCompleted: true } done)
        {
            _searchTask = null;
            if (done.IsCompletedSuccessfully)
            {
                _results = done.Result;
                _resultsQuery = _searched?.Query ?? "";
                _searchError = null;
                if (_gallerySelected == null || !_results.Any(r => r.Id.Equals(_gallerySelected, StringComparison.OrdinalIgnoreCase)))
                    _gallerySelected = _results.Count > 0 ? _results[0].Id : null;
            }
            else if (!done.IsCanceled)
            {
                _searchError = done.Exception?.GetBaseException() switch
                {
                    System.Net.Http.HttpRequestException => Loc.Get("pkg.nuget_unreachable"),
                    { } ex => ex.Message,
                    null => Loc.Get("pkg.nuget_unreachable"),
                };
            }
        }

        // An empty query lists nuget.org's most downloaded packages, which is a fair place to start browsing.
        (string, bool) wanted = (_galleryQuery.Trim(), _includePrerelease);
        if (DateTime.UtcNow < _searchDue || _searched == wanted) return;

        _searched = wanted;
        CancelSearch();
        _searchCancel = new CancellationTokenSource();
        _searchTask = manager.SearchNuGetAsync(wanted.Item1, wanted.Item2, _searchCancel.Token);
    }

    private void CancelSearch()
    {
        if (_searchCancel == null) return;
        _searchCancel.Cancel();
        _searchCancel.Dispose();
        _searchCancel = null;
    }

    public override void OnClosed()
    {
        CancelSearch();
        _searchTask = null;
        base.OnClosed();
    }

    private void RetrySearch()
    {
        _searched = null;
        _searchDue = DateTime.MinValue;
    }

    private bool IsSearching => _searchTask != null;

    // ================================================================
    //  Results list
    // ================================================================

    private void DrawGalleryList(Paper paper, FontFile font, PackageManager manager, float width, float height)
    {
        PollSearch(manager);
        const float headerH = 34f;

        // Why nothing can be added, above the results as above the project's list, where the tooltips point.
        if (manager.LoadError is { } loadError)
        {
            using (paper.Column("pm_gl_banner").Height(UnitValue.Auto).Padding(0, 0, 8, 0)
                .OnPostLayout((_, rect) => _galleryBannerH = (float)rect.Size.Y).Enter())
                DrawLoadError(paper, manager, loadError);
            height = Math.Max(0f, height - _galleryBannerH);
        }
        else _galleryBannerH = 0f;

        using (paper.Row("pm_gl_head").Height(headerH).Padding(12, 8, 0, 0).Gap(8).Enter())
        {
            // The caption describes the results on screen, which stay up while the next search runs.
            // A full page means nuget.org has more: the caption says these are the best matches, not all of them.
            string caption = _resultsQuery.Length == 0 ? Loc.Get("pkg.popular_on_nuget", new { count = PackageManager.SearchPageSize })
                : _results.Count >= PackageManager.SearchPageSize ? Loc.Get("pkg.top_results", new { count = _results.Count })
                : Loc.GetPlural("pkg.results", _results.Count);
            paper.Box("pm_gl_cap").Width(UnitValue.StretchOne).Height(headerH).IsNotInteractable()
                .Text(caption.ToUpperInvariant(), EditorTheme.FontSemiBold ?? font).TextColor(EditorTheme.Ink400)
                .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft).TextTruncate();
            if (IsSearching) Origami.Spinner(paper, "pm_gl_spin").XS().Show();
            using (paper.Box("pm_gl_pre_w").Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                EditorGUI.Chip(paper, "pm_gl_pre", Loc.Get("pkg.include_prerelease"), _includePrerelease, () =>
                {
                    _includePrerelease = !_includePrerelease;
                    _searchDue = DateTime.MinValue;
                });
        }
        EditorGUI.Divider(paper, "pm_gl_div");

        float listH = Math.Max(0f, height - headerH - 1f);
        if (_searchError != null && !IsSearching)
        {
            DrawCenteredMessage(paper, "pm_gl_err", CheckFailedIcon, Loc.Get("pkg.search_failed"), _searchError, listH,
                () => Origami.Button(paper, "pm_gl_retry", Loc.Get("pkg.retry"), RetrySearch).Small().Outline().LeadingIcon(EditorIcons.ArrowsRotate).Show());
            return;
        }
        if (_results.Count == 0)
        {
            if (IsSearching || _searched == null)
                DrawCenteredMessage(paper, "pm_gl_wait", EditorIcons.Globe, Loc.Get("pkg.searching"), Loc.Get("pkg.searching_body"), listH, null);
            else
                DrawCenteredMessage(paper, "pm_gl_none", EditorIcons.MagnifyingGlass, Loc.Get("pkg.no_results_title"),
                    Loc.Get("pkg.no_results_body", new { query = _galleryQuery.Trim() }), listH, null);
            return;
        }

        // The same keys as the project list, from the search box too, and the selection kept in view.
        List<string> ids = [.. _results.Select(r => r.Id)];
        if (Navigate(paper, ids, ref _gallerySelected))
        {
            float top = GalleryPad + ids.FindIndex(r => r.Equals(_gallerySelected, StringComparison.OrdinalIgnoreCase)) * (RowH + GalleryRowGap);
            Origami.ScrollIntoView("pm_gl_scroll", top - GalleryPad, top + RowH + GalleryPad);
        }

        Origami.ScrollView(paper, "pm_gl_scroll", width, listH).Body(() =>
        {
            using (paper.Column("pm_gl_rows").Height(UnitValue.Auto).Padding(GalleryPad, GalleryPad, GalleryPad, GalleryPad).Enter())
                foreach (NuGetSearchResult result in _results)
                    DrawResultRow(paper, font, manager, result);
        });
    }

    private const float GalleryPad = 6f;
    private const float GalleryRowGap = 2f;

    // A package the project already has as a local copy, made from this NuGet package.
    private static InstalledPackage? LocalCopyOf(PackageManager manager, string id)
        => manager.Packages.FirstOrDefault(p => p.IsLocalCopy && PackageManager.TryParseNuGetOrigin(p.Origin, out string origin, out _)
            && origin.Equals(id, StringComparison.OrdinalIgnoreCase));

    private void DrawResultRow(Paper paper, FontFile font, PackageManager manager, NuGetSearchResult result)
    {
        bool selected = result.Id.Equals(_gallerySelected, StringComparison.OrdinalIgnoreCase);
        InstalledPackage? installed = manager.Find(result.Id) is { Source: PackageSource.NuGet } p ? p : null;
        FontFile semi = EditorTheme.FontSemiBold ?? font;
        FontFile mono = EditorTheme.FontMono ?? font;
        string id = $"pm_gr_{result.Id}";

        using (paper.Row(id).Height(RowH).Padding(8, 10, 0, 0).Gap(10).Margin(0, 0, 0, GalleryRowGap)
            .Rounded(Origami.Current.Metrics.Rounding)
            .BackgroundColor(selected ? EditorTheme.Selected : System.Drawing.Color.Transparent)
            .BorderColor(selected && _listFocused ? EditorTheme.WithAlpha(EditorTheme.AccentText, 150) : System.Drawing.Color.Transparent).BorderWidth(1)
            .Hovered.BackgroundColor(selected ? EditorTheme.Selected : EditorTheme.Hover).End()
            .Cursor(PaperCursor.Pointer)
            .OnClick(result.Id, (r, _) => _gallerySelected = r)
            .Enter())
        {
            Badge(paper, $"{id}_ic", EditorIcons.Cube, NuGetColor, 28f);

            using (paper.Column($"{id}_txt").Width(UnitValue.StretchOne).Height(UnitValue.Auto)
                .Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Gap(1).IsNotInteractable().Enter())
            {
                using (paper.Row($"{id}_tr").Height(18).Gap(5).IsNotInteractable().Enter())
                {
                    paper.Box($"{id}_t").Width(UnitValue.Auto).Height(18).IsNotInteractable()
                        .Text(result.Id, semi).TextColor(EditorTheme.Ink500)
                        .FontSize(EditorTheme.FontSize).Alignment(TextAlignment.MiddleLeft).TextTruncate();
                    if (result.Verified)
                        paper.Box($"{id}_vf").Width(12).Height(18).Tooltip(Loc.Get("pkg.verified_tooltip"))
                            .Text(EditorIcons.CircleCheck, font).TextColor(EditorTheme.Blue300).FontSize(10f).Alignment(TextAlignment.MiddleCenter)
                            .OnClick(result.Id, (r, _) => _gallerySelected = r);
                }
                paper.Box($"{id}_a").Height(15).IsNotInteractable()
                    .Text(Loc.Get("pkg.by_downloads", new { authors = result.Authors, downloads = FormatCount(result.TotalDownloads) }), font)
                    .TextColor(EditorTheme.Ink300).FontSize(EditorTheme.FontSizeSmall - 1f).Alignment(TextAlignment.MiddleLeft).TextTruncate();
            }

            using (paper.Column($"{id}_meta").Width(UnitValue.Auto).Height(UnitValue.Auto)
                .Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Gap(3).Enter())
            {
                paper.Box($"{id}_v").Width(UnitValue.Auto).Height(16).Margin(UnitValue.StretchOne, 0, 0, 0).IsNotInteractable()
                    .Text(result.Version, mono).TextColor(EditorTheme.Ink400)
                    .FontSize(EditorTheme.FontSizeSmall - 1f).Alignment(TextAlignment.MiddleRight);
                if (installed != null)
                    using (paper.Row($"{id}_inst_r").Width(UnitValue.Auto).Height(17).Margin(UnitValue.StretchOne, 0, 0, 0).Enter())
                        Pill(paper, $"{id}_inst", installed.Version.Length > 0 ? Loc.Get("pkg.installed_version", new { version = installed.Version })
                            : Loc.Get("pkg.installed_no_version"), installed.Version.Length > 0 ? EditorTheme.Green400 : EditorTheme.Amber400, font);
                else if (LocalCopyOf(manager, result.Id) != null)
                    using (paper.Row($"{id}_copy_r").Width(UnitValue.Auto).Height(17).Margin(UnitValue.StretchOne, 0, 0, 0).Enter())
                        Pill(paper, $"{id}_copy", Loc.Get("pkg.copy_pill"), LocalCopyColor, font);
            }
        }
    }

    // ================================================================
    //  Result detail
    // ================================================================

    private void DrawGalleryDetail(Paper paper, FontFile font, PackageManager manager, float width, float height)
    {
        // While the list shows a failed search, the detail does not go on showing a result from before it.
        NuGetSearchResult? result = _searchError != null && !IsSearching ? null
            : _results.FirstOrDefault(r => r.Id.Equals(_gallerySelected, StringComparison.OrdinalIgnoreCase));
        if (result == null)
        {
            DrawCenteredMessage(paper, "pm_gd_none", EditorIcons.Globe, Loc.Get("pkg.gallery_intro_title"), Loc.Get("pkg.gallery_intro_body"), height, null);
            return;
        }

        InstalledPackage? installed = manager.Find(result.Id) is { Source: PackageSource.NuGet } p ? p : null;
        InstalledPackage? copy = installed == null ? LocalCopyOf(manager, result.Id) : null;
        PackageOperation? op = manager.OperationFor(result.Id);
        bool busy = op != null || !CanChange(manager);
        bool narrow = width < NarrowDetail;
        bool editorOnly = _galleryEditorOnly.Contains(result.Id);
        FontFile semi = EditorTheme.FontSemiBold ?? font;
        FontFile mono = EditorTheme.FontMono ?? font;

        // Under central package management the version the project sets is the one it gets. One set above the project
        // is fixed, and a package that file doesn't list can't be added from here.
        NuGetVersionInfo central = manager.NuGetVersions;
        string? centralVersion = central.VersionOf(result.Id);
        bool setAbove = central.Versioning == NuGetVersioning.CentralElsewhere;
        bool unlisted = installed == null && setAbove && centralVersion == null;

        // Versions newest first; the default is what is installed, or what the project sets, or the newest stable release.
        IReadOnlyList<string> versions = [.. result.Versions.Reverse()];
        string fallback = installed?.Version is { Length: > 0 } have ? have
            : centralVersion ?? PackageVersion.Latest(result.Versions, _includePrerelease) ?? result.Version;
        // One installed without a version, where the project owns its versions, gets one here like a switch.
        bool versionFixed = installed is { VersionSetAbove: true } || installed == null && setAbove;
        string chosen = !versionFixed && _galleryVersion.TryGetValue(result.Id, out string? v) && versions.Contains(v) ? v : fallback;
        // One installed with no version has its warning, which says where it's set, so no note repeats it.
        string? cpmNote = installed is { Version.Length: 0 } ? null
            : unlisted ? Loc.Get("pkg.gallery_cpm_unlisted", new { id = result.Id, file = PackageManagerPanel.CentralFileLabel(manager) })
            : versionFixed ? Loc.Get("pkg.cpm_note_above", new { file = PackageManagerPanel.CentralFileLabel(manager) })
            : null;

        void Actions()
        {
            if (copy != null)
                Origami.Button(paper, "pm_gd_open", Loc.Get("pkg.go_to_installed"), () => GoToInstalled(copy.Name))
                    .Small().Outline().LeadingIcon(EditorIcons.ArrowRight).Show();
            else if (installed == null)
                Origami.Button(paper, "pm_gd_add", Loc.Get("pkg.add_to_project"), () =>
                    {
                        _galleryVersion.Remove(result.Id);
                        _galleryEditorOnly.Remove(result.Id);
                        manager.AddNuGet(result.Id, chosen, editorOnly);
                    })
                    .Primary().Small().LeadingIcon(EditorIcons.Plus).Disabled(busy || unlisted).Loading(op != null)
                    .Tooltip(busy ? GalleryBusyTip(op, busy) : unlisted ? cpmNote! : "").Show();
            else
            {
                // A version set above the project is changed there; one with none gets the version picked.
                if (installed is { VersionSetAbove: false } && !chosen.Equals(installed.Version, StringComparison.OrdinalIgnoreCase))
                    Origami.Button(paper, "pm_gd_change", Loc.Get(installed.Version.Length > 0 ? "pkg.switch_to" : "pkg.use_version", new { version = chosen }),
                            () => manager.AddNuGet(result.Id, chosen, installed.EditorOnly))
                        .Primary().Small().Disabled(busy).Loading(op != null)
                        .Tooltip(GalleryBusyTip(op, busy) is { Length: > 0 } busyTip ? busyTip
                            : installed.Version.Length == 0 ? Loc.Get("pkg.use_version_tooltip", new { version = chosen }) : "").Show();
                Origami.Button(paper, "pm_gd_open", Loc.Get("pkg.go_to_installed"), () => GoToInstalled(installed.Name))
                    .Small().Outline().LeadingIcon(EditorIcons.ArrowRight).Show();
            }
        }

        Origami.ScrollView(paper, "pm_gd_scroll", width, height).Body(() =>
        {
            using (paper.Column("pm_gd").Height(UnitValue.Auto).Padding(0, 0, 16, 16).Gap(12).Enter())
            {
                // Narrow panes put the actions under the title, as the installed package's header does.
                using (paper.Column("pm_gd_head_col").Height(UnitValue.Auto).Padding(Gutter, Gutter, 0, 0).Gap(10).Enter())
                {
                    using (paper.Row("pm_gd_head").Height(UnitValue.Auto).Gap(12).Enter())
                    {
                        Badge(paper, "pm_gd_badge", EditorIcons.Cube, NuGetColor, 40f, Loc.Get("pkg.source_nuget"));
                        using (paper.Column("pm_gd_titles").Width(UnitValue.StretchOne).Height(UnitValue.Auto).Gap(4)
                            .Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                        {
                            paper.Box("pm_gd_title").Height(UnitValue.Auto).IsNotInteractable()
                                .Text(result.Id, semi).TextColor(EditorTheme.Ink500).FontSize(EditorTheme.FontSizeLarge)
                                .Alignment(TextAlignment.MiddleLeft).Wrap(TextWrapMode.Wrap);
                            using (paper.Row("pm_gd_sub").Height(18).Gap(6).Enter())
                            {
                                paper.Box("pm_gd_by").Width(UnitValue.Auto).Height(18).IsNotInteractable()
                                    .Text(Loc.Get("pkg.by", new { authors = result.Authors }), font).TextColor(EditorTheme.Ink300)
                                    .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft);
                                if (result.Verified)
                                    paper.Box("pm_gd_vf").Width(UnitValue.Auto).Height(18).Tooltip(Loc.Get("pkg.verified_tooltip"))
                                        .Text($"{EditorIcons.CircleCheck}  {Loc.Get("pkg.verified")}", font).TextColor(EditorTheme.Blue300)
                                        .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft);
                                Pill(paper, "pm_gd_dl", Loc.Get("pkg.downloads", new { downloads = FormatCount(result.TotalDownloads) }), EditorTheme.Ink400, font);
                            }
                        }

                        if (!narrow)
                            using (paper.Row("pm_gd_actions").Width(UnitValue.Auto).Height(UnitValue.Auto).Gap(6)
                                .Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                                Actions();
                    }

                    if (narrow)
                        using (paper.Row("pm_gd_actions").Height(UnitValue.Auto).Gap(6).Enter())
                            Actions();
                }

                if (op != null) DrawOperationCard(paper, font, op);

                if (installed is { Version.Length: > 0 })
                    Callout(paper, "pm_gd_inst", EditorIcons.CircleCheck, EditorTheme.Green400, Loc.Get("pkg.gallery_installed", new { version = installed.Version }), null);
                // In the project without a version: the warning its row carries, with the file a click away.
                else if (installed != null)
                {
                    var (glyph, tint) = ProblemGlyph(installed);
                    string open = central.CentralFile ?? manager.PropsPath;
                    Callout(paper, "pm_gd_inst", glyph, tint, installed.Problem ?? Loc.Get("pkg.gallery_installed_cpm"),
                        () => OpenFileButton(paper, "pm_gd_inst_open", open));
                }
                else if (copy != null)
                    Callout(paper, "pm_gd_copy", EditorIcons.CodeFork, LocalCopyColor, Loc.Get("pkg.gallery_has_copy", new { name = copy.Title }), null);

                if (!string.IsNullOrWhiteSpace(result.Description))
                    paper.Box("pm_gd_desc").Height(UnitValue.Auto).Margin(Gutter, Gutter, 0, 0).IsNotInteractable()
                        .Text(result.Description, font).TextColor(EditorTheme.Ink400).FontSize(EditorTheme.FontSize)
                        .Wrap(TextWrapMode.Wrap).Alignment(TextAlignment.Left);

                using (paper.Row("pm_gd_links").Height(24).Padding(Gutter, Gutter, 0, 0).Gap(14).Enter())
                {
                    LinkButton(paper, "pm_gd_l_ng", EditorIcons.ArrowUpRightFromSquare, Loc.Get("pkg.view_on_nuget"),
                        () => EditorUtils.OpenUrl(NuGetClient.GalleryUrl(result.Id, chosen)), font);
                    if (IsWebUrl(result.ProjectUrl))
                        LinkButton(paper, "pm_gd_l_site", EditorIcons.Globe, Loc.Get("pkg.project_site"), () => EditorUtils.OpenUrl(result.ProjectUrl), font);
                }

                EditorGUI.Group(paper, "pm_gd_opts", installed == null ? Loc.Get("pkg.section_add") : Loc.Get("pkg.section_version"), () =>
                {
                    // A version set above the project is shown as it is set there (a range, say), never picked from;
                    // with none there for it, there is none to show rather than one it doesn't have.
                    if (versionFixed)
                        InfoRow(paper, "pm_gd_ver", Loc.Get("pkg.version"), installed is { Version.Length: 0 } || unlisted ? Loc.Get("pkg.no_version") : chosen,
                            mono: !(installed is { Version.Length: 0 } || unlisted));
                    else EditorGUI.Row(paper, "pm_gd_ver", Loc.Get("pkg.version"), () =>
                    {
                        int index = Math.Max(0, versions.ToList().FindIndex(x => x.Equals(chosen, StringComparison.OrdinalIgnoreCase)));
                        DropdownBuilder<int> dd = Origami.Dropdown(paper, "pm_gd_ver_dd", index, i => _galleryVersion[result.Id] = versions[i],
                            [.. versions.Select(x => installed != null && x.Equals(installed.Version, StringComparison.OrdinalIgnoreCase)
                                ? Loc.Get("pkg.choice_current", new { label = x }) : x)]);
                        if (versions.Count > 12) dd.Searchable(Loc.Get("pkg.find_version"));
                        // Not changed while a change to the package runs, as in the installed package's picker. (A
                        // version fixed above the project is a plain row instead.)
                        bool fixedHere = busy;
                        if (fixedHere) Origami.BeginReadOnly();
                        try { dd.Show(); }
                        finally { if (fixedHere) Origami.EndReadOnly(); }
                    });
                    InfoRow(paper, "pm_gd_latest", Loc.Get("pkg.latest"), result.Version, mono: true);
                    if (cpmNote != null) EditorGUI.Note(paper, "pm_gd_cpm", cpmNote);
                    if (installed == null)
                        SwitchRow(paper, "pm_gd_ed", EditorIcons.PenRuler, Loc.Get("pkg.editor_only_title"),
                            editorOnly ? Loc.Get("pkg.editor_only_on") : Loc.Get("pkg.editor_only_off"),
                            editorOnly, x => { if (x) _galleryEditorOnly.Add(result.Id); else _galleryEditorOnly.Remove(result.Id); }, busy, font, disabledTip: GalleryBusyTip(op, busy));
                    else
                        InfoRow(paper, "pm_gd_scope", Loc.Get("pkg.section_scope"),
                            installed.EditorOnly ? Loc.Get("pkg.scope_editor") : Loc.Get("pkg.scope_all"));
                }, EditorIcons.Tag);

                EditorGUI.Note(paper, "pm_gd_note", Loc.Get("pkg.gallery_note"));
            }
        });
    }

    // Back to the project's list with the package selected, the way the gallery's "installed" note promises.
    private void GoToInstalled(string name)
    {
        _scope = Scope.Project;
        _filter = "";
        _selected = name;
        _collapsed.Clear();
        _revealSelection = true;
    }

    private static string FormatCount(long count) => count switch
    {
        >= 1_000_000_000 => $"{count / 1_000_000_000.0:0.#}B",
        >= 1_000_000 => $"{count / 1_000_000.0:0.#}M",
        >= 1_000 => $"{count / 1_000.0:0.#}K",
        _ => count.ToString(),
    };
}
