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

using Color = System.Drawing.Color;
using TextAlignment = Prowl.PaperUI.TextAlignment;

namespace Prowl.Editor.GUI.Panels;

public sealed partial class PackageManagerPanel
{
    // Typing waits this long before searching, so a search runs per pause rather than per key.
    private static readonly TimeSpan s_searchDelay = TimeSpan.FromMilliseconds(350);

    // The gallery browses one source's catalog; a source without one, or switched off, shows why instead.
    private string _galleryScheme = "nuget";
    private string GalleryScheme => _galleryScheme;
    private const int SearchPageSize = 30;

    private string _galleryQuery = "";
    private bool _includePrerelease;
    private DateTime _searchDue = DateTime.MinValue;
    private CancellationTokenSource? _searchCancel;
    private Task<IReadOnlyList<CatalogEntry>>? _searchTask;
    private (string Query, bool PreRelease)? _searched;
    private IReadOnlyList<CatalogEntry> _results = [];
    private string _resultsQuery = "";
    private string? _searchError;
    private string? _gallerySelected;
    private readonly Dictionary<string, string> _galleryVersion = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PackageOperation> _galleryAdds = new(StringComparer.OrdinalIgnoreCase);
    private readonly FetchCache<IReadOnlyList<string>> _galleryVersions = new();
    private string? _settledSpec;
    private DateTime _settledSince;

    // Whether a gallery result has stayed selected long enough to look up its versions, so moving through the list doesn't.
    private bool Settled(string spec)
    {
        if (!string.Equals(_settledSpec, spec, StringComparison.OrdinalIgnoreCase))
        {
            _settledSpec = spec;
            _settledSince = DateTime.UtcNow;
        }
        return DateTime.UtcNow - _settledSince >= s_searchDelay;
    }

    /// <summary>One fetch per key. A failed one is tried again once <see cref="FailedRetry"/> has passed, a canceled one at once.</summary>
    internal sealed class FetchCache<T>
    {
        private readonly Dictionary<string, (Task<T> Task, DateTime Started)> _entries = new(StringComparer.OrdinalIgnoreCase);

        public Task<T>? Peek(string key) => _entries.TryGetValue(key, out (Task<T> Task, DateTime Started) entry) ? entry.Task : null;

        public Task<T> Get(string key, Func<Task<T>> start)
        {
            if (_entries.TryGetValue(key, out (Task<T> Task, DateTime Started) entry)
                && !entry.Task.IsCanceled && !(entry.Task.IsFaulted && DateTime.UtcNow - entry.Started > s_failedRetry))
                return entry.Task;
            Task<T> task = Observed(start());
            _entries[key] = (task, DateTime.UtcNow);
            return task;
        }
    }

    private static readonly TimeSpan s_failedRetry = TimeSpan.FromSeconds(30);

    // Why the gallery can't be browsed, or null when it can: its source is switched off or has no catalog.
    private string? GalleryUnavailable()
    {
        if (!PackageSources.IsEnabled(GalleryScheme)) return Loc.Get("pkg.gallery_off");
        try { return PackageSources.For(GalleryScheme + ":") is IPackageCatalog ? null : Loc.Get("pkg.gallery_unavailable"); }
        catch (PackageException) { return Loc.Get("pkg.gallery_unavailable"); }
    }

    // The sources that have a catalog to browse, switched on.
    private static List<string> CatalogSchemes()
        => [.. PackageSources.Switchable().Where(s => s is IPackageCatalog && PackageSources.IsEnabled(s.Scheme)).Select(s => s.Scheme)];

    private void SelectGalleryScheme(string scheme)
    {
        if (scheme == _galleryScheme) return;
        _galleryScheme = scheme;
        CancelSearch();
        _searchTask = null;
        _results = [];
        _resultsQuery = "";
        _searchError = null;
        _gallerySelected = null;
        _searched = null;
        _searchDue = DateTime.MinValue;
    }

    private static Color CatalogColor(string scheme) => scheme == "nuget" ? NuGetColor : GitHubColor;

    // A catalog entry's package name: the spec without its scheme.
    private static string NameOf(CatalogEntry entry) => PackageSources.AddressOf(entry.Spec);

    // The installed package that is the same as a catalog entry, whatever its spelling, as the add dialog finds it: one the
    // lock no longer lists doesn't count, and a local copy of it does.
    private static InstalledPackage? InstalledFor(PackageManager manager, CatalogEntry entry)
    {
        if (IdentityOf(entry.Spec) is not { } identity) return null;
        return manager.Packages.FirstOrDefault(p => p.Spec.Length > 0 && p.State != FolderState.Unlisted && IdentityOf(p.Spec) == identity)
            ?? manager.Packages.FirstOrDefault(p => p.IsLocalCopy && p.Origin != null && IdentityOf(p.Origin) == identity);
    }

    /// <summary>Says which package a spec is, or null when its source is unknown or switched off.</summary>
    internal static string? IdentityOf(string spec)
    {
        // Asked for every row each frame, so a source that is off or unknown is checked for rather than thrown about.
        if (PackageSources.SchemeOf(spec) is not { } scheme || !PackageSources.IsEnabled(scheme) || PackageSources.Find(scheme) is not { } source) return null;
        try { return source.Identity(spec); }
        catch (PackageException) { return null; }
    }

    private void SetGalleryQuery(string query)
    {
        _galleryQuery = query;
        _searchDue = DateTime.UtcNow + s_searchDelay;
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
                if (_gallerySelected == null || !_results.Any(r => r.Spec.Equals(_gallerySelected, StringComparison.OrdinalIgnoreCase)))
                    _gallerySelected = _results.Count > 0 ? _results[0].Spec : null;
            }
            else if (!done.IsCanceled)
            {
                _searchError = done.Exception?.GetBaseException() switch
                {
                    System.Net.Http.HttpRequestException => Loc.Get("pkg.source_unreachable", new { source = SchemeLabel(GalleryScheme) }),
                    { } ex => ex.Message,
                    null => Loc.Get("pkg.source_unreachable", new { source = SchemeLabel(GalleryScheme) }),
                };
            }
        }

        // The chosen source is kept to one that can still be browsed.
        List<string> schemes = CatalogSchemes();
        if (schemes.Count > 0 && !schemes.Contains(_galleryScheme, StringComparer.OrdinalIgnoreCase)) SelectGalleryScheme(schemes[0]);

        // An empty query lists the catalog's popular packages, which is a fair place to start browsing.
        if (GalleryUnavailable() != null) return;
        (string, bool) wanted = (_galleryQuery.Trim(), _includePrerelease);
        if (DateTime.UtcNow < _searchDue || _searched == wanted) return;

        _searched = wanted;
        CancelSearch();
        _searchCancel = new CancellationTokenSource();
        try { _searchTask = Observed(manager.SearchAsync(GalleryScheme, wanted.Item1, wanted.Item2, 0, SearchPageSize, _searchCancel.Token)); }
        catch (PackageException ex) { _searchTask = Task.FromException<IReadOnlyList<CatalogEntry>>(ex); }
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
        const float HeaderH = 34f;

        // Why nothing can be added, above the results as above the project's list, where the tooltips point.
        if (manager.LoadError is { } loadError)
        {
            using (paper.Column("pm_gl_banner").Height(UnitValue.Auto).Padding(0, 0, 8, 0)
                .OnPostLayout((_, rect) => _galleryBannerH = (float)rect.Size.Y).Enter())
                DrawLoadError(paper, manager, loadError);
            height = Math.Max(0f, height - _galleryBannerH);
        }
        else _galleryBannerH = 0f;

        using (paper.Row("pm_gl_head").Height(HeaderH).Padding(12, 8, 0, 0).Gap(8).Enter())
        {
            // The caption describes the results on screen, which stay up while the next search runs.
            // A full page means nuget.org has more: the caption says these are the best matches, not all of them.
            string popular = GalleryScheme == "nuget" ? Loc.Get("pkg.popular_on_nuget", new { count = SearchPageSize })
                : Loc.Get("pkg.popular_on_source", new { count = SearchPageSize, source = SchemeLabel(GalleryScheme) });
            string caption = _resultsQuery.Length == 0 ? popular
                : _results.Count >= SearchPageSize ? Loc.Get("pkg.top_results", new { count = _results.Count })
                : Loc.GetPlural("pkg.results", _results.Count);
            paper.Box("pm_gl_cap").Width(UnitValue.StretchOne).Height(HeaderH).IsNotInteractable()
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

        float listH = Math.Max(0f, height - HeaderH - 1f);
        if (GalleryUnavailable() is { } unavailable)
        {
            DrawCenteredMessage(paper, "pm_gl_off", EditorIcons.Globe, Loc.Get("pkg.gallery_unavailable_title"), unavailable, listH, null);
            return;
        }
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
        List<string> ids = [.. _results.Select(r => r.Spec)];
        if (Navigate(paper, ids, ref _gallerySelected))
        {
            float top = GalleryPad + ids.FindIndex(r => r.Equals(_gallerySelected, StringComparison.OrdinalIgnoreCase)) * (RowH + GalleryRowGap);
            Origami.ScrollIntoView("pm_gl_scroll", top - GalleryPad, top + RowH + GalleryPad);
        }

        Origami.ScrollView(paper, "pm_gl_scroll", width, listH).Body(() =>
        {
            using (paper.Column("pm_gl_rows").Height(UnitValue.Auto).Padding(GalleryPad, GalleryPad, GalleryPad, GalleryPad).Enter())
                foreach (CatalogEntry result in _results)
                    DrawResultRow(paper, font, manager, result);
        });
    }

    private const float GalleryPad = 6f;
    private const float GalleryRowGap = 2f;

    private void DrawResultRow(Paper paper, FontFile font, PackageManager manager, CatalogEntry result)
    {
        bool selected = result.Spec.Equals(_gallerySelected, StringComparison.OrdinalIgnoreCase);
        InstalledPackage? installed = InstalledFor(manager, result);
        FontFile semi = EditorTheme.FontSemiBold ?? font;
        FontFile mono = EditorTheme.FontMono ?? font;
        string id = $"pm_gr_{NameOf(result)}";

        using (paper.Row(id).Height(RowH).Padding(8, 10, 0, 0).Gap(10).Margin(0, 0, 0, GalleryRowGap)
            .Rounded(Origami.Current.Metrics.Rounding)
            .BackgroundColor(selected ? EditorTheme.Selected : System.Drawing.Color.Transparent)
            .BorderColor(selected && _listFocused ? EditorTheme.WithAlpha(EditorTheme.AccentText, 150) : System.Drawing.Color.Transparent).BorderWidth(1)
            .Hovered.BackgroundColor(selected ? EditorTheme.Selected : EditorTheme.Hover).End()
            .Cursor(PaperCursor.Pointer)
            .OnClick(result.Spec, (r, _) => _gallerySelected = r)
            .Enter())
        {
            Badge(paper, $"{id}_ic", EditorIcons.Cube, CatalogColor(GalleryScheme), 28f, image: result.IconUrl);

            using (paper.Column($"{id}_txt").Width(UnitValue.StretchOne).Height(UnitValue.Auto)
                .Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Gap(1).IsNotInteractable().Enter())
            {
                using (paper.Row($"{id}_tr").Height(18).Gap(5).IsNotInteractable().Enter())
                {
                    paper.Box($"{id}_t").Width(UnitValue.Auto).Height(18).IsNotInteractable()
                        .Text(result.Title, semi).TextColor(EditorTheme.Ink500)
                        .FontSize(EditorTheme.FontSize).Alignment(TextAlignment.MiddleLeft).TextTruncate();
                }
                paper.Box($"{id}_a").Height(15).IsNotInteractable()
                    .Text(result.Downloads is { } count ? Loc.Get("pkg.by_downloads", new { authors = result.Author, downloads = FormatCount(count) })
                        : result.Stars is { } stars ? Loc.Get("pkg.by_stars", new { authors = result.Author, stars = FormatCount(stars) })
                        : Loc.Get("pkg.by", new { authors = result.Author }), font)
                    .TextColor(EditorTheme.Ink300).FontSize(EditorTheme.FontSizeSmall - 1f).Alignment(TextAlignment.MiddleLeft).TextTruncate();
            }

            using (paper.Column($"{id}_meta").Width(UnitValue.Auto).Height(UnitValue.Auto)
                .Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Gap(3).Enter())
            {
                if (result.LatestVersion.Length > 0)
                    paper.Box($"{id}_v").Width(UnitValue.Auto).Height(16).Margin(UnitValue.StretchOne, 0, 0, 0).IsNotInteractable()
                    .Text(result.LatestVersion, mono).TextColor(EditorTheme.Ink400)
                    .FontSize(EditorTheme.FontSizeSmall - 1f).Alignment(TextAlignment.MiddleRight);
                if (installed != null)
                    using (paper.Row($"{id}_inst_r").Width(UnitValue.Auto).Height(17).Margin(UnitValue.StretchOne, 0, 0, 0).Enter())
                        Pill(paper, $"{id}_inst", installed.Version.Length > 0 ? Loc.Get("pkg.installed_version", new { version = installed.Version })
                            : Loc.Get("pkg.installed_no_version"), installed.Version.Length > 0 ? EditorTheme.Green400 : EditorTheme.Amber400, font);
            }
        }
    }

    // ================================================================
    //  Result detail
    // ================================================================

    private void DrawGalleryDetail(Paper paper, FontFile font, PackageManager manager, float width, float height)
    {
        // While the list shows a failed search, the detail does not go on showing a result from before it.
        CatalogEntry? result = GalleryUnavailable() != null || _searchError != null && !IsSearching ? null
            : _results.FirstOrDefault(r => r.Spec.Equals(_gallerySelected, StringComparison.OrdinalIgnoreCase));
        if (result == null)
        {
            DrawCenteredMessage(paper, "pm_gd_none", EditorIcons.Globe, Loc.Get("pkg.gallery_intro_title"), Loc.Get("pkg.gallery_intro_body"), height, null);
            return;
        }

        InstalledPackage? installed = InstalledFor(manager, result);
        if (_galleryAdds.GetValueOrDefault(result.Spec) is { IsDone: true }) _galleryAdds.Remove(result.Spec);
        PackageOperation? op = installed != null ? manager.OperationFor(installed.Name) : _galleryAdds.GetValueOrDefault(result.Spec) is { IsDone: false } adding ? adding : null;
        bool busy = op != null || !CanChange(manager);
        bool narrow = width < NarrowDetail;
        FontFile semi = EditorTheme.FontSemiBold ?? font;
        string name = NameOf(result);

        // The versions come from the source's plain version list, newest first.
        bool settled = Settled(result.Spec);
        Task<IReadOnlyList<string>>? fetch = settled ? _galleryVersions.Get(result.Spec, () => GalleryVersions(manager, result.Spec)) : _galleryVersions.Peek(result.Spec);
        IReadOnlyList<ReleaseInfo> releases = ReleasesFor(result.Spec, out string? releaseProblem, settled);
        bool PreRelease(string v) => ReleaseOf(releases, v)?.PreRelease ?? (PackageVersion.TryParse(v, out PackageVersion pv) && pv.IsPreRelease);
        List<string> versions = fetch is { IsCompletedSuccessfully: true } ? [.. fetch.Result.Where(v => _includePrerelease || !PreRelease(v))] : [];
        // A catalog that gives no latest version (GitHub) offers the default branch too, as the add dialog does.
        if (result.LatestVersion.Length == 0) versions.Insert(0, "");
        else if (versions.Count == 0) versions = [result.LatestVersion];

        // An unlisted version is never the default.
        IEnumerable<string> listed = versions.Where(v => v.Length > 0 && ReleaseOf(releases, v)?.Listed != false);
        // A repository package with no pin is on the default branch, written "".
        bool onDefaultBranch = installed != null && IsRepository(installed) && installed.Pin == null;
        string have = installed == null ? "" : onDefaultBranch ? "" : installed.Pin ?? installed.Version;
        // A branch, commit or range it is pinned to is offered too, so the picker shows where the package is.
        if (have.Length > 0 && !versions.Contains(have, StringComparer.OrdinalIgnoreCase)) versions.Insert(0, have);
        string fallback = have.Length > 0 || onDefaultBranch ? have : PackageVersion.Latest(listed, _includePrerelease) ?? result.LatestVersion;
        string chosen = _galleryVersion.TryGetValue(result.Spec, out string? v) && versions.Contains(v) ? v : fallback;
        // A range or branch names no one version: the one installed stands in for it where an exact version is needed.
        string exact = chosen.Length == 0 || PackageVersion.TryParse(chosen, out _) || installed == null ? chosen : installed.Version;

        void Actions()
        {
            if (installed == null)
                Origami.Button(paper, "pm_gd_add", Loc.Get("pkg.add_to_project"), () =>
                    {
                        _galleryVersion.Remove(result.Spec);
                        PackageOperation add = manager.Add(result.Spec, chosen.Length == 0 ? null : chosen);
                        _galleryAdds[result.Spec] = add;
                        SelectWhenDone(add);
                    })
                    .Primary().Small().LeadingIcon(EditorIcons.Plus).Disabled(busy).Loading(op != null)
                    .Tooltip(busy ? GalleryBusyTip(op, busy) : "").Show();
            else
            {
                // A local copy is the project's own now: it is gone to, not switched.
                if (!installed.IsLocalCopy && !chosen.Equals(have, StringComparison.OrdinalIgnoreCase))
                    Origami.Button(paper, "pm_gd_change", Loc.Get("pkg.switch_to", new { version = chosen.Length == 0 ? Loc.Get("pkg.default_branch_short") : chosen }),
                            () => ConfirmChangeVersion(manager, installed, manager.StatusOf(installed.Name), chosen.Length == 0 ? null : chosen))
                        .Primary().Small().Disabled(busy).Loading(op != null)
                        .Tooltip(GalleryBusyTip(op, busy)).Show();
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
                        Badge(paper, "pm_gd_badge", EditorIcons.Cube, CatalogColor(GalleryScheme), 40f, SchemeLabel(GalleryScheme), result.IconUrl);
                        using (paper.Column("pm_gd_titles").Width(UnitValue.StretchOne).Height(UnitValue.Auto).Gap(4)
                            .Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                        {
                            paper.Box("pm_gd_title").Height(UnitValue.Auto).IsNotInteractable()
                                .Text(result.Title, semi).TextColor(EditorTheme.Ink500).FontSize(EditorTheme.FontSizeLarge)
                                .Alignment(TextAlignment.MiddleLeft).Wrap(TextWrapMode.Wrap);
                            using (paper.Row("pm_gd_sub").Height(18).Gap(6).Enter())
                            {
                                paper.Box("pm_gd_by").Width(UnitValue.Auto).Height(18).IsNotInteractable()
                                    .Text(Loc.Get("pkg.by", new { authors = result.Author }), font).TextColor(EditorTheme.Ink300)
                                    .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft);
                                if (result.Downloads is { } downloads)
                                    Pill(paper, "pm_gd_dl", Loc.Get("pkg.downloads", new { downloads = FormatCount(downloads) }), EditorTheme.Ink400, font);
                                else if (result.Stars is { } stars)
                                    Pill(paper, "pm_gd_stars", Loc.Get("pkg.stars", new { stars = FormatCount(stars) }), EditorTheme.Ink400, font);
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
                DrawVulnerabilities(paper, "pm_gd_vuln", name, releases, exact);

                if (installed is { Version.Length: > 0 })
                    Callout(paper, "pm_gd_inst", EditorIcons.CircleCheck, EditorTheme.Green400, Loc.Get("pkg.gallery_installed", new { version = installed.Version }), null);

                if (!string.IsNullOrWhiteSpace(result.Description))
                    paper.Box("pm_gd_desc").Height(UnitValue.Auto).Margin(Gutter, Gutter, 0, 0).IsNotInteractable()
                        .Text(result.Description, font).TextColor(EditorTheme.Ink400).FontSize(EditorTheme.FontSize)
                        .Wrap(TextWrapMode.Wrap).Alignment(TextAlignment.Left);

                using (paper.Row("pm_gd_links").Height(24).Padding(Gutter, Gutter, 0, 0).Gap(14).Enter())
                    if (GalleryScheme == "nuget")
                        LinkButton(paper, "pm_gd_l_ng", EditorIcons.ArrowUpRightFromSquare, Loc.Get("pkg.view_on_nuget"),
                            () => EditorUtils.OpenUrl(NuGetClient.GalleryUrl(name, exact)), font);
                    else
                        LinkButton(paper, "pm_gd_l_gh", EditorIcons.ArrowUpRightFromSquare, Loc.Get("pkg.view_on_github"),
                            () => EditorUtils.OpenUrl("https://github.com/" + name), font);

                EditorGUI.Group(paper, "pm_gd_opts", installed == null ? Loc.Get("pkg.section_add") : Loc.Get("pkg.section_version"), () =>
                {
                    EditorGUI.Row(paper, "pm_gd_ver", Loc.Get("pkg.version"), () =>
                    {
                        int index = Math.Max(0, versions.ToList().FindIndex(x => x.Equals(chosen, StringComparison.OrdinalIgnoreCase)));
                        DropdownBuilder<int> dd = Origami.Dropdown(paper, "pm_gd_ver_dd", index, i => _galleryVersion[result.Spec] = versions[i],
                            [.. versions.Select(x => VersionLabel(x, ReleaseOf(releases, x), installed != null && x.Equals(have, StringComparison.OrdinalIgnoreCase)))]);
                        if (versions.Count > 12) dd.Searchable(Loc.Get("pkg.find_version"));
                        // Not changed while a change to the package runs, as in the installed package's picker.
                        if (busy) Origami.BeginReadOnly();
                        try { dd.Show(); }
                        finally { if (busy) Origami.EndReadOnly(); }
                    });
                    if (result.LatestVersion.Length > 0) InfoRow(paper, "pm_gd_latest", Loc.Get("pkg.latest"), result.LatestVersion, mono: true);
                    DrawReleaseNotes(paper, "pm_gd_rel", releases, exact, releaseProblem);
                }, EditorIcons.Tag);

                EditorGUI.Note(paper, "pm_gd_note", GalleryScheme == "nuget" ? Loc.Get("pkg.gallery_note") : Loc.Get("pkg.gallery_note_repo"));
            }
        });
    }

    // ================================================================
    //  Releases: notes and marks for the version pickers, from a source that can list them
    // ================================================================

    private readonly FetchCache<IReadOnlyList<ReleaseInfo>> _releaseFetches = new();

    // The releases of a package's source, empty until they arrive or when the source has none to give. A rate limited
    // answer is returned as the problem, so it is shown as such rather than as a missing list.
    private IReadOnlyList<ReleaseInfo> ReleasesFor(string spec, out string? problem, bool start = true)
    {
        problem = null;
        if (spec.Length == 0) return [];
        Task<IReadOnlyList<ReleaseInfo>>? fetch = start ? _releaseFetches.Get(spec, () => StartReleases(spec)) : _releaseFetches.Peek(spec);
        if (fetch == null) return [];
        if (fetch.IsCompletedSuccessfully) return fetch.Result;
        if (fetch.IsFaulted && fetch.Exception?.GetBaseException() is PackageRateLimitException limited) problem = limited.Message;
        return [];
    }

    // A source that lists releases has every version in that list too, so the gallery asks it once rather than twice.
    private Task<IReadOnlyList<string>> GalleryVersions(PackageManager manager, string spec)
    {
        bool browsesReleases;
        try { browsesReleases = PackageSources.For(spec) is IReleaseBrowser; }
        catch (PackageException) { browsesReleases = false; }
        if (!browsesReleases) return FetchVersions(manager, spec);
        return VersionsOf(_releaseFetches.Get(spec, () => StartReleases(spec)));

        static async Task<IReadOnlyList<string>> VersionsOf(Task<IReadOnlyList<ReleaseInfo>> releases)
            => [.. PackageVersion.NewestFirst((await releases).Select(r => r.Version))];
    }

    private static Task<IReadOnlyList<ReleaseInfo>> StartReleases(string spec)
    {
        try
        {
            IPackageSource source = PackageSources.For(spec);
            return source is IReleaseBrowser browser
                ? browser.ListReleasesAsync(source.Normalize(spec), CancellationToken.None)
                : Task.FromResult<IReadOnlyList<ReleaseInfo>>([]);
        }
        catch (PackageException ex) { return Task.FromException<IReadOnlyList<ReleaseInfo>>(ex); }
    }

    private static ReleaseInfo? ReleaseOf(IReadOnlyList<ReleaseInfo> releases, string version)
        => releases.FirstOrDefault(r => r.Version.Equals(version, StringComparison.OrdinalIgnoreCase));

    // The version as the picker lists it, with what its release says about it.
    private static string VersionLabel(string version, ReleaseInfo? release, bool current)
    {
        string label = version.Length == 0 ? Loc.Get("pkg.default_branch") : version;
        if (release != null)
            label += release.IsTag ? Loc.Get("pkg.release_tag") : !release.Listed ? Loc.Get("pkg.release_unlisted") : release.PreRelease ? Loc.Get("pkg.release_prerelease") : "";
        return current ? Loc.Get("pkg.choice_current", new { label }) : label;
    }

    // A known vulnerability of a version, in NuGet's own words, as a yellow card at the top.
    private static void DrawVulnerabilities(Paper paper, string id, string package, IReadOnlyList<ReleaseInfo> releases, string version)
    {
        if (ReleaseOf(releases, version)?.Vulnerabilities is not { Count: > 0 } found) return;
        for (int i = 0; i < found.Count; i++)
            Callout(paper, $"{id}_{i}", EditorIcons.TriangleExclamation, EditorTheme.Amber400, found[i].Message(package, version), null);
    }

    private const int NotesLimit = 700;

    // What the release of the picked version says: its title, date and notes, or why they could not be had.
    private static void DrawReleaseNotes(Paper paper, string id, IReadOnlyList<ReleaseInfo> releases, string version, string? problem)
    {
        if (problem != null)
        {
            EditorGUI.Note(paper, id + "_limit", problem);
            return;
        }
        if (ReleaseOf(releases, version) is not { } release) return;

        var lines = new List<string>();
        if (release.Title.Length > 0 && !release.Title.Equals(release.Version, StringComparison.OrdinalIgnoreCase)) lines.Add(release.Title);
        if (release.Published is { } when) lines.Add(Loc.Get("pkg.release_published", new { date = when.ToLocalTime().ToString("yyyy-MM-dd") }));
        string notes = release.Notes.Trim();
        if (notes.Length > NotesLimit) notes = notes[..NotesLimit].TrimEnd() + "...";
        if (notes.Length > 0) lines.Add(notes);
        if (lines.Count > 0) EditorGUI.Note(paper, id + "_notes", string.Join("\n", lines));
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
