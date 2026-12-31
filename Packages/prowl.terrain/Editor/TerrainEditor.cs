// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Prowl.Editor.Core;
using Prowl.Editor.GUI;
using Prowl.Editor.GUI.SceneView;
using Prowl.Editor.GUI.SceneView.Editors;
using Prowl.Editor.Prefabs;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Runtime.Terrain;
using Prowl.Vector;

using PropertyGridUtils = Prowl.Editor.GUI.PropertyGridUtils;
using SColor = System.Drawing.Color;
using TerrainBrush = Prowl.Graphite.Rendering.TerrainBrush;
using TerrainEdited = Prowl.Graphite.Rendering.TerrainEdited;
using TerrainLayers = Prowl.Graphite.Rendering.TerrainLayers;
namespace Prowl.Editor.Inspector;

/// <summary>The modes of the terrain inspector.</summary>
public enum TerrainTab { Height, Paint, Holes, Details, Trees, Settings, Stamps }
public enum HeightTool { Raise, Lower, Flatten, Smooth }

/// <summary>The terrain brush values kept between editor sessions.</summary>
public sealed class TerrainBrushSettings
{
    public TerrainTab ActiveTab { get; set; } = TerrainTab.Height;
    public HeightTool ActiveHeightTool { get; set; } = HeightTool.Raise;
    public float BrushSize { get; set; } = 5f;
    public float BrushStrength { get; set; } = 0.5f;
    public float FlattenHeight { get; set; } = 0.5f;
    public float TreeBrushSize { get; set; } = 10f;
    public int TreesPerStroke { get; set; } = 3;
}

[CustomEditor(typeof(TerrainComponent))]
public class TerrainEditor : CustomEditor
{
    private static TerrainBrushSettings Brush => SceneToolManager.Settings<TerrainBrushSettings>();

    // Brush state persists across selection changes and editor sessions
    public static TerrainTab ActiveTab { get => Brush.ActiveTab; set => Brush.ActiveTab = value; }
    public static HeightTool ActiveHeightTool { get => Brush.ActiveHeightTool; set => Brush.ActiveHeightTool = value; }
    public static float BrushSize { get => Brush.BrushSize; set => Brush.BrushSize = value; }
    public static float BrushStrength { get => Brush.BrushStrength; set => Brush.BrushStrength = value; }
    public static float FlattenHeight { get => Brush.FlattenHeight; set => Brush.FlattenHeight = value; }
    public static float TreeBrushSize { get => Brush.TreeBrushSize; set => Brush.TreeBrushSize = value; }
    public static int TreesPerStroke { get => Brush.TreesPerStroke; set => Brush.TreesPerStroke = value; }

    public static int PaintLayer { get; set; }
    public static int ActiveDetailIndex { get; set; }
    public static int ActiveTreePrototype { get; set; }

    /// <summary>The identifier of the stamp picked in the Stamps tab, apart from the scene selection.</summary>
    public static Guid SelectedStamp { get; set; }

    // The stamp row last under the cursor, its owning terrain, and the frame it was drawn in
    private static (Guid Terrain, Guid Stamp, long Frame) s_hovered;

    /// <summary>
    /// The identifier of the stamp under the cursor in the Stamps tab, empty for none. Holds for the frame after the tab is
    /// drawn, as the scene view can draw before the Inspector does, and no longer, as a closed Inspector never clears it.
    /// </summary>
    internal static Guid HoveredStamp => Time.FrameCount <= s_hovered.Frame + 1 ? s_hovered.Stamp : Guid.Empty;

    // The rail's order. The enum's own is what the saved brush settings hold.
    private static readonly TerrainTab[] s_railTabs =
        [TerrainTab.Height, TerrainTab.Stamps, TerrainTab.Paint, TerrainTab.Holes, TerrainTab.Details, TerrainTab.Trees, TerrainTab.Settings];

    // The heightmap sizes offered, each a power of two plus one.
    private static readonly int[] s_heightmapResolutions = [33, 65, 129, 257, 513, 1025, 2049, 4097];

    // Instance state
    private TerrainComponent? _terrain;
    private readonly List<TerrainStampBase> _stamps = [];
    private sealed class PendingBuild(TerrainComponent terrain, TerrainData data, string name, TerrainBuild after)
    {
        public readonly TerrainComponent Terrain = terrain;
        public readonly TerrainData Data = data;
        public readonly string Name = name;
        public TerrainBuild After = after;
        public long StepId;
    }

    private static PendingBuild? s_pendingBuild;

    // A database TerrainData goes in the dirty asset set, embedded data marks the terrain's scene.
    private static void MarkDataDirty(TerrainComponent? terrain)
    {
        if (terrain.IsNotValid()) return;
        if (terrain.Data.IsValid() && terrain.Data.IsFromDatabase) EditorUtility.SetDirty(terrain.Data);
        else EditorUtility.SetDirty(terrain);
    }

    // Makes a change that builds the terrain's package again, as an undo step. A prompt can outlive what it asks about.
    private static void EditBuild(TerrainComponent terrain, TerrainData data, string name, Action change)
    {
        if (terrain.IsNotValid() || data.IsNotValid()) return;
        TerrainStampCommands.EditBuild(terrain, data, name, change);
        MarkDataDirty(terrain);
    }

    // Captures the package once when a scrub or typed edit starts and updates its redo snapshot in place until committed.
    internal static void StepBuild(TerrainComponent terrain, TerrainData data, string name, Action change)
    {
        if (terrain.IsNotValid() || data.IsNotValid()) return;
        if (s_pendingBuild is { } held && (!ReferenceEquals(held.Data, data) || !ReferenceEquals(held.Terrain, terrain) || held.Name != name))
            CommitBuild();
        if (s_pendingBuild is { } active)
        {
            change();
            active.After = data.CaptureBuild();
        }
        else
        {
            TerrainBuild before = data.CaptureBuild();
            change();
            PendingBuild pending = new(terrain, data, name, data.CaptureBuild());
            TerrainDataUndo.RegisterWithScene(name, terrain, data, d => d.RestoreBuild(before), d => d.RestoreBuild(pending.After));
            Undo.FlushUndoRecordObjects();
            IReadOnlyList<UndoStepInfo> steps = Undo.UndoSteps;
            if (steps.Count > 0)
            {
                pending.StepId = steps[^1].Id;
                s_pendingBuild = pending;
                Undo.HistoryChanged += OnUndoHistoryChanged;
            }
        }
        MarkDataDirty(terrain);
    }

    internal static void CommitBuild()
    {
        if (s_pendingBuild == null) return;
        s_pendingBuild = null;
        Undo.HistoryChanged -= OnUndoHistoryChanged;
    }

    private static void OnUndoHistoryChanged()
    {
        if (s_pendingBuild is not { } pending)
        {
            Undo.HistoryChanged -= OnUndoHistoryChanged;
            return;
        }
        IReadOnlyList<UndoStepInfo> steps = Undo.UndoSteps;
        if (steps.Count == 0 || steps[^1].Id != pending.StepId)
            CommitBuild();
    }

    public override void OnGUI(Paper paper, string id, object target)
    {
        ActiveInstance = this;

        _terrain = (TerrainComponent)target;
        TerrainComponent terrain = _terrain;
        TerrainData? terrainData = terrain.Data;
        if (s_pendingBuild is { } held && (!ReferenceEquals(held.Terrain, terrain) || !ReferenceEquals(held.Data, terrainData)))
            CommitBuild();
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;

        // Terrain Data asset ref (outside tabs - required before any tab content)
        PropertyGridUtils.DrawField(paper, $"{id}_data", "Terrain Data", typeof(TerrainData), terrain.Data,
            v => { Undo.RecordObject(terrain, "Terrain Data"); terrain.Data = v as TerrainData; }, 0);

        if (terrainData.IsNotValid())
        {
            DrawEmptyState(paper, $"{id}_empty", font, EditorIcons.Mountain_I, "Assign a TerrainData asset to begin editing.");
            return;
        }

        // Dirty banner with an inline save-to-asset action.
        if (terrainData.IsFromDatabase && EditorUtility.IsDirty(terrainData))
            DrawDirtyBanner(paper, $"{id}_dirty", font, terrainData);

        // Main card: a bordered, clipped panel laid out as [ rail | content ].
        using (Card(paper.Row($"{id}_main")).Enter())
        {
            // Left rail: vertical mode selector on a darker fill + a 1px right divider.
            using (paper.Row($"{id}_railwrap").Width(UnitValue.Auto).Height(UnitValue.StretchOne).Enter())
            {
                using (paper.Column($"{id}_rail").Width(UnitValue.Auto).Height(UnitValue.StretchOne)
                    .Padding(6).BackgroundColor(RailColor).Enter())
                {
                    IconToolbarBuilder rail = Origami.IconToolbar(paper, $"{id}_modes", Array.IndexOf(s_railTabs, ActiveTab), v => ActiveTab = s_railTabs[v])
                        .Vertical().Container(false).ButtonSize(34);
                    foreach (TerrainTab tab in s_railTabs)
                    {
                        (IOrigamiIcon icon, string name) = ModeInfo(tab);
                        rail.Item(icon, name);
                    }
                    rail.Show();
                }
                paper.Box($"{id}_raildiv").Width(1).Height(UnitValue.StretchOne)
                    .BackgroundColor(EditorTheme.BorderSoft).IsNotInteractable();
            }

            // Content: mode title strip + the active mode's controls.
            using (paper.Column($"{id}_content").Width(UnitValue.StretchOne).Height(UnitValue.Auto)
                .Padding(0, 8).Enter())
            {
                DrawModeTitle(paper, $"{id}_mt", font);
                terrain.GetStamps(_stamps);
                DrawCoveredBanner(paper, $"{id}_covered", font);

                switch (ActiveTab)
                {
                    case TerrainTab.Height:   DrawSculpt(paper, $"{id}_ht", font); break;
                    case TerrainTab.Stamps:   DrawStamps(paper, $"{id}_sp", font, terrain); break;
                    case TerrainTab.Paint:    DrawPaint(paper, $"{id}_pt", font, terrain, terrainData); break;
                    case TerrainTab.Holes:    DrawHoles(paper, $"{id}_ho", font, terrainData); break;
                    case TerrainTab.Details:  DrawDetails(paper, $"{id}_dt", font, terrain, terrainData); break;
                    case TerrainTab.Trees:    DrawTrees(paper, $"{id}_tt", font, terrain, terrainData); break;
                    case TerrainTab.Settings: DrawSettings(paper, $"{id}_st", font, terrain, terrainData); break;
                }
            }
        }
    }

    #region Overhaul UI (new)

    /// <summary>The rail/title icon + display name for each mode (matches the design's TR_MODES).</summary>
    private static (IOrigamiIcon icon, string name) ModeInfo(TerrainTab tab) => tab switch
    {
        TerrainTab.Height   => (EditorIcons.Mountain_I, "Sculpt"),
        TerrainTab.Stamps   => (EditorIcons.Stamp_I, "Stamps"),
        TerrainTab.Paint    => (EditorIcons.Pencil_I, "Paint"),
        TerrainTab.Holes    => (EditorIcons.Xmark_I, "Holes"),
        TerrainTab.Details  => (EditorIcons.Seedling_I, "Details"),
        TerrainTab.Trees    => (EditorIcons.Leaf_I, "Trees"),
        TerrainTab.Settings => (EditorIcons.Gear_I, "Settings"),
        _ => (EditorIcons.Mountain_I, "Sculpt"),
    };

    /// <summary>The darker fill of the mode rail and of card headers.</summary>
    internal static SColor RailColor => SColor.FromArgb(51, 0, 0, 0);

    /// <summary>Styles a row or column as the bordered card an inspector's controls sit in.</summary>
    internal static ElementBuilder Card(ElementBuilder box) => box.Width(UnitValue.StretchOne).Height(UnitValue.Auto)
        .Margin(8, 8, 6, 0).Rounded(Origami.Current.Metrics.ContainerRounding).Clip()
        .BackgroundColor(SColor.FromArgb(36, 0, 0, 0))
        .BorderColor(EditorTheme.BorderSoft).BorderWidth(1);

    /// <summary>Empty-state card shown where there is nothing to edit yet (design .tr-empty).</summary>
    private static void DrawEmptyState(Paper paper, string id, Prowl.Scribe.FontFile font, IOrigamiIcon icon, string text)
    {
        using (paper.Column(id).Width(UnitValue.StretchOne).Height(UnitValue.Auto)
            .Margin(8).Padding(20, 20, 26, 24).Rounded(Origami.Current.Metrics.ContainerRounding)
            .BorderColor(EditorTheme.BorderStrong).BorderWidth(1).Enter())
        {
            paper.Box($"{id}_ic").Width(58).Height(58).Rounded(Origami.Current.Metrics.Rounding)
                .Margin(UnitValue.Stretch(), UnitValue.Stretch(), 0, 12)
                .BackgroundColor(EditorTheme.Selected).IsNotInteractable()
                .Icon(paper, icon, EditorTheme.AccentText, size: 30f);
            paper.Box($"{id}_t").Width(UnitValue.StretchOne).Height(UnitValue.Auto).MinHeight(20).IsNotInteractable()
                .Text(text, font)
                .TextColor(EditorTheme.Ink400).FontSize(EditorTheme.FontSizeSmall).Wrap(Scribe.TextWrapMode.Wrap)
                .Alignment(TextAlignment.MiddleCenter);
        }
    }

    /// <summary>Amber "Unsaved edits" banner with an inline save-to-asset button (design .tr-dirty).</summary>
    private static void DrawDirtyBanner(Paper paper, string id, Prowl.Scribe.FontFile font, TerrainData data) =>
        DrawBanner(paper, id, font, EditorTheme.Amber400, "Unsaved edits", () =>
            Origami.Button(paper, $"{id}_save", $"{EditorIcons.CloudArrowUp}  Save to TerrainData",
                () => { SaveToAsset(data); }).Primary().Small().Show());

    /// <summary>A tinted notice with a glowing dot, and an action at its end where one is given.</summary>
    internal static void DrawBanner(Paper paper, string id, Prowl.Scribe.FontFile font, SColor tint, string text, Action? drawAction)
    {
        OrigamiMetrics m = Origami.Current.Metrics;
        using (paper.Row(id).Width(UnitValue.StretchOne).Height(UnitValue.Auto).MinHeight(34)
            .Margin(m.PaddingLarge, m.PaddingLarge, m.Spacing, m.SpacingLarge)
            .Padding(9, 6).Rounded(m.ContainerRounding).Gap(m.SpacingMedium)
            .BackgroundColor(EditorTheme.WithAlpha(tint, 26))
            .BorderColor(EditorTheme.WithAlpha(tint, 71)).BorderWidth(1).Enter())
        {
            paper.Box($"{id}_dot").Width(7).Height(7).Rounded(4)
                .Margin(0, UnitValue.Stretch())
                .BackgroundColor(tint)
                .Glow(0, 0, 7, 0, EditorTheme.WithAlpha(tint, 180)).IsNotInteractable();
            paper.Box($"{id}_t").Width(UnitValue.StretchOne).Height(UnitValue.Auto).Margin(0, UnitValue.StretchOne).IsNotInteractable()
                .Text(text, font).TextColor(tint)
                .FontSize(EditorTheme.FontSizeSmall).Wrap(Scribe.TextWrapMode.Wrap).Alignment(TextAlignment.MiddleLeft);
            drawAction?.Invoke();
        }
    }

    /// <summary>Mode-title strip: active mode's icon + name over a bottom divider (design .tr-mode-title).</summary>
    private static void DrawModeTitle(Paper paper, string id, Prowl.Scribe.FontFile font)
    {
        (IOrigamiIcon? icon, string? name) = ModeInfo(ActiveTab);
        Scribe.FontFile semi = EditorTheme.FontSemiBold ?? font;
        using (paper.Column(id).Width(UnitValue.StretchOne).Height(UnitValue.Auto).MarginBottom(6).Enter())
        {
            using (paper.Row($"{id}_r").Width(UnitValue.StretchOne).Height(24)
                .Padding(12, 12, 2, 8).Gap(7).IsNotInteractable().Enter())
            {
                paper.Box($"{id}_i").Width(14).Height(UnitValue.StretchOne).IsNotInteractable()
                    .Icon(paper, icon, EditorTheme.AccentText, size: 13f);
                paper.Box($"{id}_t").Width(UnitValue.StretchOne).Height(UnitValue.StretchOne).IsNotInteractable()
                    .Text(name, semi).TextColor(EditorTheme.Ink500)
                    .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft);
            }
            paper.Box($"{id}_d").Width(UnitValue.StretchOne).Height(1)
                .BackgroundColor(EditorTheme.BorderSoft).IsNotInteractable();
        }
    }

    // Says that stamps lie over what the active tab's brush changes, which can keep a stroke from showing
    private void DrawCoveredBanner(Paper paper, string id, Prowl.Scribe.FontFile font)
    {
        int active = _stamps.Count(stamp => stamp.EnabledInHierarchy && TerrainStampGUI.Covers(stamp, ActiveTab));
        if (active == 0)
            return;
        string covered = ActiveTab switch
        {
            TerrainTab.Paint => "paint",
            TerrainTab.Holes => "holes",
            TerrainTab.Details => "details",
            _ => "sculpts",
        };
        DrawBanner(paper, id, font, EditorTheme.Blue400, $"{active} non-destructive {(active == 1 ? "stamp" : "stamps")} active over base {covered}", () =>
            Origami.Button(paper, $"{id}_go", "View Stamps", () => ActiveTab = TerrainTab.Stamps).Small().Soft().Show());
    }

    private static void DrawSculpt(Paper paper, string id, Prowl.Scribe.FontFile font)
    {
        EditorGUI.SectionHeader(paper, $"{id}_h", "Sculpt Tool", first: true);
        EditorGUI.Row(paper, $"{id}_toolrow", "", () =>
            Origami.ButtonGroup(paper, $"{id}_tool", (int)ActiveHeightTool, v => ActiveHeightTool = (HeightTool)v)
                .Segmented().FullWidth()
                .Item("Raise").Item("Lower").Item("Flatten").Item("Smooth")
                .Show());

        if (ActiveHeightTool == HeightTool.Flatten)
            EditorGUI.Row(paper, $"{id}_flath", "Target Height", () =>
                Origami.Slider(paper, $"{id}_flath_v", FlattenHeight, v => FlattenHeight = v, 0f, 1f).Format("F2").Show());
        EditorGUI.Note(paper, $"{id}_hint", "Target height is a share of the terrain's height");

        DrawBrushBlock(paper, $"{id}_brush", font);
    }

    private void DrawStamps(Paper paper, string id, Prowl.Scribe.FontFile font, TerrainComponent terrain)
    {
        if (s_hovered.Terrain == terrain.Identifier)
            s_hovered = default;
        if (_stamps.Count == 0)
        {
            foreach ((string suffix, string title, int cols, TerrainStampPreset[] presets) in new[]
            {
                ("addsh", "Shapes", 3, TerrainStampPreset.Shapes),
                ("addh", "Height", 3, TerrainStampPreset.Heights),
                ("adds", "Surface", 2, TerrainStampPreset.Surfaces),
                ("addp", "Paths", 2, TerrainStampPreset.Paths),
            })
            {
                EditorGUI.SectionHeader(paper, $"{id}_{suffix}", title, first: suffix == "addsh");
                DrawQuickAdd(paper, $"{id}_{suffix}", cols, presets, Add);
            }
            DrawEmptyState(paper, $"{id}_empty", font, EditorIcons.Stamp_I, "Add a stamp above, or drag a heightmap texture or a mesh onto the terrain in the Scene view.");
            return;
        }

        using (paper.Row($"{id}_addrow").Width(UnitValue.StretchOne).Height(UnitValue.Auto).Padding(Origami.Current.Metrics.PaddingLarge, 0).Enter())
            Origami.Button(paper, $"{id}_add", "Add Stamp", () => Origami.ContextMenu(paper.PointerPos.X, paper.PointerPos.Y, menu =>
            {
                menu.Header("Height").Submenu("Shapes", sub => AddItems(sub, TerrainStampPreset.Shapes, Add), EditorIcons.Shapes);
                AddItems(menu, TerrainStampPreset.Heights, Add);
                AddItems(menu.Separator().Header("Surface"), TerrainStampPreset.Surfaces, Add);
                AddItems(menu.Separator().Header("Paths"), TerrainStampPreset.Paths, Add);
            })).LeadingIcon(EditorIcons.Plus_I).Small().FullWidth().Soft().Tooltip("Adds a stamp where the Scene view looks at the terrain.").Show();

        bool anyOn = _stamps.Exists(stamp => stamp.Enabled);
        DrawSectionActions(paper, $"{id}_stackh", $"Stamp Stack ({_stamps.Count})", () =>
        {
            MiniButton(paper, $"{id}_all", anyOn ? EditorIcons.ToggleOn_I : EditorIcons.ToggleOff_I, anyOn ? "Turn every stamp off" : "Turn every stamp on", () =>
            {
                if (terrain.IsNotValid()) return;
                List<TerrainStampBase> all = [];
                terrain.GetStamps(all);
                TerrainStampCommands.SetEnabled(all, !anyOn);
            }, danger: false, enabled: true);
            Origami.Button(paper, $"{id}_bakeall", "Bake All", () =>
                Origami.Confirm("Bake All Stamps?",
                    "This writes every stamp that is on into the terrain and removes them. The ground keeps its look. Rules such as rock on every cliff stop following it. Undo brings them back.",
                    () =>
                    {
                        if (terrain.IsNotValid())
                            return;
                        List<TerrainStampBase> all = [], targets = [];
                        terrain.GetStamps(all);
                        terrain.CollectBakeable(all, targets);
                        if (targets.Count == 0)
                        {
                            TerrainStampGUI.ReportNothingBaked();
                            return;
                        }
                        TerrainStampCommands.RunBreakingDelete(targets, () =>
                        {
                            if (terrain.IsNotValid())
                                return;
                            if (!TerrainStampCommands.BakeAll(terrain, out int skipped))
                                TerrainStampGUI.ReportNothingBaked();
                            else if (skipped > 0)
                                TerrainStampGUI.ReportPartiallyBaked(skipped);
                        });
                    })).Small().Soft().Margin(0, UnitValue.Stretch()).Disabled(terrain.ActiveStampCount == 0)
                .Tooltip("Makes every stamp that is on a permanent part of the terrain and removes them.").Show();
        });

        TerrainStampBase? selected = _stamps.Find(stamp => stamp.IsValid() && stamp.Identifier == SelectedStamp);
        string? selectedNoEffect = null;
        using (paper.Column($"{id}_rows").Width(UnitValue.StretchOne).Height(UnitValue.Auto)
            .Padding(8, 0).Gap(2).Enter())
        {
            for (int i = 0; i < _stamps.Count; i++)
            {
                TerrainStampBase stamp = _stamps[i];
                if (stamp.IsNotValid())
                    continue;
                string? noEffect = TerrainStampCommands.WhyNoEffect(stamp);
                if (ReferenceEquals(stamp, selected))
                    selectedNoEffect = noEffect;
                DrawStampRow(paper, $"{id}_{stamp.Identifier}", font, terrain.Identifier, stamp,
                    TerrainStampCommands.FindSibling(_stamps, i, -1), TerrainStampCommands.FindSibling(_stamps, i, 1), noEffect);
            }
        }
        DrawCaption(paper, $"{id}_cap", font, "Heights apply first, then paint, holes and grass. Within each, top to bottom.");

        if (selected.IsNotValid())
            return;

        // Each stamp's controls have their own ids, so a field being typed in never carries over to the next stamp
        string controls = $"{id}_c{selected.Identifier}";
        DrawSectionActions(paper, $"{controls}_h", selected.GameObject.Name, () =>
        {
            Origami.Button(paper, $"{controls}_go", "Select in Scene", () => SelectInScene(selected)).Small().Soft().Margin(0, UnitValue.Stretch()).Show();
            TerrainStampGUI.DrawDropButton(paper, $"{controls}_drop", selected);
            TerrainStampGUI.DrawBakeButton(paper, $"{controls}_bake", terrain, selected, selectedNoEffect);
        });
        TerrainStampGUI.DrawControls(paper, controls, selected, selectedNoEffect);

        void Add(TerrainStampPreset preset)
        {
            if (terrain.IsValid())
                SelectedStamp = TerrainStampCommands.Add(terrain, preset, TerrainStampCommands.SpawnPointOf(terrain)).Identifier;
        }
    }

    // An item for each preset, as DrawQuickAdd has a button
    private static void AddItems(ContextBuilder menu, TerrainStampPreset[] presets, Action<TerrainStampPreset> add)
    {
        foreach (TerrainStampPreset preset in presets)
            menu.Item(preset.Name, () => add(preset), iconDraw: preset.Icon, tooltip: preset.Tooltip);
    }

    // A button for each preset, at most as many to a line as their names leave room for and spread evenly over the lines
    private static void DrawQuickAdd(Paper paper, string id, int columns, TerrainStampPreset[] presets, Action<TerrainStampPreset> add)
    {
        int lines = (presets.Length + columns - 1) / columns;
        for (int line = 0, start = 0, count; line < lines; line++, start += count)
        {
            count = (presets.Length - start + lines - line - 1) / (lines - line);
            using (paper.Row($"{id}{start}").Width(UnitValue.StretchOne).Height(UnitValue.Auto)
                .Padding(Origami.Current.Metrics.PaddingLarge, 0).MarginBottom(6).Gap(6).Enter())
            {
                foreach (TerrainStampPreset preset in presets.AsSpan(start, count))
                    Origami.Button(paper, $"{id}_{preset.Name}", preset.Name, () => add(preset)).LeadingIcon(preset.Icon).Small().FullWidth().Soft().Tooltip(preset.Tooltip).Show();
            }
        }
    }

    // A stamp of the stack between the objects it can move to before and after, with why it does nothing, null where it does
    // something. Its actions stand in for what it does while it is picked or under the cursor.
    private static void DrawStampRow(Paper paper, string id, Prowl.Scribe.FontFile font, Guid terrainId, TerrainStampBase stamp, GameObject? before, GameObject? after, string? noEffect)
    {
        SColor color = TerrainStampGUI.ColorOf(stamp);
        Guid identifier = stamp.Identifier;
        bool selected = SelectedStamp == identifier;
        SColor off = selected ? EditorTheme.Ink300 : EditorTheme.InkDim;
        if (!stamp.EnabledInHierarchy)
            color = off;
        SColor ink = !stamp.EnabledInHierarchy ? off : selected ? EditorTheme.Ink500 : EditorTheme.Ink400;
        using (ListRow(paper, id, selected, () => SelectedStamp = identifier))
        {
            bool hovered = paper.IsParentHovered, showActions = selected || hovered;
            if (hovered)
                s_hovered = (terrainId, identifier, Time.FrameCount);
            bool objectOn = stamp.GameObject.EnabledInHierarchy;
            MiniButton(paper, $"{id}_on", stamp.EnabledInHierarchy ? EditorIcons.ToggleOn_I : EditorIcons.ToggleOff_I,
                !objectOn ? "Turned off in the Hierarchy" : stamp.Enabled ? "Turn off" : "Turn on",
                () => { if (stamp.IsValid()) TerrainStampCommands.SetEnabled([stamp], !stamp.Enabled); }, danger: false, enabled: objectOn);

            ElementBuilder shape = paper.Box($"{id}_i").Width(16).Height(16).Rounded(Origami.Current.Metrics.SmallRounding)
                .Margin(0, UnitValue.Stretch()).IsNotInteractable();
            Texture2D? heightmap = stamp is TerrainHeightStamp { Source: TerrainStampSource.Texture } height ? height.Heightmap : null;
            if (heightmap.IsNotValid() || !TryDrawThumbnail(paper, shape, heightmap.AssetID, Origami.Current.Metrics.SmallRounding))
                shape.Icon(paper, TerrainStampCommands.IconOf(stamp), color, size: 13f);

            paper.Box($"{id}_n").Width(UnitValue.StretchOne).Height(UnitValue.StretchOne).IsNotInteractable()
                .Text(stamp.GameObject.Name, font).TextColor(ink)
                .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft).TextTruncate();

            if (noEffect != null)
                paper.Box($"{id}_why").Width(7).Height(7).Rounded(4).Margin(0, UnitValue.Stretch()).BackgroundColor(EditorTheme.Amber400).Tooltip(noEffect);

            if (!showActions)
            {
                string mode = TerrainStampGUI.ModeOf(stamp);
                string words = !stamp.CoversWholeTerrain ? mode : mode.Length == 0 ? "Whole terrain" : $"{mode}, whole terrain";
                paper.Box($"{id}_b").Width(UnitValue.Auto).Height(UnitValue.StretchOne).IsNotInteractable()
                    .Text(words, font).TextColor(EditorTheme.Ink400)
                    .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleRight);
                return;
            }

            // A click here would otherwise reach the row too and pick the stamp it was drawn for
            using (paper.Row($"{id}_a").Width(UnitValue.Auto).Height(UnitValue.StretchOne).Gap(2).StopEventPropagation().Enter())
            {
                MiniButton(paper, $"{id}_up", EditorIcons.ChevronUp_I, "Apply earlier", () => MovePast(stamp, before),
                    danger: false, enabled: before.IsValid());
                MiniButton(paper, $"{id}_down", EditorIcons.ChevronDown_I, "Apply later", () => MovePast(stamp, after),
                    danger: false, enabled: after.IsValid());
                MiniButton(paper, $"{id}_go", EditorIcons.Crosshairs_I, "Select in the scene to move it", () => SelectInScene(stamp), danger: false, enabled: true);
                MiniButton(paper, $"{id}_dup", EditorIcons.Copy_I, "Duplicate", () =>
                {
                    if (stamp.IsNotValid()) return;
                    TerrainStampBase? copy = TerrainStampCommands.Duplicate(stamp);
                    if (copy.IsValid()) SelectedStamp = copy.Identifier;
                }, danger: false, enabled: TerrainStampCommands.CanDuplicate(stamp));
                MiniButton(paper, $"{id}_del", EditorIcons.Trash_I, "Delete", () =>
                {
                    if (stamp.IsNotValid()) return;
                    TerrainStampCommands.RunBreakingDelete([stamp], () => { if (stamp.IsValid()) TerrainStampCommands.Delete(stamp); });
                }, danger: true, enabled: true);
            }
        }
    }

    private static void MovePast(TerrainStampBase stamp, GameObject? sibling)
    {
        if (stamp.IsNotValid() || sibling.IsNotValid()) return;
        GameObject[] breaking = [.. new[] { stamp.GameObject, sibling }.Where(go => PrefabUtility.NeedsBreaking([go]))];
        if (breaking.Length > 0)
            PrefabUtility.BreakThenRun(breaking, () => { if (stamp.IsValid() && sibling.IsValid()) TerrainStampCommands.MovePast(stamp, sibling); });
        else
            TerrainStampCommands.MovePast(stamp, sibling);
    }

    private static void SelectInScene(TerrainStampBase stamp) { if (stamp.IsValid()) Selection.Select(stamp.GameObject); }

    private static void DrawPaint(Paper paper, string id, Prowl.Scribe.FontFile font, TerrainComponent terrain, TerrainData data)
    {
        // Clamp the persisted paint layer to the current layer set.
        if (PaintLayer >= data.LayerCount) PaintLayer = data.LayerCount - 1;
        if (PaintLayer < 0) PaintLayer = 0;

        DrawSectionActions(paper, $"{id}_lh", "Paint Layers", () =>
        {
            MiniButton(paper, $"{id}_add", EditorIcons.Plus_I, "Add a layer",
                () => EditBuild(terrain, data, "Add Layer", () => data.AddLayer(new TerrainLayer())), danger: false, enabled: data.LayerCount < TerrainLayers.MaxLayers);
            MiniButton(paper, $"{id}_rem", EditorIcons.Trash_I, "Remove the selected layer", () =>
            {
                if (terrain.IsNotValid() || !TerrainStampCommands.RemoveLayer(terrain, PaintLayer)) return;
                PaintLayer = Math.Clamp(PaintLayer, 0, Math.Max(0, data.LayerCount - 1));
                MarkDataDirty(terrain);
            }, danger: true, enabled: data.LayerCount > 1);
        });

        DrawLayerList(paper, id, font, data, PaintLayer, i => PaintLayer = i);
        DrawCaption(paper, $"{id}_cap", font, $"{data.LayerCount} / {TerrainLayers.MaxLayers} layers");

        // Selected layer settings.
        if (data.LayerCount > 0)
        {
            TerrainLayer sl = data.Layers[PaintLayer];
            EditorGUI.SectionHeader(paper, $"{id}_slh", $"Layer {PaintLayer}");
            PropertyGridUtils.DrawField(paper, $"{id}_alb", "Albedo", typeof(Texture2D), sl.Albedo,
                v => { sl.Albedo = v as Texture2D; MarkDataDirty(terrain); }, 0);
            PropertyGridUtils.DrawField(paper, $"{id}_nrm", "Normal Map", typeof(Texture2D), sl.NormalMap,
                v => { sl.NormalMap = v as Texture2D; MarkDataDirty(terrain); }, 0);
            EditorGUI.Row(paper, $"{id}_til", "Tiling", () =>
                Origami.NumericField<float>(paper, $"{id}_til_v", sl.Tiling,
                    v => { sl.Tiling = MathF.Max(0.01f, v); MarkDataDirty(terrain); }).Min(0.01f).Show());
            EditorGUI.Row(paper, $"{id}_rgh", "Roughness", () =>
                Origami.Slider(paper, $"{id}_rgh_v", sl.Roughness, v => { sl.Roughness = v; MarkDataDirty(terrain); }, 0f, 1f).Format("F2").Show());
            EditorGUI.Row(paper, $"{id}_hb", "Height Blend", () =>
                Origami.Slider(paper, $"{id}_hb_v", sl.HeightBlend, v => { sl.HeightBlend = v; MarkDataDirty(terrain); }, 0f, 1f).Format("F2").Show());
            EditorGUI.Row(paper, $"{id}_mv", "Macro Variation", () =>
                Origami.Slider(paper, $"{id}_mv_v", sl.MacroVariation, v => { sl.MacroVariation = v; MarkDataDirty(terrain); }, 0f, 1f).Format("F2").Show());
            EditorGUI.SettingsToggle(paper, $"{id}_hex", "Hex Tiling", sl.HexTiling,
                v => { sl.HexTiling = v; MarkDataDirty(terrain); }, separator: false);
        }

        DrawBrushBlock(paper, $"{id}_brush", font);
    }

    /// <summary>Draws the terrain's material layers as a list to pick one from.</summary>
    internal static void DrawLayerList(Paper paper, string id, Prowl.Scribe.FontFile font, TerrainData data, int picked, Action<int> onPick)
    {
        OrigamiMetrics m = Origami.Current.Metrics;
        using (paper.Column($"{id}_layers").Width(UnitValue.StretchOne).Height(UnitValue.Auto)
            .Padding(8, 0).Gap(2).Enter())
        {
            for (int i = 0; i < data.LayerCount; i++)
            {
                int idx = i;
                bool selected = picked == i;
                Texture2D? albedo = data.Layers[i].Albedo;
                string lname = albedo.IsValid() ? albedo.Name : $"Layer {i}";
                using (ListRow(paper, $"{id}_l{i}", selected, () => onPick(idx)))
                {
                    ElementBuilder swBox = paper.Box($"{id}_l{i}_sw").Width(16).Height(16).Rounded(m.SmallRounding)
                        .Margin(0, UnitValue.Stretch())
                        .BorderColor(EditorTheme.WithAlpha(SColor.White, 38)).BorderWidth(1).IsNotInteractable();
                    if (!TryDrawThumbnail(paper, swBox, albedo.IsValid() ? albedo.AssetID : Guid.Empty, m.SmallRounding))
                        swBox.BackgroundColor(SwatchColor(i));
                    paper.Box($"{id}_l{i}_idx").Width(12).Height(UnitValue.StretchOne).IsNotInteractable()
                        .Text(i.ToString(CultureInfo.CurrentCulture), EditorTheme.FontMono ?? font).TextColor(selected ? EditorTheme.Ink400 : EditorTheme.InkDim)
                        .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft);
                    paper.Box($"{id}_l{i}_n").Width(UnitValue.StretchOne).Height(UnitValue.StretchOne).IsNotInteractable()
                        .Text(lname, font).TextColor(selected ? EditorTheme.Ink500 : EditorTheme.Ink400)
                        .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft).TextTruncate();
                }
            }
        }
    }

    private static void DrawHoles(Paper paper, string id, Prowl.Scribe.FontFile font, TerrainData data)
    {
        EditorGUI.Note(paper, $"{id}_hint", "Click to paint holes, Shift+click to fill");
        DrawBrushBlock(paper, $"{id}_brush", font);
    }

    private static void DrawDetails(Paper paper, string id, Prowl.Scribe.FontFile font, TerrainComponent terrain, TerrainData data)
    {
        DrawSectionActions(paper, $"{id}_ph", "Detail Prototypes", () =>
        {
            MiniButton(paper, $"{id}_padd", EditorIcons.Plus_I, "Add a detail", AddDetail, danger: false, enabled: true);
            MiniButton(paper, $"{id}_prem", EditorIcons.Trash_I, "Remove the selected detail", () =>
            {
                if (terrain.IsNotValid() || !TerrainStampCommands.RemoveDetail(terrain, ActiveDetailIndex)) return;
                ActiveDetailIndex = Math.Clamp(ActiveDetailIndex, 0, Math.Max(0, data.DetailPrototypes.Count - 1));
                MarkDataDirty(terrain);
            }, danger: true, enabled: data.DetailPrototypes.Count > 0);
        });

        DrawDetailGrid(paper, $"{id}_grid", font, data, ActiveDetailIndex, i => ActiveDetailIndex = i, AddDetail);

        if (ActiveDetailIndex >= 0 && ActiveDetailIndex < data.DetailPrototypes.Count)
        {
            DetailPrototype dp = data.DetailPrototypes[ActiveDetailIndex];
            EditorGUI.SectionHeader(paper, $"{id}_sh", "Detail Settings");

            EditorGUI.EnumRow(paper, $"{id}_mode", "Render Mode", dp.RenderMode, v => { dp.RenderMode = v; MarkDataDirty(terrain); });

            if (dp.RenderMode == DetailRenderMode.Mesh)
            {
                PropertyGridUtils.DrawField(paper, $"{id}_mesh", "Mesh", typeof(Mesh), dp.Mesh,
                    v => { dp.Mesh = v as Mesh; MarkDataDirty(terrain); }, 0);
                DrawPrototypeMaterials(paper, $"{id}_mats", "Materials", terrain, dp.Mesh, dp.Materials);
            }
            else
            {
                PropertyGridUtils.DrawField(paper, $"{id}_tex", "Texture", typeof(Texture2D), dp.Texture,
                    v => { dp.Texture = v as Texture2D; MarkDataDirty(terrain); }, 0);
            }

            EditorGUI.Row(paper, $"{id}_dens", "Density", () =>
                Origami.Slider(paper, $"{id}_dens_v", dp.Density, v => { dp.Density = v; MarkDataDirty(terrain); }, 0f, 50f).Format("F1").Show());
            if (dp.RenderMode == DetailRenderMode.Grass)
                EditorGUI.Row(paper, $"{id}_range", "Range", () =>
                    Origami.Slider(paper, $"{id}_range_v", dp.Range, v => { dp.Range = v; MarkDataDirty(terrain); }, 5f, 400f).Format("F0").Show());

            EditorGUI.Row(paper, $"{id}_minw", "Min Width", () =>
                Origami.Slider(paper, $"{id}_minw_v", dp.MinWidth, v => { dp.MinWidth = v; MarkDataDirty(terrain); }, 0.1f, 5f).Format("F2").Show());
            EditorGUI.Row(paper, $"{id}_maxw", "Max Width", () =>
                Origami.Slider(paper, $"{id}_maxw_v", dp.MaxWidth, v => { dp.MaxWidth = v; MarkDataDirty(terrain); }, 0.1f, 5f).Format("F2").Show());
            EditorGUI.Row(paper, $"{id}_minh", "Min Height", () =>
                Origami.Slider(paper, $"{id}_minh_v", dp.MinHeight, v => { dp.MinHeight = v; MarkDataDirty(terrain); }, 0.1f, 5f).Format("F2").Show());
            EditorGUI.Row(paper, $"{id}_maxh", "Max Height", () =>
                Origami.Slider(paper, $"{id}_maxh_v", dp.MaxHeight, v => { dp.MaxHeight = v; MarkDataDirty(terrain); }, 0.1f, 5f).Format("F2").Show());
            EditorGUI.Row(paper, $"{id}_noise", "Noise Size", () =>
                Origami.Slider(paper, $"{id}_noise_v", dp.NoiseSize, v => { dp.NoiseSize = v; MarkDataDirty(terrain); }, 0.5f, 50f).Format("F1").Show());
            if (dp.RenderMode == DetailRenderMode.Grass)
            {
                EditorGUI.Row(paper, $"{id}_stiff", "Stiffness", () =>
                    Origami.Slider(paper, $"{id}_stiff_v", dp.Stiffness, v => { dp.Stiffness = v; MarkDataDirty(terrain); }, 0f, 1f).Format("F2").Show());
                EditorGUI.Row(paper, $"{id}_gt", "Ground Tint", () =>
                    Origami.Slider(paper, $"{id}_gt_v", dp.GroundTint, v => { dp.GroundTint = v; MarkDataDirty(terrain); }, 0f, 1f).Format("F2").Show());
                PropertyGridUtils.DrawField(paper, $"{id}_rc", "Root Color", typeof(Prowl.Vector.Color), dp.RootColor,
                    v => { dp.RootColor = (Prowl.Vector.Color)v!; MarkDataDirty(terrain); }, 0);
                PropertyGridUtils.DrawField(paper, $"{id}_tc", "Tip Color", typeof(Prowl.Vector.Color), dp.TipColor,
                    v => { dp.TipColor = (Prowl.Vector.Color)v!; MarkDataDirty(terrain); }, 0);
            }
            else
            {
                EditorGUI.SettingsToggle(paper, $"{id}_atn", "Align To Normal", dp.AlignToNormal,
                    v => { dp.AlignToNormal = v; MarkDataDirty(terrain); }, separator: false);
                PropertyGridUtils.DrawField(paper, $"{id}_hc", "Healthy Color", typeof(Prowl.Vector.Color), dp.HealthyColor,
                    v => { dp.HealthyColor = (Prowl.Vector.Color)v!; MarkDataDirty(terrain); }, 0);
                PropertyGridUtils.DrawField(paper, $"{id}_dc", "Dry Color", typeof(Prowl.Vector.Color), dp.DryColor,
                    v => { dp.DryColor = (Prowl.Vector.Color)v!; MarkDataDirty(terrain); }, 0);
            }
        }

        DrawBrushBlock(paper, $"{id}_brush", font);

        void AddDetail() => EditBuild(terrain, data, "Add Detail", () => data.AddDetailPrototype(new DetailPrototype()));
    }

    /// <summary>Draws the terrain's detail prototypes as a grid to pick one from, with a tile that adds one where that is given.</summary>
    internal static void DrawDetailGrid(Paper paper, string id, Prowl.Scribe.FontFile font, TerrainData data, int picked, Action<int> onPick, Action? onAdd)
    {
        DrawProtoGrid(paper, id, font, data.DetailPrototypes.Count, picked, onPick,
            i => AssetOf(i) is { } asset && asset.IsValid() ? asset.Name : "Empty",
            i => data.DetailPrototypes[i].RenderMode == DetailRenderMode.Mesh ? EditorIcons.Cube_I : EditorIcons.Seedling_I,
            onAdd,
            i => AssetOf(i) is { } asset && asset.IsValid() ? asset.AssetID : Guid.Empty);

        Asset? AssetOf(int i) => data.DetailPrototypes[i] is { RenderMode: DetailRenderMode.Mesh } mesh ? mesh.Mesh : data.DetailPrototypes[i].Texture;
    }

    private static void DrawTrees(Paper paper, string id, Prowl.Scribe.FontFile font, TerrainComponent terrain, TerrainData data)
    {
        void AddTree() { data.TreePrototypes.Add(new TreePrototype()); MarkDataDirty(terrain); }
        DrawSectionActions(paper, $"{id}_ph", "Tree Prototypes", () =>
        {
            MiniButton(paper, $"{id}_padd", EditorIcons.Plus_I, "Add a tree", AddTree, danger: false, enabled: true);
            MiniButton(paper, $"{id}_prem", EditorIcons.Trash_I, "Remove the selected tree", () =>
            {
                if (ActiveTreePrototype >= 0 && ActiveTreePrototype < data.TreePrototypes.Count)
                {
                    var preProtos = new List<TreePrototype>(data.TreePrototypes);
                    TerrainSnapshot before = data.Capture();
                    data.RemoveTreePrototype(ActiveTreePrototype);
                    var postProtos = new List<TreePrototype>(data.TreePrototypes);
                    TerrainSnapshot after = data.Capture();

                    if (terrain.IsValid())
                        TerrainDataUndo.Register("Remove Tree Prototype", terrain, data,
                            d => { d.TreePrototypes.Clear(); d.TreePrototypes.AddRange(preProtos); d.Restore(before); },
                            d => { d.TreePrototypes.Clear(); d.TreePrototypes.AddRange(postProtos); d.Restore(after); });

                    ActiveTreePrototype = Math.Clamp(ActiveTreePrototype, 0, Math.Max(0, data.TreePrototypes.Count - 1));
                    MarkDataDirty(terrain);
                }
            }, danger: true, enabled: data.TreePrototypes.Count > 0);
        });

        DrawProtoGrid(paper, $"{id}_grid", font, data.TreePrototypes.Count, ActiveTreePrototype,
            i => ActiveTreePrototype = i,
            i => data.TreePrototypes[i].Mesh is { } m && m.IsValid() ? m.Name : "Empty",
            _ => EditorIcons.Leaf_I,
            AddTree,
            i => data.TreePrototypes[i].Mesh.IsValid() ? data.TreePrototypes[i].Mesh.AssetID : Guid.Empty);

        if (data.TreePrototypes.Count > 0 && ActiveTreePrototype >= 0 && ActiveTreePrototype < data.TreePrototypes.Count)
        {
            TreePrototype proto = data.TreePrototypes[ActiveTreePrototype];
            EditorGUI.SectionHeader(paper, $"{id}_pth", "Prototype");
            PropertyGridUtils.DrawField(paper, $"{id}_mesh", "Mesh", typeof(Mesh), proto.Mesh,
                v => { proto.Mesh = v as Mesh; MarkDataDirty(terrain); }, 0);
            DrawPrototypeMaterials(paper, $"{id}_mats", "Materials", terrain, proto.Mesh, proto.Materials);
        }

        EditorGUI.SectionHeader(paper, $"{id}_pbh", "Placement Brush");
        EditorGUI.Row(paper, $"{id}_tsz", "Brush Size", () =>
            Origami.Slider(paper, $"{id}_tsz_v", TreeBrushSize, v => TreeBrushSize = v, 1f, 100f).Format("F0").Show());
        EditorGUI.Row(paper, $"{id}_tps", "Trees Per Stroke", () =>
            Origami.NumericField<int>(paper, $"{id}_tps_v", TreesPerStroke, v => TreesPerStroke = Math.Max(1, v)).Min(1).Show());

        EditorGUI.Note(paper, $"{id}_hint", "Click to place, Shift+click to erase");
    }

    private void DrawSettings(Paper paper, string id, Prowl.Scribe.FontFile font, TerrainComponent terrain, TerrainData data)
    {
        EditorGUI.SectionHeader(paper, $"{id}_mh", "Material", first: true);
        PropertyGridUtils.DrawField(paper, $"{id}_mat", "Material", typeof(Material), terrain.Material,
            v => { Undo.RecordObject(terrain, "Material"); terrain.Material = v as Material; }, 0);

        EditorGUI.SectionHeader(paper, $"{id}_dh", "Dimensions");
        EditorGUI.Row(paper, $"{id}_size", "Terrain Size", () =>
            Origami.NumericField<float>(paper, $"{id}_size_v", data.Size, v =>
            {
                float size = MathF.Max(1f, v);
                if (size != data.Size) StepBuild(terrain, data, "Terrain Size", () => data.Size = size);
            }).Min(1f).OnCommit(CommitBuild).Show());
        EditorGUI.Row(paper, $"{id}_height", "Terrain Height", () =>
            Origami.NumericField<float>(paper, $"{id}_height_v", data.Height, v =>
            {
                float height = MathF.Max(0.1f, v);
                if (height != data.Height) StepBuild(terrain, data, "Terrain Height", () => data.Height = height);
            }).Min(0.1f).OnCommit(CommitBuild).Show());

        EditorGUI.Row(paper, $"{id}_hmres", "Heightmap", () =>
            EditorGUI.NumericDropdown(paper, $"{id}_hmres_v", data.HeightmapResolution, newRes =>
            {
                if (newRes != data.HeightmapResolution)
                    Origami.Confirm("Resample Terrain?",
                        $"Changing the heightmap to {newRes} samples resamples the heights, paint, holes and details. Undo puts them back.",
                        () => EditBuild(terrain, data, "Resample Terrain", () => data.ResizeHeightmap(newRes)));
            }, s_heightmapResolutions, static v => v.ToString(CultureInfo.CurrentCulture)).Show());

        EditorGUI.SectionHeader(paper, $"{id}_lh", "Level of Detail");
        EditorGUI.Row(paper, $"{id}_lodq", "LOD Quality", () =>
            Origami.Slider(paper, $"{id}_lodq_v", terrain.LODQuality,
                v => { Undo.RecordObject(terrain, "LOD Quality"); terrain.LODQuality = MathF.Max(1.5f, v); }, 1.5f, 6f).Format("F1").Show());

        EditorGUI.SectionHeader(paper, $"{id}_vh", "Vegetation");
        EditorGUI.Row(paper, $"{id}_detaildist", "Mesh Detail Distance", () =>
            Origami.Slider(paper, $"{id}_detaildist_v", terrain.DetailDistance,
                v => { Undo.RecordObject(terrain, "Detail Distance"); terrain.DetailDistance = MathF.Max(1f, v); }, 10f, 1000f).Format("F0").Show());
        EditorGUI.Row(paper, $"{id}_treedist", "Tree View Distance", () =>
            Origami.Slider(paper, $"{id}_treedist_v", terrain.TreeDistance,
                v => { Undo.RecordObject(terrain, "Tree View Distance"); terrain.TreeDistance = MathF.Max(1f, v); }, 50f, 2000f).Format("F0").Show());

        EditorGUI.SectionHeader(paper, $"{id}_shh", "Shadows");
        EditorGUI.EnumRow(paper, $"{id}_cast", "Shadow Casting", terrain.ShadowCasting, v => { Undo.RecordObject(terrain, "Shadow Casting"); terrain.ShadowCasting = v; });
        EditorGUI.Row(paper, $"{id}_recv", "Receive Shadows", () =>
            Origami.Checkbox(paper, $"{id}_recv_v", terrain.ReceiveShadows, v => { Undo.RecordObject(terrain, "Receive Shadows"); terrain.ReceiveShadows = v; }).Show());
    }

    /// <summary>Size / Strength / Falloff sliders (design .tr-brushrow).</summary>
    private static void DrawBrushBlock(Paper paper, string id, Prowl.Scribe.FontFile font, string title = "Brush")
    {
        OrigamiMetrics m = Origami.Current.Metrics;
        EditorGUI.SectionHeader(paper, $"{id}_h", title);
        using (paper.Column($"{id}_col").Width(UnitValue.StretchOne).Height(UnitValue.Auto)
            .Padding(m.PaddingLarge, 0).Enter())
        {
            EditorGUI.Row(paper, $"{id}_size", "Size", () =>
                Origami.Slider(paper, $"{id}_size_v", BrushSize, v => BrushSize = v, 1f, 500f).Format("F0").Show());
            EditorGUI.Row(paper, $"{id}_str", "Strength", () =>
                Origami.Slider(paper, $"{id}_str_v", BrushStrength, v => BrushStrength = v, 0f, 1f).Format("F2").Show());
        }
    }

    /// <summary>Uppercase accent section header with right-aligned action buttons (design .tr-sec-h + .tr-sec-actions).</summary>
    private static void DrawSectionActions(Paper paper, string id, string text, Action drawActions)
    {
        OrigamiMetrics m = Origami.Current.Metrics;
        Scribe.FontFile? semi = EditorTheme.FontSemiBold ?? EditorTheme.DefaultFont;
        using (paper.Row(id).Width(UnitValue.StretchOne).Height(26)
            .Margin(m.PaddingLarge, m.PaddingLarge, 12, 2).Gap(4).Enter())
        {
            if (semi != null)
                paper.Box($"{id}_t").Width(UnitValue.StretchOne).Height(UnitValue.StretchOne).IsNotInteractable()
                    .Text(text.ToUpperInvariant(), semi).TextColor(EditorTheme.AccentText)
                    .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft);
            drawActions();
        }
    }

    /// <summary>Small 20x20 glass icon button (design .tr-mini).</summary>
    internal static void MiniButton(Paper paper, string id, IOrigamiIcon icon, string tooltip, Action onClick, bool danger, bool enabled)
    {
        ButtonBuilder b = Origami.IconButton(paper, id, icon, onClick)
            .Width(20).Height(20).Margin(0, UnitValue.Stretch()).Soft().Tooltip(tooltip).Disabled(!enabled);
        if (danger) b.Danger();
        b.Show();
    }

    /// <summary>Opens a list row that picks its item when clicked, marked by an accent bar while it is the one picked. The bar's room is kept either way.</summary>
    internal static IDisposable ListRow(Paper paper, string id, bool selected, Action onSelect)
    {
        IDisposable row = paper.Row(id).Width(UnitValue.StretchOne).Height(28).Rounded(Origami.Current.Metrics.Rounding).Padding(8, 0).Gap(8)
            .BackgroundColor(selected ? EditorTheme.Selected : SColor.Transparent)
            .Hovered.BackgroundColor(selected ? EditorTheme.Selected : EditorTheme.Hover).End()
            .OnClick(_ => onSelect()).Enter();
        paper.Box($"{id}_bar").Width(2).Height(16).Margin(0, UnitValue.Stretch())
            .BackgroundColor(selected ? EditorTheme.Accent : SColor.Transparent).IsNotInteractable();
        return row;
    }

    /// <summary>Dim right-aligned line closing a list.</summary>
    private static void DrawCaption(Paper paper, string id, Prowl.Scribe.FontFile font, string text) =>
        paper.Box(id).Width(UnitValue.StretchOne).Height(UnitValue.Auto).MinHeight(16).Margin(Origami.Current.Metrics.PaddingLarge, Origami.Current.Metrics.PaddingLarge, 4, 6).IsNotInteractable()
            .Text(text, font).Wrap(Scribe.TextWrapMode.Wrap)
            .TextColor(EditorTheme.Ink400).FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleRight);

    /// <summary>Fills a box with an asset's thumbnail, false when it has none yet.</summary>
    private static bool TryDrawThumbnail(Paper paper, ElementBuilder box, Guid asset, float rounding)
    {
        Texture2D? thumb = EditorAssetBackend.Instance?.GetThumbnailTexture(asset);
        if (thumb.IsNotValid())
            return false;
        box.Clip().OnPostLayout((h, rect) => paper.Draw(ref h, (canvas, rr) =>
            canvas.DrawImageRounded(thumb, (float)rr.Min.X, (float)rr.Min.Y,
                (float)rr.Size.X, (float)rr.Size.Y, rounding)));
        return true;
    }

    /// <summary>Auto-fill thumbnail grid of prototypes with a trailing "+" add tile where one is asked for (design .tr-protogrid).
    /// Draws the asset's real thumbnail when available, falling back to the vector icon.</summary>
    private static void DrawProtoGrid(Paper paper, string id, Prowl.Scribe.FontFile font, int count,
        int selected, Action<int> onSelect, Func<int, string> getName, Func<int, IOrigamiIcon> getIcon,
        Action? onAdd, Func<int, Guid> getThumbGuid)
    {
        OrigamiMetrics m = Origami.Current.Metrics;
        const int Cols = 4;
        int total = onAdd != null ? count + 1 : count;
        int rows = (total + Cols - 1) / Cols;
        for (int r = 0; r < rows; r++)
        {
            using (paper.Row($"{id}_r{r}").Width(UnitValue.StretchOne).Height(UnitValue.Auto)
                .Padding(m.PaddingLarge, 0).Gap(6).Enter())
            {
                for (int c = 0; c < Cols; c++)
                {
                    int idx = r * Cols + c;
                    if (idx < count)
                    {
                        int capture = idx;
                        bool sel = selected == idx;
                        SColor tint = SwatchColor(idx);
                        using (paper.Column($"{id}_t{idx}").Width(UnitValue.Stretch()).Height(UnitValue.Auto)
                            .Padding(3, 6).Gap(5).Rounded(m.ContainerRounding)
                            .BackgroundColor(sel ? EditorTheme.Selected : SColor.Transparent)
                            .Hovered.BackgroundColor(sel ? EditorTheme.Selected : EditorTheme.Hover).End()
                            .BorderColor(sel ? EditorTheme.WithAlpha(EditorTheme.Accent, 102) : SColor.Transparent).BorderWidth(1)
                            .OnClick(_ => onSelect(capture)).Enter())
                        {
                            ElementBuilder thumbBox = paper.Box($"{id}_t{idx}_th").Width(46).Height(46).Rounded(m.Rounding)
                                .Margin(UnitValue.Stretch(), 0)
                                .BackgroundColor(EditorTheme.WithAlpha(tint, 34))
                                .BorderColor(EditorTheme.WithAlpha(tint, 85)).BorderWidth(1)
                                .IsNotInteractable();
                            if (!TryDrawThumbnail(paper, thumbBox, getThumbGuid(idx), m.Rounding))
                                thumbBox.Icon(paper, getIcon(idx), tint, size: 20f);
                            paper.Box($"{id}_t{idx}_n").Width(UnitValue.StretchOne).Height(12).IsNotInteractable()
                                .Text(getName(idx), font).TextColor(EditorTheme.Ink400)
                                .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter).TextTruncate();
                        }
                    }
                    else if (idx == count && onAdd != null)
                    {
                        paper.Box($"{id}_add").Width(UnitValue.Stretch()).Height(70).Rounded(m.ContainerRounding)
                            .BorderColor(EditorTheme.BorderStrong).BorderWidth(1)
                            .Hovered.BackgroundColor(EditorTheme.Selected).End()
                            .OnClick(_ => onAdd())
                            .Icon(paper, EditorIcons.Plus_I, EditorTheme.InkDim, size: 18f);
                    }
                    else
                    {
                        paper.Box($"{id}_e{r}_{c}").Width(UnitValue.Stretch()).Height(1).IsNotInteractable();
                    }
                }
            }
        }
    }

    /// <summary>Decorative per-index swatch colour (design hsl(i*60+260, 55%, 55%)).</summary>
    private static SColor SwatchColor(int i) => Hsl(i * 60f + 260f, 0.55f, 0.55f);

    private static SColor Hsl(float h, float s, float l)
    {
        h = ((h % 360f) + 360f) % 360f;
        float cc = (1f - MathF.Abs(2f * l - 1f)) * s;
        float x = cc * (1f - MathF.Abs((h / 60f) % 2f - 1f));
        float mm = l - cc / 2f;
        float r, g, b;
        if (h < 60f)       { r = cc; g = x;  b = 0f; }
        else if (h < 120f) { r = x;  g = cc; b = 0f; }
        else if (h < 180f) { r = 0f; g = cc; b = x;  }
        else if (h < 240f) { r = 0f; g = x;  b = cc; }
        else if (h < 300f) { r = x;  g = 0f; b = cc; }
        else               { r = cc; g = 0f; b = x;  }
        return SColor.FromArgb(255,
            Math.Clamp((int)((r + mm) * 255f), 0, 255),
            Math.Clamp((int)((g + mm) * 255f), 0, 255),
            Math.Clamp((int)((b + mm) * 255f), 0, 255));
    }

    #endregion

    #region Material List (shared)

    /// <summary>
    /// Draws a per-submesh Materials list for a terrain prototype. Resizes the <paramref name="materials"/>
    /// list to match the mesh's <see cref="Mesh.SubMeshCount"/> when a mesh is assigned, so users see one
    /// slot per submesh; falls back to a single "Material" field when no mesh is assigned yet.
    /// </summary>
    private static void DrawPrototypeMaterials(Paper paper, string id, string label, TerrainComponent terrain, Mesh? mesh, List<Material?> materials)
    {
        OrigamiMetrics m = Origami.Current.Metrics;
        // Left accent strip (design .tr-matlist) wrapping the per-submesh fields.
        using (paper.Row($"{id}_wrap").Width(UnitValue.StretchOne).Height(UnitValue.Auto)
            .Margin(16, m.PaddingLarge, 0, m.SpacingLarge).Enter())
        {
            paper.Box($"{id}_strip").Width(2).Height(UnitValue.StretchOne)
                .BackgroundColor(EditorTheme.BorderSoft).IsNotInteractable();

            using (paper.Column($"{id}_col").Width(UnitValue.StretchOne).Height(UnitValue.Auto).Enter())
            {
                if (mesh.IsNotValid())
                {
                    // No mesh assigned show a single material field (will end up as submesh 0).
                    AssetRef<Material> single = materials.Count > 0 ? materials[0] : default;
                    PropertyGridUtils.DrawField(paper, $"{id}_single", label, typeof(Material), single,
                        v =>
                        {
                            var val = v as Material;
                            if (materials.Count == 0) materials.Add(val); else materials[0] = val;
                            MarkDataDirty(terrain);
                        }, 0);
                    return;
                }

                int subCount = mesh.SubMeshCount;
                // One slot per submesh is shown, and the list only grows when a missing slot is assigned.
                for (int i = 0; i < subCount; i++)
                {
                    int capturedIndex = i;
                    string slotLabel = subCount > 1 ? $"{label} [{i}]" : label;
                    Material? current = i < materials.Count ? materials[i] : null;
                    PropertyGridUtils.DrawField(paper, $"{id}_{i}", slotLabel, typeof(Material), current,
                        v =>
                        {
                            while (materials.Count <= capturedIndex) materials.Add(null);
                            materials[capturedIndex] = v as Material;
                            MarkDataDirty(terrain);
                        }, 0);
                }
            }
        }
    }

    #endregion

    #region Brush Application

    /// <summary>
    /// Applies the active tab's brush at a point across the terrain, for one frame of a held stroke. Shift lowers,
    /// fills holes or thins details. Returns whether anything changed.
    /// </summary>
    public static bool ApplyBrush(TerrainData data, Float2 terrainUV, float deltaTime, bool shift)
    {
        Float2 at = terrainUV * data.Size;
        float rate = BrushStrength * deltaTime;
        TerrainEdited edited = ActiveTab switch
        {
            TerrainTab.Height => ActiveHeightTool switch
            {
                HeightTool.Raise or HeightTool.Lower => data.Edit(TerrainBrush.Raise, at, BrushSize,
                    rate * 1.5f * data.Height * (ActiveHeightTool == HeightTool.Lower ^ shift ? -1f : 1f)),
                HeightTool.Flatten => data.Edit(TerrainBrush.Flatten, at, BrushSize, MathF.Min(rate * 1.5f, 1f), FlattenHeight * data.Height),
                _ => data.Edit(TerrainBrush.Smooth, at, BrushSize, MathF.Min(rate * 1.5f, 1f)),
            },
            TerrainTab.Paint => data.Edit(TerrainBrush.Paint, at, BrushSize, MathF.Min(rate * 5f, 1f), layer: PaintLayer),
            TerrainTab.Holes => data.Edit(TerrainBrush.Hole, at, BrushSize, shift ? -1f : 1f),
            TerrainTab.Details => data.Edit(TerrainBrush.Detail, at, BrushSize, Math.Clamp(rate * 3f, 0f, 1f) * (shift ? -1f : 1f), layer: ActiveDetailIndex),
            _ => new TerrainEdited(default, default, []),
        };
        return edited.Areas.Count > 0;
    }

    #endregion

    #region Save

    private static void SaveToAsset(TerrainData data)
    {
        EditorAssetBackend? db = EditorAssetBackend.Instance;
        if (db != null && data.AssetID != Guid.Empty)
        {
            EditorUtility.SaveAsset(data);
            Debug.Log("[TerrainEditor] Saved terrain data.");
        }
        else
        {
            Debug.LogWarning("[TerrainEditor] Cannot save TerrainData has no asset ID.");
        }
    }

    /// <summary>Places trees of the active prototype at random within the tree brush around a point across the terrain, returning how many.</summary>
    public static int PlaceTrees(TerrainData data, Float2 uv)
    {
        if (data.TreePrototypes.Count == 0 || ActiveTreePrototype >= data.TreePrototypes.Count)
            return 0;

        var rng = new Random((int)(uv.X * 10000) ^ (int)(uv.Y * 10000) ^ Environment.TickCount);
        float brushRadiusUV = TreeBrushSize / data.Size;
        List<TreeInstance> placed = [];
        for (int i = 0; i < TreesPerStroke; i++)
        {
            float angle = (float)(rng.NextDouble() * Math.PI * 2);
            float radius = (float)(rng.NextDouble() * brushRadiusUV);
            Float2 pos = uv + new Float2(MathF.Cos(angle) * radius, MathF.Sin(angle) * radius);
            if (pos.X < 0 || pos.X > 1 || pos.Y < 0 || pos.Y > 1) continue;

            float scale = 0.8f + (float)rng.NextDouble() * 0.4f;
            placed.Add(new TreeInstance
            {
                Position = pos,
                PrototypeIndex = ActiveTreePrototype,
                Rotation = (float)(rng.NextDouble() * Math.PI * 2),
                WidthScale = scale,
                HeightScale = scale,
            });
        }
        if (placed.Count > 0)
            data.AddTrees(placed);
        return placed.Count;
    }

    /// <summary>Removes the trees within the tree brush around a point across the terrain, returning how many.</summary>
    public static int RemoveTrees(TerrainData data, Float2 uv) => data.RemoveTrees(uv, TreeBrushSize / data.Size);

    /// <summary>Mark the terrain data as dirty (called from TerrainSceneEditor after brush strokes).</summary>
    public void MarkDirty() => MarkDataDirty(_terrain);

    // Static accessor for the scene editor to find the active TerrainEditor instance
    internal static TerrainEditor? ActiveInstance { get; set; }

    #endregion

    #region Editor Callbacks

    /// <summary>Auto-save all TerrainData assets when the scene is saved.</summary>
    [OnSceneSaved]
    static void OnSceneSaved()
    {
        if (EditorSceneManager.EditedWorld.IsNotValid()) return;
        EditorAssetBackend? db = EditorAssetBackend.Instance;
        if (db == null) return;

        foreach (GameObject go in EditorSceneManager.EditedWorld.Objects.Where(o => o.EnabledInHierarchy))
        {
            TerrainComponent? terrain = go.GetComponent<Runtime.Terrain.TerrainComponent>();
            if (terrain.IsNotValid()) continue;

            TerrainData? terrainData = terrain.Data;
            if (terrainData.IsNotValid() || terrainData.AssetID == Guid.Empty) continue;

            try
            {
                EditorUtility.SaveAsset(terrainData);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"Failed to save TerrainData '{terrainData.Name}': {ex.Message}");
            }
        }
    }

    #endregion
}
