using System;
using System.Collections.Generic;
using System.IO;

using Prowl.Editor.Core;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.Migration;
using Prowl.Editor.Projects;
using Prowl.Editor.Theming;
using Prowl.Editor.Utils;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Quill;
using Prowl.Rosetta;
using Prowl.Vector;

using static Prowl.Editor.GUI.EditorGUI;

using Color = System.Drawing.Color;

namespace Prowl.Editor.GUI;

/// <summary>
/// Full-screen project launcher shown at startup before the editor loads.
/// Shows recent projects, and allows creating/opening projects.
/// </summary>
public static class ProjectLauncher
{
    /// <summary> Gets whether the project launcher is currently open. </summary>
    public static bool IsOpen { get; private set; } = true;

    private static string s_newProjectName = "Untitled";
    private static string s_newProjectPath = "";
    private static string s_search = "";
    private static int s_tab;   // 0 = Recent, 1 = New Project
    private static float s_animTime;
    private static NebulaBackground? s_nebula;

    // Favorite-star icon in both Font Awesome weights: outline when unfavored, filled when favored.
    // EditorGlyphIcon resolves the face at draw time, so building these before fonts load is fine.
    private static readonly IOrigamiIcon s_starOutline = new EditorGlyphIcon(EditorIcons.Star, weight: GlyphWeight.Outline);
    private static readonly IOrigamiIcon s_starSolid = new EditorGlyphIcon(EditorIcons.Star, weight: GlyphWeight.Solid);

    private const float TS = 1.4f;

    private static Color Col(int r, int g, int b, float a = 1f) => Color.FromArgb((int)Math.Round(a * 255), r, g, b);
    private static Color WinGlass => EditorTheme.WithAlpha(EditorTheme.Neutral300, 184);
    private static Color Raised => EditorTheme.WithAlpha(EditorTheme.Neutral400, 204);
    private static Color Bd => Color.FromArgb(33, EditorTheme.Accent.R, EditorTheme.Accent.G, EditorTheme.Accent.B);
    private static Color InputBd => Color.FromArgb(41, EditorTheme.Accent.R, EditorTheme.Accent.G, EditorTheme.Accent.B);
    private static Color CardBg => Col(255, 255, 255, 0.025f);
    private static OrigamiMetrics M => Origami.Current.Metrics;

    // Cycled tip strip drawn at the bottom of the launcher background.
    private static readonly string[] s_tipKeys =
    [
        "launcher.tip.orbit",
        "launcher.tip.dolly",
        "launcher.tip.pan",
        "launcher.tip.fly",
        "launcher.tip.fly_speed",
        "launcher.tip.fly_updown",
        "launcher.tip.focus",
        "launcher.tip.gizmos",
        "launcher.tip.snap",
        "launcher.tip.duplicate",
        "launcher.tip.rename",
        "launcher.tip.math",
        "launcher.tip.math_ops",
        "launcher.tip.drag_asset",
        "launcher.tip.orient_cube",
        "launcher.tip.undo",
        "launcher.tip.discord",
        "launcher.tip.assignref",
        "launcher.tip.pingref",
        "launcher.tip.pickref",
        "launcher.tip.go_to_component",
        "launcher.tip.create_menu",
        "launcher.tip.component_menu",
        "launcher.tip.escape_unlock",
        "launcher.tip.nuget",
    ];

    private const float TipDuration = 8f;
    private const float TipFadeTime = 0.45f;
    private static int s_tipIndex;
    private static float s_tipTimer;

    private static readonly Dictionary<string, string> s_versions = [];

    /// <summary> Sets the default new-project path and resets the launcher to its initial state. </summary>
    public static void Initialize()
    {
        s_newProjectPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Prowl Projects");
        IsOpen = true;
        s_tab = 0;
        s_animTime = 0;
        s_tipIndex = Random.Shared.Next(s_tipKeys.Length);
        s_tipTimer = 0;
        s_versions.Clear();
    }

    internal static string VersionOf(string path)
    {
        if (!s_versions.TryGetValue(path, out string? version))
        {
            // An unreadable .prowl file is reported when the project is opened
            try { version = Project.ReadVersion(path); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { version = ""; }
            s_versions[path] = version;
        }
        return version;
    }

    private static void AdvanceTip()
    {
        s_tipIndex = (s_tipIndex + 1) % s_tipKeys.Length;
        s_tipTimer = 0;
    }

    /// <summary> Whether the launcher last closed on a project it had just created, rather than one that already existed. </summary>
    public static bool ClosedOnNewProject { get; private set; }

    /// <summary> Closes the project launcher. </summary>
    public static void Close()
    {
        IsOpen = false;
        ClosedOnNewProject = false;
    }

    /// <summary> Draws the project launcher window and its contents. Has no effect if IsOpen is false and forceDraw is false. </summary>
    public static void Draw(Paper paper, float dt, bool forceDraw = false)
    {
        if (!IsOpen && !forceDraw) return;
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;

        s_animTime += dt;

        float w = paper.ScreenRect.Size.X;
        float h = paper.ScreenRect.Size.Y;

        // Animated Nebula backdrop.
        s_nebula ??= new NebulaBackground(paper);
        NebulaBackground.DrawEditorBackground(paper, s_nebula, "pl_bg", w, h, dt, showStarsAndComets: true);

        using (paper.Box("pl_container").PositionType(PositionType.SelfDirected).Position(0, 0).Size(w, h).Enter())
        using (paper.Column("pl_window")
            .Width(940).Height(620)
            .Margin(UnitValue.StretchOne)
            .BackgroundColor(WinGlass)
            .BackdropBlur(22)
            .BorderColor(Bd).BorderWidth(1)
            .Rounded(M.ContainerRounding)
            .DropShadow(0, 16, 44, -8, Col(0, 0, 0, 0.9f))
            .Clip()
            .Enter())
        {
            Header(paper, font);
            EditorGUI.Divider(paper, "pl_head_div");
            if (s_tab == 0) RecentBody(paper, font);
            else NewProjectBody(paper, font);
        }
    }

    // ---- Header (brand + tab pills) ---------------------------------
    private static void Header(Paper p, Scribe.FontFile font)
    {
        Scribe.FontFile display = EditorTheme.FontDisplay ?? EditorTheme.DefaultBoldFont ?? font;

        using (p.Row("pl_header").Height(64).Padding(26, 0).Enter())
        {
            using (p.Box("pl_logo").Width(60).Height(60).Margin(0, UnitValue.StretchOne).Enter())
                p.Draw((vg, r) => EditorIcons.ProwlLogo.Draw(vg, r, EditorTheme.Ink500, 1f));

            // Wordmark scaled up to fill the header height (version line removed), vertically centered.
            p.Box("pl_prowl").Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(13, 0, UnitValue.StretchOne, UnitValue.StretchOne)
                .Text("PROWL", EditorTheme.FontLogo ?? display).FontSize(30f * TS).LetterSpacing(6f).TextColor(EditorTheme.Ink500).Alignment(TextAlignment.MiddleLeft);

            p.Box("pl_hspacer");

            using (p.Row("pl_lang_wrap").Width(UnitValue.Auto).Height(34).Margin(0, 10, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                LanguageDropdown(p, font);

            using (p.Row("pl_tabs").Width(UnitValue.Auto).Height(34).Margin(0, UnitValue.StretchOne)
                .BackgroundColor(EditorTheme.Glass).BorderColor(InputBd).BorderWidth(1).Rounded(M.ContainerRounding).Enter())
            {
                TabChip(p, Loc.Get("launcher.tab_recent"), 0);
                TabChip(p, Loc.Get("launcher.new_project"), 1);
            }
        }
    }

    // Language picker: globe + name + region chip + chevron trigger; rows show chip + name + a
    // checkmark on the current locale.
    private static void LanguageDropdown(Paper p, Scribe.FontFile font)
    {
        int cur = LocaleHelper.GetIndex(EditorSettings.Instance.Locale);
        var globe = new FontIcon(font, EditorIcons.Globe);

        int[] items = new int[LocaleHelper.Codes.Length];
        for (int i = 0; i < items.Length; i++) items[i] = i;

        Origami.Dropdown<int>(p, "pl_lang", cur, LocaleHelper.SetLocale, items)
            .Width(UnitValue.Auto).Height(34)
            .PopoverWidth(210).ItemHeight(30)
            .CustomTrigger(ctx =>
            {
                p.Box("pl_lang_ic").Width(20).Margin(12, 8, UnitValue.StretchOne, UnitValue.StretchOne).IsNotInteractable()
                    .Icon(p, globe, EditorTheme.Ink300, size: 15f);
                p.Box("pl_lang_nm").Width(UnitValue.Auto).Margin(0, 8, UnitValue.StretchOne, UnitValue.StretchOne).IsNotInteractable()
                    .Text(LocaleHelper.Names[cur], font).FontSize(13f * TS).TextColor(EditorTheme.Ink500).Alignment(TextAlignment.MiddleLeft);
                LangChip(p, "pl_lang_tag", LocaleHelper.Tags[cur], font);
                p.Box("pl_lang_chev").Width(16).Margin(6, 12, UnitValue.StretchOne, UnitValue.StretchOne).IsNotInteractable()
                    .Icon(p, new FontIcon(font, ctx.IsOpen ? EditorIcons.ChevronUp : EditorIcons.ChevronDown), EditorTheme.Ink300, size: 10f);
            })
            .ItemRender((i, ctx) =>
            {
                LangChip(p, $"pl_lang_r{i}_tag", LocaleHelper.Tags[i], font);
                p.Box($"pl_lang_r{i}_nm").IsNotInteractable()
                    .Text(LocaleHelper.Names[i], font).FontSize(12.5f * TS)
                    .TextColor(ctx.IsSelected ? EditorTheme.Ink500 : EditorTheme.Ink300).Alignment(TextAlignment.MiddleLeft);
                if (ctx.IsSelected)
                    p.Box($"pl_lang_r{i}_ck").Width(16).IsNotInteractable()
                        .Icon(p, new FontIcon(font, EditorIcons.Check), EditorTheme.Accent, size: 11f);
            })
            .Show();
    }

    // Small pill showing a language's region tag (e.g. "US"), sized to its text.
    private static void LangChip(Paper p, string id, string text, Scribe.FontFile font)
    {
        p.Box(id).Width(UnitValue.Auto).Height(17).Rounded(M.SmallRounding).Margin(5, UnitValue.StretchOne).Padding(6, 0)
            .BackgroundColor(Col(255, 255, 255, 0.06f)).BorderColor(EditorTheme.BorderSoft).BorderWidth(1)
            .IsNotInteractable()
            .Text(text, font).FontSize(9.5f * TS).TextColor(EditorTheme.Ink300).Alignment(TextAlignment.MiddleCenter);
    }

    private static void TabChip(Paper p, string label, int index)
    {
        bool on = s_tab == index;
        float leftM = index == 0 ? 3 : 4;
        float rightM = index == 1 ? 3 : 0;
        p.Box("pl_tab" + index).Width(UnitValue.Auto).Height(28).Rounded(M.Rounding)
            .Margin(leftM, rightM, UnitValue.StretchOne, UnitValue.StretchOne).Padding(14, 0)
            .BackgroundColor(on ? EditorTheme.Accent : Color.Transparent)
            .Text(label, EditorTheme.FontMedium ?? EditorTheme.DefaultFont)
            .FontSize(13f * TS).TextColor(on ? EditorTheme.Ink700 : EditorTheme.Ink300).Alignment(TextAlignment.MiddleCenter)
            .OnClick(_ => s_tab = index);
    }

    // ---- Recent tab -------------------------------------------------
    private static void RecentBody(Paper p, Scribe.FontFile font)
    {
        using (p.Column("pl_recent").Enter())
        {
            using (p.Row("pl_rbar").Height(58).Enter())
            {
                p.Box("pl_rtitle").Height(UnitValue.Auto).Margin(26, 0, UnitValue.StretchOne, UnitValue.StretchOne)
                    .Text(Loc.Get("launcher.recent_projects"), EditorTheme.FontSemiBold ?? font).FontSize(18f * TS).TextColor(EditorTheme.Ink500).Alignment(TextAlignment.MiddleLeft);

                using (p.Box("pl_search_wrap").Width(220).Height(34).Margin(0, UnitValue.StretchOne).Enter())
                    Origami.TextField(p, "pl_search", s_search, v => s_search = v)
                        .Search(Loc.Get("launcher.search"))
                        .Height(34).Show();

                using (p.Row("pl_open").Width(UnitValue.Auto).Height(34).Rounded(M.Rounding).Margin(9, 26, UnitValue.StretchOne, UnitValue.StretchOne)
                    .BackgroundColor(EditorTheme.Glass).BorderColor(InputBd).BorderWidth(1)
                    .Hovered.BorderColor(EditorTheme.BorderStrong).End()
                    .OnClick(_ => OpenProjectDialog())
                    .Enter())
                {
                    IconBox(p, "pl_oico", EditorIcons.FolderOpen_I, 15, EditorTheme.Ink300, 1.4f, 12);
                    p.Box("pl_otxt").Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(7, 13, UnitValue.StretchOne, UnitValue.StretchOne)
                        .Text(Loc.Get("launcher.open"), font).FontSize(13 * TS).TextColor(EditorTheme.Ink300).Alignment(TextAlignment.MiddleLeft);
                }
            }

            List<RecentProjectEntry> entries = RecentProjects.FavoritesFirst();
            bool searching = !string.IsNullOrWhiteSpace(s_search);
            if (searching)
            {
                string q = s_search.Trim();
                entries = entries.FindAll(e =>
                    e.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    e.Path.Contains(q, StringComparison.OrdinalIgnoreCase));
            }

            Origami.ScrollView(p, "pl_cards_sv", 938, 555 - 58).Padding(22, 22, 4, 22).ColSpacing(7).Body(() =>
            {
                if (entries.Count == 0)
                {
                    p.Box("pl_empty").Height(120)
                        .Text(Loc.Get(searching ? "launcher.no_results" : "launcher.no_recent"), font).FontSize(14f * TS).TextColor(EditorTheme.Ink300).Alignment(TextAlignment.MiddleCenter);
                    return;
                }
                for (int i = 0; i < entries.Count; i++)
                    Card(p, font, entries[i], i);
            });
        }
    }

    private static void Card(Paper p, Scribe.FontFile font, RecentProjectEntry entry, int i)
    {
        bool exists = Directory.Exists(entry.Path);
        Scribe.FontFile mono = EditorTheme.FontMono ?? font;

        using (p.Row("pl_card" + i).Height(70).Rounded(M.ContainerRounding)
            .BackgroundColor(CardBg).BorderColor(EditorTheme.BorderSoft).BorderWidth(1)
            .Transition(GuiProp.BackgroundColor, 0.15f)
            .Transition(GuiProp.BorderColor, 0.15f)
            .Transition(GuiProp.TranslateX, 0.15f)
            .Transition(GuiProp.BoxShadow, 0.2f)
            .Hovered
                .BackgroundColor(EditorTheme.Hover)
                .BorderColor(EditorTheme.BorderStrong)
                .Translate(3, 0)
                .Glow(0, 10, 26, -6, Color.FromArgb(140, EditorTheme.Purple400))
                .End()
            .OnClick(entry, (e, _) => TryOpenProject(e.Path))
            .Enter())
        {
            RecentCardContextMenu(p, "pl_cardctx" + i, entry, exists);

            // Favorite toggle: outline star normally, filled yellow when favored. Drawn with the FA
            // weight directly (solid vs regular) because the fallback chain otherwise always resolves
            // the star to its outline. No background unless hovered; StopEventPropagation keeps the
            // click off the card's open-project handler.
            bool fav = entry.Favorite;
            Color amber = EditorTheme.Amber400;
            using (p.Box("pl_fav" + i).Width(44).Height(44).Rounded(M.Rounding).Margin(16, 0, UnitValue.StretchOne, UnitValue.StretchOne)
                .Hovered.BackgroundColor(Col(255, 255, 255, 0.08f)).End()
                .StopEventPropagation()
                .OnClick(entry, (e, _) => RecentProjects.SetFavorite(e.Path, !e.Favorite))
                .Enter())
                p.Draw((vg, r) => DrawIcon(vg, r, fav ? s_starSolid : s_starOutline, 22, fav ? amber : Color.White, 1.5f));

            using (p.Column("pl_ci" + i).Height(UnitValue.Auto).Margin(15, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
            {
                using (p.Row("pl_cn" + i).Height(UnitValue.Auto).Enter())
                {
                    p.Box("pl_cname" + i).Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(0, UnitValue.StretchOne)
                        .Text(entry.Name, EditorTheme.FontSemiBold ?? font).FontSize(15 * TS).TextColor(exists ? EditorTheme.Ink500 : EditorTheme.Ink300).Alignment(TextAlignment.MiddleLeft);

                    // The version the project was saved with, amber when opening it migrates it (or a "missing" chip when the folder is gone).
                    if (exists)
                    {
                        string version = VersionOf(entry.Path);
                        bool current = EngineVersion.TryParse(version, out EngineVersion parsed) && parsed == Project.CurrentVersion;
                        p.Box("pl_cver" + i).Width(UnitValue.Auto).Height(UnitValue.Auto).Rounded(M.SmallRounding).Margin(9, 0, UnitValue.StretchOne, UnitValue.StretchOne).Padding(7, 3)
                            .BackgroundColor(current ? Raised : Color.FromArgb(90, EditorTheme.Amber400))
                            .Text(version.Length > 0 ? version : Loc.Get("launcher.version_unknown"), mono).FontSize(10 * TS)
                            .TextColor(current ? EditorTheme.Ink300 : EditorTheme.Amber400).Alignment(TextAlignment.MiddleCenter);
                    }
                    else
                        p.Box("pl_cmiss" + i).Width(UnitValue.Auto).Height(UnitValue.Auto).Rounded(M.SmallRounding).Margin(9, 0, UnitValue.StretchOne, UnitValue.StretchOne).Padding(7, 3)
                            .BackgroundColor(Color.FromArgb(128, EditorTheme.Red300))
                            .Text(Loc.Get("launcher.missing"), mono).FontSize(10 * TS).TextColor(EditorTheme.Red400).Alignment(TextAlignment.MiddleCenter);

                    p.Box("pl_cnsp" + i);
                }

                p.Box("pl_cp" + i).Height(UnitValue.Auto).MarginTop(5)
                    .Text(entry.Path, mono).FontSize(11.5f * TS).TextColor(EditorTheme.InkDim).Alignment(TextAlignment.MiddleLeft);
            }

            p.Box("pl_ct" + i).Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(8, 0, UnitValue.StretchOne, UnitValue.StretchOne)
                .Text(FormatTimeAgo(entry.LastOpened), font).FontSize(12 * TS).TextColor(EditorTheme.Ink300).Alignment(TextAlignment.MiddleRight);

            // Arrow, revealed on hover
            Color arrowCol = Color.FromArgb(p.IsParentHovered ? 255 : 0, EditorTheme.AccentText.R, EditorTheme.AccentText.G, EditorTheme.AccentText.B);
            using (p.Box("pl_carr" + i).Width(18).Height(18).Margin(10, 16, UnitValue.StretchOne, UnitValue.StretchOne).IsNotInteractable().Enter())
                p.Draw((vg, r) => DrawIcon(vg, r, EditorIcons.ArrowRight_I, 17, arrowCol, 1.6f));
        }
    }

    private static void RecentCardContextMenu(Paper p, string id, RecentProjectEntry entry, bool exists)
    {
        Origami.RightClickMenu(p, id, b =>
        {
            if (exists)
            {
                b.Item(Loc.Get("launcher.open"), () => TryOpenProject(entry.Path), icon: EditorIcons.FolderOpen);
                b.Item(Loc.Get("project.show_in_explorer"), () => EditorUtils.OpenFileSystemPath(entry.Path), icon: EditorIcons.FolderTree);
                b.Separator();
            }
            b.Item(Loc.Get("project.copy_path"), () => p.SetClipboard(entry.Path), icon: EditorIcons.Copy);
            b.Item(Loc.Get("launcher.remove_recent"), () => RecentProjects.Remove(entry.Path), icon: EditorIcons.Xmark);
            if (exists)
            {
                b.Separator();
                b.Item(Loc.Get("launcher.delete_project"), () => Origami.Confirm(
                    Loc.Get("launcher.delete_confirm_title"),
                    Loc.Get("launcher.delete_confirm_body", new { name = entry.Name }),
                    () =>
                    {
                        try
                        {
                            if (Directory.Exists(entry.Path))
                                Directory.Delete(entry.Path, true);
                            RecentProjects.Remove(entry.Path);
                        }
                        catch (Exception ex) { ReportError("launcher.delete_failed_title", $"Failed to delete '{entry.Name}': {ex}", ex); }
                    }), icon: EditorIcons.Trash, danger: true);
            }
        });
    }

    // ---- New Project tab --------------------------------------------
    private static void NewProjectBody(Paper p, Scribe.FontFile font)
    {
        using (p.Row("pl_new").Enter())
        {
            using (p.Column("pl_tplcol").Padding(26, 20).Enter())
            {
                p.Box("pl_tplhead").Height(UnitValue.Auto).MarginBottom(16)
                    .Text(Loc.Get("launcher.choose_template"), EditorTheme.FontSemiBold ?? font).FontSize(18f * TS).TextColor(EditorTheme.Ink500).Alignment(TextAlignment.MiddleLeft);

                for (int r = 0; r < 2; r++)
                    using (p.Row("pl_tplrow" + r).Height(134).MarginTop(r == 0 ? 0 : 12).Enter())
                        for (int c = 0; c < 2; c++)
                        {
                            int idx = r * 2 + c;
                            if (idx == 0) BlankCard(p, font, c);
                            else EmptySlot(p, idx, c);
                        }
            }

            using (p.Column("pl_cfg").Width(308).Padding(24)
                .BackgroundColor(Col(0, 0, 0, 0.18f)).BorderColor(EditorTheme.BorderSoft).BorderWidth(1).Enter())
            {
                p.Box("pl_cfghead").Height(UnitValue.Auto).MarginBottom(14)
                    .Text(Loc.Get("launcher.configure"), EditorTheme.FontSemiBold ?? font).FontSize(11f * TS).LetterSpacing(1f).TextColor(EditorTheme.InkDim).Alignment(TextAlignment.MiddleLeft);

                p.Box("pl_nmlbl").Height(UnitValue.Auto).MarginBottom(7)
                    .Text(Loc.Get("launcher.name"), font).FontSize(12f * TS).TextColor(EditorTheme.Ink300).Alignment(TextAlignment.MiddleLeft);
                Origami.TextField(p, "pl_nm", s_newProjectName, v => s_newProjectName = v)
                    .Height(38).Show();

                p.Box("pl_loclbl").Height(UnitValue.Auto).Margin(0, 0, 16, 7)
                    .Text(Loc.Get("launcher.path"), font).FontSize(12f * TS).TextColor(EditorTheme.Ink300).Alignment(TextAlignment.MiddleLeft);
                Origami.TextField(p, "pl_loc", s_newProjectPath, v => s_newProjectPath = v)
                    .Height(38).Mono()
                    .TrailingContent(() =>
                    {
                        using (p.Box("pl_locbtn").Width(24).Height(24).Margin(2, 6, UnitValue.StretchOne, UnitValue.StretchOne).Rounded(M.SmallRounding)
                            .Hovered.BackgroundColor(Col(255, 255, 255, 0.07f)).End()
                            .OnClick(_ => BrowseLocation())
                            .Enter())
                            p.Draw((vg, r) => DrawIcon(vg, r, EditorIcons.FolderOpen_I, 14, EditorTheme.Ink300, 1.4f));
                    })
                    .Show();

                p.Box("pl_cfgsp");

                using (p.Row("pl_cta").Height(44).Rounded(M.Rounding)
                    .BackgroundLinearGradient(0, 0, 1, 1, EditorTheme.Accent, EditorTheme.AccentBright)
                    .Glow(0, 8, 26, -4, Color.FromArgb(153, EditorTheme.Purple400))
                    .OnClick(_ => TryCreateProject())
                    .Enter())
                {
                    p.Box("pl_ctal");
                    IconBox(p, "pl_ctaico", EditorIcons.Bolt_I, 16, EditorTheme.Ink700, 1.4f, 0);
                    p.Box("pl_ctatxt").Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(8, 0, UnitValue.StretchOne, UnitValue.StretchOne)
                        .Text(Loc.Get("launcher.create_project"), EditorTheme.FontSemiBold ?? font).FontSize(14f * TS).TextColor(EditorTheme.Ink700).Alignment(TextAlignment.MiddleLeft);
                    p.Box("pl_ctar");
                }
            }
        }
    }

    // The only real template today (a blank project). Remaining grid cells are drawn as empty
    // placeholder slots to signal that more templates are coming.
    private static void BlankCard(Paper p, Scribe.FontFile font, int col)
    {
        (Color c1, Color c2) = GlyphColors(0.0, true);
        using (p.Column("pl_tpl0").Margin(col == 0 ? 0 : 6, col == 1 ? 0 : 6, 0, 0)
            .Rounded(M.ContainerRounding).Padding(17)
            .BackgroundColor(EditorTheme.Selected)
            .BorderColor(EditorTheme.Accent).BorderWidth(1.5f)
            .Enter())
        {
            using (p.Box("pl_tplico0").Width(46).Height(46).Rounded(M.Rounding).MarginBottom(11)
                .BackgroundLinearGradient(0, 0, 1, 1, c1, c2).Enter())
                p.Draw((vg, r) => DrawIcon(vg, r, EditorIcons.FileLines_I, 24, EditorTheme.Ink700, 1.3f));

            p.Box("pl_tpln0").Height(UnitValue.Auto).MarginBottom(4)
                .Text(Loc.Get("launcher.tpl_blank_name"), EditorTheme.FontSemiBold ?? font).FontSize(15f * TS).TextColor(EditorTheme.Ink500).Alignment(TextAlignment.MiddleLeft);
            p.Box("pl_tpld0").Height(UnitValue.Auto)
                .Text(Loc.Get("launcher.tpl_blank_desc"), font).FontSize(12f * TS).TextColor(EditorTheme.Ink300).Alignment(TextAlignment.MiddleLeft);
        }
    }

    // Placeholder for a future template: the card frame with no content inside.
    private static void EmptySlot(Paper p, int idx, int col)
    {
        using (p.Column("pl_tpl" + idx).Margin(col == 0 ? 0 : 6, col == 1 ? 0 : 6, 0, 0)
            .Rounded(M.ContainerRounding)
            .BackgroundColor(Col(255, 255, 255, 0.015f))
            .BorderColor(EditorTheme.BorderSoft).BorderWidth(1)
            .Enter())
        { }
    }

    // ---- helpers ----------------------------------------------------
    private static void IconBox(Paper p, string id, IOrigamiIcon icon, float size, Color color, float sw, float leftM, float rightM = 0)
    {
        using (p.Box(id).Width(size).Height(size).Margin(leftM, rightM, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
            p.Draw((vg, r) => icon.Draw(vg, r, color, sw));
    }

    private static void DrawIcon(Canvas vg, Rect box, IOrigamiIcon icon, float size, Color color, float sw)
    {
        float ox = (float)(box.Min.X + (box.Size.X - size) / 2);
        float oy = (float)(box.Min.Y + (box.Size.Y - size) / 2);
        icon.Draw(vg, new Rect(new Float2(ox, oy), new Float2(ox + size, oy + size)), color, sw);
    }


    private static double HueFor(string name)
    {
        int hash = 0;
        foreach (char ch in name) hash = hash * 31 + ch;
        return ((hash % 360) + 360) % 360;
    }

    private static (Color, Color) GlyphColors(double hue, bool mono)
    {
        if (mono) return (Col(58, 53, 80), Col(36, 31, 56));
        return (Hsl(hue, 0.70, 0.64), Hsl(hue + 28, 0.62, 0.50));
    }

    private static Color Hsl(double h, double s, double l)
    {
        h = ((h % 360) + 360) % 360 / 360.0;
        double r, g, b;
        if (s == 0) { r = g = b = l; }
        else
        {
            double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
            double p = 2 * l - q;
            r = Hue2(p, q, h + 1.0 / 3); g = Hue2(p, q, h); b = Hue2(p, q, h - 1.0 / 3);
        }
        return Col((int)Math.Round(r * 255), (int)Math.Round(g * 255), (int)Math.Round(b * 255));
    }
    private static double Hue2(double p, double q, double t)
    {
        if (t < 0) t += 1; if (t > 1) t -= 1;
        if (t < 1.0 / 6) return p + (q - p) * 6 * t;
        if (t < 1.0 / 2) return q;
        if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
        return p;
    }

    private static void OpenProjectDialog()
    {
        EditorApplication.OpenFileDialog(FileDialogMode.SelectFolder, path =>
        {
            if (path != null) TryOpenProject(path);
        });
    }

    private static void BrowseLocation()
    {
        EditorApplication.OpenFileDialog(FileDialogMode.SelectFolder, path =>
        {
            if (path != null) s_newProjectPath = path;
        }, s_newProjectPath);
    }

    /// <summary>
    /// Draws the cycling tip strip at the bottom of the screen. Called separately from
    /// <see cref="Draw"/> so it can render on top of the intro animation while the project loads.
    /// </summary>
    public static void DrawTipStrip(Paper paper, float dt, float globalAlpha = 1f)
    {
        if (globalAlpha <= 0f) return;

        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;

        float w = paper.ScreenRect.Size.X;
        float h = paper.ScreenRect.Size.Y;

        s_tipTimer += dt;
        if (s_tipTimer >= TipDuration)
            AdvanceTip();

        float fadeIn = Math.Min(s_tipTimer / TipFadeTime, 1f);
        float fadeOut = Math.Min((TipDuration - s_tipTimer) / TipFadeTime, 1f);
        float alpha = Math.Clamp(Math.Min(fadeIn, fadeOut), 0f, 1f) * Math.Clamp(globalAlpha, 0f, 1f);

        Color iconBase = EditorTheme.Purple500;
        Color textBase = EditorTheme.Ink400;
        Color labelBase = EditorTheme.Ink300;
        var iconColor = Color.FromArgb((int)(iconBase.A * alpha), iconBase.R, iconBase.G, iconBase.B);
        var textColor = Color.FromArgb((int)(textBase.A * alpha), textBase.R, textBase.G, textBase.B);
        var labelColor = Color.FromArgb((int)(labelBase.A * alpha), labelBase.R, labelBase.G, labelBase.B);

        const float StripHeight = 36f;
        float y = h - StripHeight - 16f;
        string tipText = Loc.Get(s_tipKeys[s_tipIndex]);

        using (paper.Row("pl_tip_strip")
            .PositionType(PositionType.SelfDirected)
            .Position(0, y)
            .Size(w, StripHeight)
            .JustifyContent(LayoutJustification.Center)

            .Gap(6)
            .OnClick(_ => AdvanceTip())
            .Enter())
        {
            paper.Box("pl_tip_icon")
                .Width(20)
                .Height(StripHeight)
                .Text(EditorIcons.Lightbulb, font)
                .TextColor(iconColor)
                .FontSize(EditorTheme.FontSize)
                .Alignment(TextAlignment.MiddleCenter);

            paper.Box("pl_tip_label")
                .Width(UnitValue.Auto)
                .Height(StripHeight)
                .Text(Loc.Get("launcher.tip_label"), font)
                .TextColor(labelColor)
                .FontSize(EditorTheme.FontSizeSmall)
                .Alignment(TextAlignment.MiddleLeft);

            paper.Box("pl_tip_text")
                .Width(UnitValue.Auto)
                .Height(StripHeight)
                .Text(tipText, font)
                .TextColor(textColor)
                .FontSize(EditorTheme.FontSizeSmall)
                .Alignment(TextAlignment.MiddleLeft);
        }
    }

    /// <summary> Opens a project, first asking to migrate it when it was saved with another version. </summary>
    public static void TryOpenProject(string path)
    {
        Project project;
        try
        {
            project = Project.Open(path);
        }
        catch (Exception ex)
        {
            ReportOpenError(ex);
            return;
        }

        if (project.IsFromNewerEngine)
        {
            Toasts.Warning(Loc.Get("launcher.newer_title"), Loc.Get("launcher.newer_body", new { name = project.Name, version = project.Version.ToString(), current = Project.CurrentVersion.ToString() }));
            return;
        }

        if (!project.NeedsMigration)
        {
            Activate(project);
            return;
        }

        AskToMigrate(project, backup =>
        {
            try
            {
                ProjectMigration.Migrate(project, backup);
            }
            catch (Exception ex)
            {
                ReportError("launcher.migrate_failed_title", $"Failed to migrate '{project.Name}': {ex}", ex);
                return;
            }
            s_versions.Remove(path);
            Activate(project);
        });
    }

    private static void AskToMigrate(Project project, Action<MigrationBackupMethod> migrate)
    {
        string body = Loc.Get("launcher.migrate_body", new { name = project.Name, current = Project.CurrentVersion.ToString() });
        MigrationBackupMethod backup = MigrationBackupMethod.Minimal;
        DialogModal dialog = Origami.Dialog(Loc.Get("launcher.migrate_title"), paper =>
        {
            using (paper.Column("pl_mig").Height(UnitValue.Auto).Gap(10).Enter())
            {
                PackageDialogs.Paragraph(paper, "pl_mig_body", body, EditorTheme.Ink500);
                EnumRow(paper, "pl_mig_backup", Loc.Get("launcher.migrate_backup"), backup, v => backup = v, compact: true);
                PackageDialogs.Hint(paper, "pl_mig_hint", Loc.Get(backup == MigrationBackupMethod.None ? "launcher.migrate_backup_none_hint" : "launcher.migrate_backup_minimal_hint"));
            }
        }, 460);
        dialog.Button(Loc.Get("launcher.migrate"), () => { Modal.Remove(dialog); migrate(backup); }, OrigamiVariant.Primary)
            .Button(Loc.Get("common.cancel"), () => Modal.Remove(dialog));
    }

    private static void Activate(Project project)
    {
        try
        {
            project.SetActive();
        }
        catch (Exception ex)
        {
            ReportOpenError(ex);
            return;
        }
        Close();
    }

    private static void ReportOpenError(Exception ex)
        => ReportError("launcher.open_failed_title", Loc.Get("launcher.open_failed", new { message = ex.Message }), ex);

    // The launcher has no console, so an error that is only logged would go unseen
    private static void ReportError(string titleKey, string logMessage, Exception ex)
    {
        Runtime.Debug.LogError(logMessage);
        Toasts.Error(Loc.Get(titleKey), ex.Message);
    }

    private static void TryCreateProject()
    {
        if (string.IsNullOrWhiteSpace(s_newProjectName))
        {
            Toasts.Show(Loc.Get("launcher.invalid_name"), Loc.Get("launcher.name_empty"), ToastType.Warning);
            return;
        }

        // The name becomes a folder, and Path.Combine hands back somewhere else entirely for one that is
        // rooted or carries a separator, so the project would be created outside the chosen directory.
        string name = EditorUtils.SafeFileName(s_newProjectName, "New Project");

        string targetPath = Path.Combine(s_newProjectPath, name);
        try
        {
            if (Directory.Exists(targetPath) && Directory.GetFileSystemEntries(targetPath).Length > 0)
            {
                Toasts.Show(Loc.Get("launcher.folder_exists"), Loc.Get("launcher.folder_exists_msg", new { name }), ToastType.Error);
                return;
            }

            var project = Project.Create(s_newProjectPath, name);
            project.SetActive();
            Close();
            ClosedOnNewProject = true;
        }
        catch (Exception ex)
        {
            ReportError("launcher.create_failed", $"Failed to create project '{name}': {ex}", ex);
        }
    }

    private static string FormatTimeAgo(DateTime utcTime)
    {
        TimeSpan span = DateTime.UtcNow - utcTime;
        if (span.TotalMinutes < 1) return Loc.Get("launcher.just_now");
        if (span.TotalHours < 1) return Loc.Get("launcher.minutes_ago", new { count = (int)span.TotalMinutes });
        if (span.TotalDays < 1) return Loc.Get("launcher.hours_ago", new { count = (int)span.TotalHours });
        if (span.TotalDays < 30) return Loc.Get("launcher.days_ago", new { count = (int)span.TotalDays });
        if (span.TotalDays < 365) return Loc.Get("launcher.months_ago", new { count = (int)(span.TotalDays / 30) });
        return Loc.Get("launcher.years_ago", new { count = (int)(span.TotalDays / 365) });
    }
}
