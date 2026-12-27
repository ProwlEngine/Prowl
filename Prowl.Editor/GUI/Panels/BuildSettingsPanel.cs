// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;

using Prowl.Editor.Build;
using Prowl.Editor.Core;
using Prowl.Editor.GUI.Popups;
using Prowl.Editor.GUI.SceneView;
using Prowl.Editor.Projects.Settings;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Rosetta;
using Prowl.Runtime;
using Prowl.Scribe;

using TextAlignment = Prowl.PaperUI.TextAlignment;


namespace Prowl.Editor.GUI.Panels;

public class BuildSettingsPanel : DockPanel
{

    public static BuildSettingsPanel Instance { get; set; }

    public class BuildStatusReport
    {
        public enum BuildStatusReportType
        {
            Info,
            Progress,
        }

        public LogSeverity Severity;
        public BuildStatusReportType Type;
        public string Message;
        public float Progress; // Only used for Progress type
    }

    public struct BuildPipelineInfo
    {
        public string Name;
        public string Icon;
        public Type BuildPipelineType;
    }

    public static string BuildState { get; set; } = "";

    public static float BuildProgress { get; set; }

    public static bool IsBuildRunning => s_activeProgress != null && !s_activeProgress.IsComplete;

    public override string Title => Loc.Get("panel.build");

    public override string Icon => EditorIcons.Hammer;

    private BuildSettings _buildSettings;

    private static BuildProgress s_activeProgress;

    private int _selectedIndex;

    private List<BuildPipelineInfo> _buildPlatforms;

    private const float HeaderH = 44f;
    private const float FooterH = 56f;
    private const float PlatformW = 400f;

    public override void OnGUI(Paper paper, float width, float height)
    {
        FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;

        _buildSettings ??= EditorRegistries.GetSettings<BuildSettings>();
        if (_buildPlatforms == null)
        {
            _buildPlatforms = GetBuildPlatforms();

            int stored = _buildPlatforms.FindIndex(p => p.BuildPipelineType.FullName == _buildSettings.SelectedPipeline);
            _selectedIndex = Math.Max(0, stored);

            // A stored pipeline that no longer resolves would otherwise leave the window showing one
            // platform while the build starts another, or fails saying it cannot find it.
            if (stored < 0 && !string.IsNullOrEmpty(_buildSettings.SelectedPipeline) && _buildPlatforms.Count > 0)
            {
                Runtime.Debug.LogWarning(
                    $"[Build] Build pipeline '{_buildSettings.SelectedPipeline}' is gone, selecting {_buildPlatforms[0].Name}.");
                SelectPlatform(0);
            }
        }
        int selected = _buildPlatforms.FindIndex(p => p.BuildPipelineType.FullName == _buildSettings.SelectedPipeline);
        if (selected >= 0) _selectedIndex = selected;
        Instance ??= this;

        // Dropped once finished so nothing holds on to the last build's log for the rest of the
        // session. Progress itself is the modal's business now, not this window's.
        if (s_activeProgress is { IsComplete: true })
            s_activeProgress = null;

        float bodyH = height - FooterH;
        float scenesW = Math.Max(width - PlatformW - 1, 200);

        using (paper.Column("bp_root").Size(width, height).Clip().Enter())
        {
            using (paper.Row("bp_body").Width(width).Height(bodyH).Clip().Enter())
            {
                DrawScenesColumn(paper, font, scenesW, bodyH);
                paper.Box("bp_vdiv").Width(1).BackgroundColor(EditorTheme.BorderSoft).IsNotInteractable();
                DrawPlatformColumn(paper, font, PlatformW, bodyH);
            }

            DrawFooter(paper, font, width);
        }
    }

    // ---------------------------------------------------------------------
    //  LEFT COLUMN Scenes in Build
    // ---------------------------------------------------------------------

    private void DrawScenesColumn(Paper paper, FontFile font, float colW, float bodyH)
    {
        using (paper.Column("bp_scenes").Width(colW).Height(bodyH).Enter())
        {
            HeaderStrip(paper, "bp_scenes_h", Loc.Get("build.scenes_header"), font, () =>
                EditorGUI.Chip(paper, "bp_scenes_add", $"{EditorIcons.Plus}  {Loc.Get("build.add_open")}", AddOpenScene));

            Origami.ScrollView(paper, "bp_scenes_list", colW, bodyH - HeaderH - 1)
                .Padding(8)
                .Body(() =>
                {
                    List<SceneBuildEntry> scenes = _buildSettings.Scenes;
                    if (scenes.Count == 0)
                    {
                        EditorGUI.EmptyState(paper, "bp_scenes_empty", Loc.Get("build.no_scenes"), font);
                        return;
                    }

                    // Container element that holds the drag state + per-row layout positions.
                    ElementHandle listEl = paper.CurrentParent;

                    int buildIndex = 0;
                    for (int i = 0; i < scenes.Count; i++)
                        DrawSceneRow(paper, font, scenes, i, scenes[i].Enabled ? buildIndex++ : -1, listEl);
                });
        }
    }

    private void DrawSceneRow(Paper paper, FontFile font, List<SceneBuildEntry> scenes, int i, int buildIndex, ElementHandle listEl)
    {
        int idx = i;
        SceneBuildEntry scene = scenes[i];
        bool on = scene.Enabled;
        FontFile mono = EditorTheme.FontMono ?? font;

        // The scene GUID is a stable per-row key so Paper element identity survives reorders.
        string sk = scene.SceneGuid.ToString();
        bool beingDragged = paper.GetElementStorage<string>(listEl, "dragSk", null!) == sk;

        string displayName = !string.IsNullOrEmpty(scene.Path)
            ? System.IO.Path.GetFileNameWithoutExtension(scene.Path)
            : sk[..8];

        const float RowH = 28f;

        ElementBuilder rowB = paper.Row($"bp_sc_{sk}").Height(RowH).Rounded(Origami.Current.Metrics.Rounding).MarginBottom(3)
            .Padding(8, 4, 0, 0).Gap(8)
            .BackgroundColor(beingDragged || on ? EditorTheme.Selected : Color.Transparent)
            .Hovered.BackgroundColor(on ? EditorTheme.Selected : EditorTheme.Hover).End();

        // Record this row's centre-Y each frame so the drag can pick the nearest drop target.
        rowB.OnPostLayout(idx, (rowIndex, _, r) =>
        {
            List<float> cys = paper.GetElementStorage<List<float>>(listEl, "rowCys", null!);
            if (cys == null) { cys = []; paper.SetElementStorage(listEl, "rowCys", cys); }
            while (cys.Count <= rowIndex) cys.Add(0f);
            cys[rowIndex] = (float)(r.Min.Y + r.Size.Y * 0.5f);
        });

        using (rowB.Enter())
        {
            ElementBuilder grip = paper.Box($"bp_sc_{sk}_grip").Width(12).Text(EditorIcons.Grip, font).TextColor(beingDragged ? EditorTheme.Ink500 : EditorTheme.Ink300)
                .Hovered.TextColor(EditorTheme.Ink500).End()
                .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter);

            grip.OnDragStart(sk, (k, _) =>
                {
                    Record("Reorder Build Scenes");
                    paper.SetElementStorage(listEl, "dragSk", k);
                })
                .OnDragging(sk, (k, _) =>
                {
                    int cur = scenes.FindIndex(s => s.SceneGuid.ToString() == k);
                    List<float> cys = paper.GetElementStorage<List<float>>(listEl, "rowCys", null!);
                    if (cur < 0 || cys == null) return;

                    float py = (float)paper.PointerPos.Y;
                    int target = cur; float best = float.MaxValue;
                    for (int t = 0; t < cys.Count && t < scenes.Count; t++)
                    {
                        float d = MathF.Abs(cys[t] - py);
                        if (d < best) { best = d; target = t; }
                    }
                    Record("Reorder Build Scenes");
                    MoveScene(scenes, cur, target);
                })
                .OnDragEnd(_ =>
                {
                    paper.SetElementStorage(listEl, "dragSk", (string?)null);
                    EditorRegistries.SaveSettings();
                });

            paper.Box($"bp_sc_{sk}_idx").Width(20).IsNotInteractable()
                .Text(buildIndex >= 0 ? buildIndex.ToString(CultureInfo.CurrentCulture) : "-", mono)
                .TextColor(on ? EditorTheme.Ink400 : EditorTheme.Ink300)
                .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter);

            using (paper.Row($"bp_sc_{sk}_sww").Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(4, UnitValue.StretchOne).Enter())
                Origami.Switch(paper, $"bp_sc_{sk}_sw", scene.Enabled, v =>
                {
                    Record("Toggle Build Scene");
                    scene.Enabled = v;
                    EditorRegistries.SaveSettings();
                }).NoLabel().Show();

            paper.Box($"bp_sc_{sk}_nm").IsNotInteractable()
                .Text(displayName, font).TextColor(on ? EditorTheme.Ink500 : EditorTheme.Ink300)
                .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft).TextTruncate();

            paper.Box($"bp_sc_{sk}_rm").Width(RowH).Rounded(Origami.Current.Metrics.Rounding)
                .Hovered.BackgroundColor(EditorTheme.Hover).End()
                .Text(EditorIcons.Xmark, font).TextColor(EditorTheme.Ink300)
                .Hovered.TextColor(EditorTheme.Red400).End()
                .FontSize(9f).Alignment(TextAlignment.MiddleCenter)
                .OnClick(idx, (ci, _) =>
                {
                    Record("Remove Build Scene");
                    scenes.RemoveAt(ci);
                    EditorRegistries.SaveSettings();
                });
        }
    }

    // Reorder in-memory only; the drag-end handler persists once so a drag doesn't thrash the disk.
    private static void MoveScene(List<SceneBuildEntry> scenes, int from, int to)
    {
        if (from == to || from < 0 || from >= scenes.Count || to < 0 || to >= scenes.Count) return;
        SceneBuildEntry v = scenes[from];
        scenes.RemoveAt(from);
        scenes.Insert(to, v);
    }

    // Adds every listed scene not in the build yet, in order, as Add Open Scenes does.
    private void AddOpenScene()
    {
        if (!EditorSceneManager.OpenScenes.Any(o => o.Scene.IsValid()))
        {
            Toasts.Warning(Loc.Get("build.toast_not_saved"), Loc.Get("build.toast_not_saved_msg"));
            return;
        }

        if (EditorSceneManager.OpenScenes.All(o => o.Scene.IsNotValid() || _buildSettings.Scenes.Any(s => s.SceneGuid == o.Scene.AssetID)))
        {
            Toasts.Warning(Loc.Get("build.toast_already"), Loc.Get("build.toast_already_msg"));
            return;
        }

        Record("Add Build Scene");
        BuildSettings.AddOpenScenes(_buildSettings.Scenes);
        EditorRegistries.SaveSettings();
    }

    private void TryStartBuild(bool andRun)
    {
        if (IsBuildRunning)
        {
            Toasts.Warning(Loc.Get("build.toast_build_running"), Loc.Get("build.toast_build_running_msg"));
            return;
        }

        if (!_buildSettings.Scenes.Any(s => s.Enabled))
        {
            Toasts.Warning(Loc.Get("build.toast_no_scenes"), Loc.Get("build.toast_no_scenes_msg"));
            return;
        }

        if (string.IsNullOrWhiteSpace(_buildSettings.OutputDirectory))
        {
            Toasts.Warning(Loc.Get("build.toast_no_output"), Loc.Get("build.toast_no_output_msg"));
            return;
        }

        s_activeProgress = ProjectBuilder.StartBuildAsync(andRun, _buildSettings.OutputDirectory, null, null);

        // Every other reason to return null is logged where it happens, so this only has to stop the
        // click looking like it did nothing.
        if (s_activeProgress == null)
        {
            Toasts.Warning(Loc.Get("build.toast_start_failed"), Loc.Get("build.toast_start_failed_msg"));
            return;
        }

        // Locks the editor for the duration. A build reads the asset database from another thread, so
        // importing or deleting something underneath it is a corrupted output at best.
        BuildProgressModal.Show(s_activeProgress);
    }

    // ---------------------------------------------------------------------
    //  RIGHT COLUMN Platform + build configuration
    // ---------------------------------------------------------------------

    private void DrawPlatformColumn(Paper paper, FontFile font, float colW, float bodyH)
    {
        using (paper.Column("bp_plat").Width(colW).Height(bodyH).Enter())
        {
            HeaderStrip(paper, "bp_plat_h", Loc.Get("build.platform"), font, null);

            Origami.ScrollView(paper, "bp_plat_scroll", colW, bodyH - HeaderH - 1).Body(() =>
            {
                DrawPlatformGrid(paper, font);

                // Per-platform profile fields (preserved from original behaviour).
                if (_selectedIndex >= 0 && _selectedIndex < _buildPlatforms.Count)
                {
                    PlatformBuildProfile profile = _buildSettings.GetOrCreateProfile(_buildPlatforms[_selectedIndex].BuildPipelineType);
                    if (profile != null)
                    {
                        EditorGUI.SectionHeader(paper, "bp_prof_h", _buildPlatforms[_selectedIndex].Name, first: true);
                        BuildProfileDrawers.Draw(paper, profile);
                    }
                }

                EditorGUI.SectionHeader(paper, "bp_cfg_h", Loc.Get("build.configuration"));

                EditorGUI.SettingsRow(paper, "bp_cfg_config", Loc.Get("build.configuration"), () =>
                    EditorGUI.EnumDropdown(paper, "bp_cfg_config_v", _buildSettings.Config,
                        v => { Record("Change Build Configuration"); _buildSettings.Config = v; EditorRegistries.SaveSettings(); }).Show(), separator: false);

                EditorGUI.SettingsRow(paper, "bp_cfg_out", Loc.Get("build.output_dir"), () =>
                    Origami.TextField(paper, "bp_cfg_out_v", _buildSettings.OutputDirectory,
                        v => { Record("Change Build Output Directory"); _buildSettings.OutputDirectory = v; EditorRegistries.SaveSettings(); }).CommitOnEnter().Show(), separator: false);

                EditorGUI.SettingsRow(paper, "bp_cfg_outname", Loc.Get("build.output_name"), () =>
                    Origami.TextField(paper, "bp_cfg_outname_v", _buildSettings.OutputName,
                        v => { Record("Change Build Output Name"); _buildSettings.OutputName = v; EditorRegistries.SaveSettings(); })
                        .Placeholder(BuildSettings.DefaultOutputName)
                        .CommitOnEnter()
                        .Show(),
                    separator: false,
                    tooltip: "Name of the built executable. Supports $(CompanyName), $(ProductName), $(Version), $(ProjectName), and $(Configuration).");

                EditorGUI.SettingsRow(paper, "bp_cfg_pkg", Loc.Get("build.asset_packaging"), () =>
                    EditorGUI.EnumDropdown(paper, "bp_cfg_pkg_v", _buildSettings.PackagingMode,
                        v => { Record("Change Asset Packaging"); _buildSettings.PackagingMode = v; EditorRegistries.SaveSettings(); }).Show(), separator: false);

                EditorGUI.SettingsRow(paper, "bp_cfg_asset", Loc.Get("build.asset_export"), () =>
                    EditorGUI.EnumDropdown(paper, "bp_cfg_asset_v", _buildSettings.AssetMode,
                        v => { Record("Change Asset Export"); _buildSettings.AssetMode = v; EditorRegistries.SaveSettings(); }).Show(), separator: false);

                if (_buildSettings.PackagingMode == AssetPackagingMode.ProwlPak)
                    EditorGUI.SettingsRow(paper, "bp_cfg_pak", Loc.Get("build.max_pak_size"), () =>
                        Origami.IntSlider(paper, "bp_cfg_pak_v", _buildSettings.MaxPakSizeMB,
                            v => { Record("Change Max Pak Size"); _buildSettings.MaxPakSizeMB = v; EditorRegistries.SaveSettings(); },
                            256, 4096).Show(), separator: false);

                paper.Box("bp_plat_pad").Height(12);
            });
        }
    }

    private const float CardGap = 6f;

    private void Record(string name) => Undo.RecordObject(_buildSettings, UndoOwner.OfSettings(typeof(BuildSettings)), name);

    private void SelectPlatform(int index)
    {
        _selectedIndex = index;
        _buildSettings.SelectedPipeline = _buildPlatforms[index].BuildPipelineType.FullName ?? "";
        EditorRegistries.SaveSettings();
    }

    private void DrawPlatformGrid(Paper paper, FontFile font)
    {
        var slots = new List<(string? name, string? icon, int realIndex)>();
        for (int i = 0; i < _buildPlatforms.Count; i++)
            slots.Add((_buildPlatforms[i].Name, _buildPlatforms[i].Icon, i));
        slots.Add(("Android", EditorIcons.Mobile, -1));
        while (slots.Count < 4 || slots.Count % 2 != 0)
            slots.Add((null, null, -1));

        using (paper.Column("bp_grid").Height(UnitValue.Auto)
            .Padding(10).Gap(CardGap).Enter())
        {
            for (int r = 0; r < slots.Count; r += 2)
                using (paper.Row($"bp_grow_{r}").Height(UnitValue.Auto).Gap(CardGap).Enter())
                {
                    DrawPlatformCard(paper, font, r, slots[r]);
                    DrawPlatformCard(paper, font, r + 1, slots[r + 1]);
                }
        }
    }

    private void DrawPlatformCard(Paper paper, FontFile font, int cell, (string? name, string? icon, int realIndex) slot)
    {
        bool empty = slot.name == null;
        bool selectable = slot.realIndex >= 0;
        bool sel = selectable && _selectedIndex == slot.realIndex;

        ElementBuilder card = paper.Column($"bp_card_{cell}").MinHeight(78)
            .Rounded(Origami.Current.Metrics.ContainerRounding).Padding(6, 11).Gap(6)
            .BackgroundColor(sel ? EditorTheme.Selected : EditorTheme.Glass)
            .BorderColor(sel ? EditorTheme.Accent : EditorTheme.BorderSoft).BorderWidth(1);

        if (selectable)
            card.Hovered.BorderColor(sel ? EditorTheme.Accent : EditorTheme.BorderStrong).End()
                .OnClick(slot.realIndex, (id, _) =>
                {
                    Record("Select Build Platform");
                    SelectPlatform(id);
                });
        else
            card.IsNotInteractable();

        using (card.Enter())
        {
            if (empty) return;

            // Selectable = normal ink; Android placeholder = dimmed (coming soon).
            Color fg = selectable ? (sel ? EditorTheme.Ink500 : EditorTheme.Ink400) : EditorTheme.Ink200;

            using (paper.Column($"bp_card_{cell}_c").Height(UnitValue.Auto)
                .Margin(0, UnitValue.StretchOne).Gap(6).Enter())
            {
                paper.Box($"bp_card_{cell}_ic").Height(20).IsNotInteractable()
                    .Text(slot.icon, font).TextColor(fg)
                    .FontSize(EditorTheme.FontSizeLarge).Alignment(TextAlignment.MiddleCenter);

                paper.Box($"bp_card_{cell}_l").Height(15).IsNotInteractable()
                    .Text(slot.name, font).TextColor(fg)
                    .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter).TextTruncate();
            }
        }
    }

    // ---------------------------------------------------------------------
    //  FOOTER summary + build actions
    // ---------------------------------------------------------------------

    /// <summary>
    /// Summary and the two build actions. Progress and cancelling live in
    /// <see cref="BuildProgressModal"/>, which covers the whole editor while a build runs, so this
    /// footer has nothing to say about one in flight.
    /// </summary>
    private void DrawFooter(Paper paper, FontFile font, float width)
    {
        paper.Box("bp_ftr_top").Width(width).Height(1).BackgroundColor(EditorTheme.BorderSoft).IsNotInteractable();

        FontFile mono = EditorTheme.FontMono ?? font;

        int enabled = _buildSettings.Scenes.Count(s => s.Enabled);
        string platName = _selectedIndex >= 0 && _selectedIndex < _buildPlatforms.Count
            ? _buildPlatforms[_selectedIndex].Name : "-";
        string leftText = Loc.Get("build.scene_count", new { count = enabled })
            + $"  ·  {platName}  ·  {_buildSettings.Config}";

        using (paper.Row("bp_footer").Width(width).Height(FooterH - 1).Padding(16, 0).Enter())
        {
            paper.Box("bp_ftr_ic").Width(20).Margin(0, UnitValue.StretchOne).IsNotInteractable()
                .Text(EditorIcons.Hammer, font).TextColor(EditorTheme.Ink400)
                .FontSize(EditorTheme.FontSize).Alignment(TextAlignment.MiddleCenter);

            paper.Box("bp_ftr_sum").Width(UnitValue.Auto)
                .Margin(10, 0, UnitValue.StretchOne, UnitValue.StretchOne).IsNotInteractable()
                .Text(leftText, mono).TextColor(EditorTheme.Ink400)
                .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft).TextTruncate();

            paper.Box("bp_ftr_spacer").Height(1).Margin(0, UnitValue.StretchOne)
                .Width(UnitValue.Stretch()).IsNotInteractable();

            EditorGUI.Chip(paper, "bp_ftr_build", $"{EditorIcons.Hammer}  {Loc.Get("build.build")}", () => TryStartBuild(false));

            paper.Box("bp_ftr_bgap").Width(8).Height(1).Margin(0, UnitValue.StretchOne).IsNotInteractable();

            EditorGUI.CtaButton(paper, "bp_ftr_buildrun", $"{EditorIcons.Play}  {Loc.Get("build.build_run")}", EditorTheme.Accent, () => TryStartBuild(true));
        }
    }

    // ---------------------------------------------------------------------
    //  Shared chrome helpers
    // ---------------------------------------------------------------------

    private static void HeaderStrip(Paper paper, string id, string title, FontFile font, Action drawAction)
    {
        FontFile semi = EditorTheme.FontSemiBold ?? font;

        using (paper.Row(id).Height(HeaderH).Padding(14, 0).Gap(8).Enter())
        {
            paper.Box($"{id}_t").Margin(0, UnitValue.StretchOne).IsNotInteractable()
                .Text(title.ToUpperInvariant(), semi).TextColor(EditorTheme.AccentText)
                .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft);

            drawAction?.Invoke();
        }
        EditorGUI.Divider(paper, $"{id}_d");
    }

    /// <summary>A card per pipeline, from the same discovery the build itself uses.</summary>
    private static List<BuildPipelineInfo> GetBuildPlatforms()
        => [.. ProjectBuilder.DiscoverPipelines()
            .Select(p => new BuildPipelineInfo
            {
                BuildPipelineType = p.GetType(),
                Name = p.DisplayName,
                Icon = p.Icon,
            })];
}
