// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Reflection;

using Prowl.Editor.Core;
using Prowl.Editor.GUI;
using Prowl.Editor.Prefabs;
using Prowl.Editor.Theming;
using Prowl.Ember;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Runtime.Terrain;
using Prowl.Vector;

using PropertyGridUtils = Prowl.Editor.GUI.PropertyGridUtils;
using SColor = System.Drawing.Color;

namespace Prowl.Editor.Inspector;

/// <summary>What every kind of terrain stamp's inspector is drawn with, shared with the terrain's Stamps tab.</summary>
internal static class TerrainStampGUI
{
    private static readonly SColor s_teal = SColor.FromArgb(255, 45, 212, 191);
    private static readonly SColor s_cyan = SColor.FromArgb(255, 34, 211, 238);
    private static readonly SColor s_purple = SColor.FromArgb(255, 168, 85, 247);

    // The settings last under the cursor, and the frame they were drawn in
    private static (Guid Stamp, TerrainTab Part, long Frame) s_hovered;

    /// <summary>
    /// The path whose paint or grass settings are under the cursor in an inspector, and which of the two as the tab for it.
    /// Holds as long as <see cref="TerrainEditor.HoveredStamp"/> does.
    /// </summary>
    internal static (Guid Stamp, TerrainTab Part) HoveredPart => Time.FrameCount <= s_hovered.Frame + 1 ? (s_hovered.Stamp, s_hovered.Part) : default;

    /// <summary>The color each kind of stamp goes by in the stack and the scene view.</summary>
    public static SColor ColorOf(TerrainStampBase stamp) => stamp switch
    {
        TerrainSplatStamp => EditorTheme.Amber400,
        TerrainHoleStamp => EditorTheme.Red400,
        TerrainDetailStamp => EditorTheme.Green400,
        TerrainMeshStamp => s_purple,
        TerrainSplineStamp path => path.HeightBlendMode == TerrainStampBlendMode.Min ? EditorTheme.Blue400 : s_cyan,
        _ => s_teal,
    };

    /// <summary>What a stamp does with what lies beneath it, in a word, empty where its kind only does one thing.</summary>
    public static string ModeOf(TerrainStampBase stamp) => stamp switch
    {
        TerrainHeightStamp height => height.BlendMode.ToString(),
        TerrainMeshStamp mesh => mesh.BlendMode.ToString(),
        TerrainSplineStamp { AffectHeight: true } path => path.HeightBlendMode.ToString(),
        TerrainDetailStamp { Mode: TerrainDetailStampMode.ClearAll } => "Clear",
        TerrainDetailStamp detail => detail.Mode.ToString(),
        TerrainHoleStamp { CutHole: false } => "Fill",
        _ => "",
    };

    /// <summary>Whether a stamp changes what the brush of a terrain tab does, and so can hide it.</summary>
    public static bool Covers(TerrainStampBase stamp, TerrainTab tab) => tab switch
    {
        TerrainTab.Height => stamp is TerrainHeightStamp or TerrainMeshStamp or TerrainSplineStamp { AffectHeight: true },
        TerrainTab.Paint => stamp is TerrainSplatStamp or TerrainSplineStamp { PaintLayer: true },
        TerrainTab.Holes => stamp is TerrainHoleStamp,
        TerrainTab.Details => stamp is TerrainDetailStamp or TerrainSplineStamp { ClearDetails: true },
        _ => false,
    };

    /// <summary>Draws a stamp's whole inspector: the terrain it applies to over its controls.</summary>
    public static void DrawInspector(Paper paper, string id, TerrainStampBase stamp)
    {
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;

        TerrainComponent? terrain = TerrainStampCommands.FindTerrain(stamp.GameObject);
        string? noEffect = TerrainStampCommands.WhyNoEffect(stamp);
        if (terrain.IsNotValid() && noEffect != null)
            TerrainEditor.DrawBanner(paper, $"{id}_orphan", font, EditorTheme.Amber400, noEffect, TerrainStampCommands.FindTerrainFor(stamp.GameObject) is { } near && near.IsValid()
                ? () => Origami.Button(paper, $"{id}_place", $"Place Under {near.GameObject.Name}", () =>
                {
                    if (stamp.IsNotValid() || near.IsNotValid()) return;
                    if (PrefabUtility.NeedsBreaking([stamp.GameObject]))
                        PrefabUtility.BreakThenRun([stamp.GameObject], () => { if (stamp.IsValid() && near.IsValid()) TerrainStampCommands.PlaceUnder(stamp, near); });
                    else
                        TerrainStampCommands.PlaceUnder(stamp, near);
                }).Small().Soft().Show()
                : null);

        using (TerrainEditor.Card(paper.Column($"{id}_main")).Enter())
        {
            if (terrain.IsValid())
                DrawHeader(paper, $"{id}_head", font, terrain, stamp, noEffect);
            using (paper.Column($"{id}_content").Width(UnitValue.StretchOne).Height(UnitValue.Auto).Padding(0, 8).Enter())
                DrawControls(paper, $"{id}_ctl", stamp, terrain.IsValid() ? noEffect : null);
        }
    }

    // The terrain the stamp applies to, on the darker fill of the terrain inspector's rail
    private static void DrawHeader(Paper paper, string id, Scribe.FontFile font, TerrainComponent terrain, TerrainStampBase stamp, string? noEffect)
    {
        using (paper.Row(id).Width(UnitValue.StretchOne).Height(38).Padding(12, 6).Gap(7)
            .BackgroundColor(TerrainEditor.RailColor).Enter())
        {
            paper.Box($"{id}_i").Width(14).Height(UnitValue.StretchOne).IsNotInteractable()
                .Icon(paper, EditorIcons.Mountain_I, EditorTheme.AccentText, size: 13f);
            paper.Box($"{id}_t").Width(UnitValue.StretchOne).Height(UnitValue.StretchOne).IsNotInteractable()
                .Text(terrain.GameObject.Name, EditorTheme.FontSemiBold ?? font).TextColor(EditorTheme.Ink500)
                .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft).TextTruncate();
            Origami.Button(paper, $"{id}_sel", "Select Terrain", () =>
            {
                if (terrain.IsNotValid() || stamp.IsNotValid()) return;
                (TerrainEditor.ActiveTab, TerrainEditor.SelectedStamp) = (TerrainTab.Stamps, stamp.Identifier);
                Selection.Select(terrain.GameObject);
            }).Small().Soft().Tooltip("Goes to this stamp in the terrain's stack.").Show();
            DrawDropButton(paper, $"{id}_drop", stamp);
            DrawBakeButton(paper, $"{id}_bake", terrain, stamp, noEffect);
        }
        EditorGUI.Divider(paper, $"{id}_d");
    }

    /// <summary>Draws the button that moves a stamp onto the ground beneath it, nothing where that is not for the whole stamp to do.</summary>
    public static void DrawDropButton(Paper paper, string id, TerrainStampBase stamp)
    {
        if (TerrainStampCommands.CanDropWhole(stamp))
            TerrainEditor.MiniButton(paper, id, EditorIcons.ArrowsDownToLine_I, "Drop to Ground", () => { if (stamp.IsValid()) TerrainStampCommands.SnapToGround(stamp); }, danger: false, enabled: true);
    }

    /// <summary>Draws the button that writes one stamp into the terrain, once confirmed. Off for one with a reason it has no effect.</summary>
    public static void DrawBakeButton(Paper paper, string id, TerrainComponent terrain, TerrainStampBase stamp, string? noEffect)
    {
        string? blocked = noEffect ?? (stamp.EnabledInHierarchy ? null : "Turn this stamp on to bake it.");
        Origami.Button(paper, id, "Bake", () => Origami.Confirm("Bake Stamp?",
            "This writes the stamp into the terrain and removes it. It ends up beneath the stamps that are left, so the ground can change where they overlap. Undo brings it back.",
            () =>
            {
                if (terrain.IsNotValid() || stamp.IsNotValid())
                    return;
                List<TerrainStampBase> bakeable = [];
                terrain.CollectBakeable([stamp], bakeable);
                if (bakeable.Count == 0)
                {
                    ReportNothingBaked();
                    return;
                }
                TerrainStampCommands.RunBreakingDelete(bakeable, () =>
                {
                    if (terrain.IsValid() && stamp.IsValid() && !TerrainStampCommands.Bake(terrain, stamp))
                        ReportNothingBaked();
                });
            })).Small().Soft().Margin(0, UnitValue.Stretch()).Disabled(blocked != null)
            .Tooltip(blocked ?? "Makes the stamp a permanent part of the terrain and removes it.").Show();
    }

    /// <summary>Says why a bake left the terrain as it was.</summary>
    public static void ReportNothingBaked() =>
        Origami.Message("Nothing to Bake", "No stamp that is on changes the terrain. An amber dot in the stack marks the ones that can't, and says why.");

    /// <summary>Says that a bake of every stamp left some of those turned on where they are.</summary>
    public static void ReportPartiallyBaked(int skipped) =>
        Origami.Message("Some Stamps Left Live", $"{skipped} enabled {(skipped == 1 ? "stamp" : "stamps")} could not be baked and stayed in the stack. An amber dot marks each one and says why.");

    /// <summary>Draws every control of a stamp, whichever kind it is, under the reason it has no effect where one is given.</summary>
    public static void DrawControls(Paper paper, string id, TerrainStampBase stamp, string? noEffect)
    {
        if (s_hovered.Stamp == stamp.Identifier)
            s_hovered = default;
        if (noEffect != null && EditorTheme.DefaultFont is { } font)
            TerrainEditor.DrawBanner(paper, $"{id}_why", font, EditorTheme.Amber400, noEffect, null);
        switch (stamp)
        {
            case TerrainHeightStamp height: TerrainHeightStampEditor.DrawControls(paper, id, height); break;
            case TerrainMeshStamp mesh: TerrainMeshStampEditor.DrawControls(paper, id, mesh); break;
            case TerrainSplatStamp splat: TerrainSplatStampEditor.DrawControls(paper, id, splat); break;
            case TerrainHoleStamp hole: TerrainHoleStampEditor.DrawControls(paper, id, hole); break;
            case TerrainDetailStamp detail: TerrainDetailStampEditor.DrawControls(paper, id, detail); break;
            case TerrainSplineStamp path: TerrainSplineStampEditor.DrawControls(paper, id, path); break;
        }
    }

    /// <summary>Says so where a stamp digs deeper than the terrain goes, which leaves it flat or changes nothing at all.</summary>
    public static void DrawDepthNote(Paper paper, string id, TerrainStampBase stamp)
    {
        float lost = TerrainStampCommands.DepthCutOff(stamp);
        if (lost >= 0.05f && EditorTheme.DefaultFont is { } font)
            TerrainEditor.DrawBanner(paper, id, font, EditorTheme.Amber400, $"{lost:0.#} m of this is below the terrain's floor and gets cut flat. Raise the ground or dig less.", null);
    }

    /// <summary>Draws the settings of a path's paint or grass, whose edges the scene view shows while the cursor is over them.</summary>
    public static void DrawPart(Paper paper, string id, TerrainSplineStamp path, TerrainTab part, Action draw)
    {
        using (paper.Column(id).Width(UnitValue.StretchOne).Height(UnitValue.Auto).Enter())
        {
            if (paper.IsParentHovered)
                s_hovered = (path.Identifier, part, Time.FrameCount);
            draw();
        }
    }

    // Whether a stamp is weaker in places than in others, so that how strong it has to be matters
    internal static bool Fades(TerrainSurfaceStamp stamp) => stamp.FalloffShape != TerrainStampFalloff.None && stamp.Falloff > 0f
        || stamp.Image.IsValid() || stamp.Mask.UsesTerrainShape || stamp.Mask.UseNoiseBreakup;

    /// <summary>Draws where a stamp reaches and how it fades, leaving out what does nothing over the whole terrain.</summary>
    public static void DrawFootprintSection(Paper paper, string id, TerrainAreaStamp stamp)
    {
        StampRows rows = new(paper, id, stamp, stamp);
        EditorGUI.SectionHeader(paper, $"{id}_footh", "Footprint & Falloff");
        if (stamp is TerrainSplatStamp splat)
            rows.Toggle("Whole Terrain", nameof(splat.CoverWholeTerrain), splat.CoverWholeTerrain, v => splat.CoverWholeTerrain = v);
        else if (stamp is TerrainDetailStamp detail)
            rows.Toggle("Whole Terrain", nameof(detail.CoverWholeTerrain), detail.CoverWholeTerrain, v => detail.CoverWholeTerrain = v);

        // An image over the whole terrain repeats at the stamp's size
        if (!TerrainStampCommands.IsPlaceless(stamp))
        {
            rows.Scaled("Size X (m)", nameof(stamp.Size), stamp.Size.X, stamp.EffectiveSize.X, v => stamp.Size = new Float2(MathF.Max(v, 0.1f), stamp.Size.Y));
            rows.Scaled("Size Z (m)", nameof(stamp.Size), stamp.Size.Y, stamp.EffectiveSize.Y, v => stamp.Size = new Float2(stamp.Size.X, MathF.Max(v, 0.1f)));
        }
        if (stamp.CoversWholeTerrain)
            return;

        rows.Choice("Falloff Shape", nameof(stamp.FalloffShape), labeled: false, (int)stamp.FalloffShape, v => stamp.FalloffShape = (TerrainStampFalloff)v,
        [
            ("Circle", "Fades out in a circle."),
            ("Box", "Fades in from all four sides."),
            ("None", "Keeps full strength up to the edges."),
        ]);
        if (stamp.FalloffShape != TerrainStampFalloff.None)
        {
            rows.Slider("Falloff", nameof(stamp.Falloff), stamp.Falloff, v => stamp.Falloff = v, 0f, 1f);
            rows.Slider("Falloff Curve", nameof(stamp.FalloffCurve), stamp.FalloffCurve, v => stamp.FalloffCurve = v, TerrainStampBase.MinFalloffCurve, TerrainStampBase.MaxFalloffCurve);
        }
    }

    /// <summary>Draws the image and the filters that limit a surface stamp, each filter's settings only while it is on.</summary>
    public static void DrawMaskSection(Paper paper, string id, TerrainSurfaceStamp stamp)
    {
        StampRows rows = new(paper, id, stamp, stamp);
        EditorGUI.SectionHeader(paper, $"{id}_maskh", "Mask");
        rows.Picker("Image", nameof(stamp.Image), stamp.Image, v => stamp.Image = v);
        if (stamp.Image.IsValid())
            rows.Toggle("Invert Image", nameof(stamp.InvertImage), stamp.InvertImage, v => stamp.InvertImage = v);

        // The setters reach the mask through the stamp, as an undo gives the stamp another one
        TerrainStampMask mask = stamp.Mask;
        StampRows filters = new(paper, $"{id}_mask", stamp, mask);
        filters.Toggle("Height Range", nameof(mask.UseHeightFilter), mask.UseHeightFilter, v =>
        {
            if (v) TerrainStampCommands.FilterByHeight(stamp.Mask, TerrainStampCommands.FindTerrain(stamp.GameObject));
            else stamp.Mask.UseHeightFilter = false;
        });
        if (mask.UseHeightFilter)
        {
            filters.Number("Min Height (m)", nameof(mask.MinHeight), mask.MinHeight, v => stamp.Mask.MinHeight = v);
            filters.Number("Max Height (m)", nameof(mask.MaxHeight), mask.MaxHeight, v => stamp.Mask.MaxHeight = v);
            filters.Number("Height Falloff (m)", nameof(mask.HeightFalloff), mask.HeightFalloff, v => stamp.Mask.HeightFalloff = MathF.Max(v, 0f));
        }
        filters.Toggle("Slope Range", nameof(mask.UseSlopeFilter), mask.UseSlopeFilter, v =>
        {
            if (v) TerrainStampCommands.FilterBySlope(stamp.Mask);
            else stamp.Mask.UseSlopeFilter = false;
        });
        if (mask.UseSlopeFilter)
        {
            filters.Slider("Min Slope (°)", nameof(mask.MinSlope), mask.MinSlope, v => stamp.Mask.MinSlope = v, 0f, 90f);
            filters.Slider("Max Slope (°)", nameof(mask.MaxSlope), mask.MaxSlope, v => stamp.Mask.MaxSlope = v, 0f, 90f);
            filters.Slider("Slope Falloff (°)", nameof(mask.SlopeFalloff), mask.SlopeFalloff, v => stamp.Mask.SlopeFalloff = v, 0f, 45f);
        }
        filters.Toggle("Dips & Bumps", nameof(mask.UseCurvatureFilter), mask.UseCurvatureFilter, v =>
        {
            if (v) TerrainStampCommands.FilterByCurve(stamp.Mask);
            else stamp.Mask.UseCurvatureFilter = false;
        });
        if (mask.UseCurvatureFilter)
        {
            bool? dips = TerrainStampCommands.KeepsToDips(mask);
            float sensitivity = TerrainStampCommands.SensitivityOf(mask);
            EditorGUI.Row(paper, $"{id}_curve", "", () =>
                Origami.ButtonGroup(paper, $"{id}_curve_v", dips switch { true => 0, false => 1, null => -1 },
                    v => TerrainStampCommands.Edit(stamp, "Dips & Bumps", () => TerrainStampCommands.LimitToCurve(stamp.Mask, dips: v == 0, sensitivity)))
                    .Segmented().FullWidth()
                    .Item("Dips", tooltip: "Keeps to valleys, ditches and the foot of slopes.")
                    .Item("Bumps", tooltip: "Keeps to ridges, peaks and the top of slopes.")
                    .Show());
            if (dips is { } keepsToDips)
                EditorGUI.Row(paper, $"{id}_sensitivity", "Sensitivity", () =>
                    Origami.Slider(paper, $"{id}_sensitivity_v", sensitivity, v => TerrainStampCommands.Edit(stamp, "Sensitivity", () => TerrainStampCommands.LimitToCurve(stamp.Mask, keepsToDips, v)), 0f, 1f)
                        .Format("F2").Show(), tooltip: "How gentle a dip or bump can be and still count.");
        }
        filters.Toggle("Noise Breakup", nameof(mask.UseNoiseBreakup), mask.UseNoiseBreakup, v => stamp.Mask.UseNoiseBreakup = v);
        if (mask.UseNoiseBreakup)
        {
            filters.Slider("Amount", nameof(mask.BreakupAmount), mask.BreakupAmount, v => stamp.Mask.BreakupAmount = v, 0f, 1f);
            filters.Slider("Patch Density", nameof(mask.PatchDensity), mask.PatchDensity, v => stamp.Mask.PatchDensity = v, TerrainStampMask.MinPatchDensity, TerrainStampMask.MaxPatchDensity);
            filters.Seed("Seed", nameof(mask.BreakupSeed), mask.BreakupSeed, v => stamp.Mask.BreakupSeed = v);
        }
    }

    /// <summary>Draws the terrain's material layers to pick one from, or its number where there is no terrain to read them from.</summary>
    public static void DrawLayerPicker(Paper paper, string id, TerrainStampBase stamp, string field, int value, Action<int> set)
    {
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;
        if (TerrainStampCommands.FindTerrain(stamp.GameObject) is { Data: { } data } && data.IsValid() && data.LayerCount > 0)
        {
            TerrainEditor.DrawLayerList(paper, id, font, data, Math.Clamp(value, 0, data.LayerCount - 1), i => TerrainStampCommands.Edit(stamp, "Layer", () => set(i)));
            DrawGap(paper, id);
        }
        else
            new StampRows(paper, id, stamp, stamp).Integer("Layer", field, value, v => set(Math.Max(v, 0)));
    }

    /// <summary>Draws the terrain's details to pick one from, or its number where there is no terrain to read them from.</summary>
    public static void DrawDetailPrototypePicker(Paper paper, string id, TerrainDetailStamp stamp)
    {
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;
        if (TerrainStampCommands.FindTerrain(stamp.GameObject) is not { Data: { } data } || data.IsNotValid())
            new StampRows(paper, id, stamp, stamp).Integer("Detail", nameof(stamp.PrototypeIndex), stamp.PrototypeIndex, v => stamp.PrototypeIndex = Math.Max(v, 0));
        else if (data.DetailPrototypes.Count > 0)
        {
            TerrainEditor.DrawDetailGrid(paper, id, font, data, Math.Clamp(stamp.PrototypeIndex, 0, data.DetailPrototypes.Count - 1),
                i => TerrainStampCommands.Edit(stamp, "Detail", () => stamp.PrototypeIndex = i), null);
            DrawGap(paper, id);
        }
    }

    // Keeps the row after a picker off its last line
    private static void DrawGap(Paper paper, string id) => paper.Box($"{id}_gap").Height(Origami.Current.Metrics.SpacingLarge).IsNotInteractable();
}

/// <summary>Draws labeled fields of a stamp, each with the tooltip its field has on the object holding it.</summary>
internal readonly struct StampRows(Paper paper, string id, TerrainStampBase stamp, object holder)
{
    private static readonly ReloadCache<(Type Holder, string Field), string> s_tooltips = new();

    private void Row<T>(string label, string field, Action<T> set, Action<Paper, string, Action<T>> draw, bool showLabel = true)
    {
        (Paper p, string row, Action<T> edit) = (paper, $"{id}_{label}", Editing(label, set));
        EditorGUI.Row(p, row, showLabel ? label : "", () => draw(p, $"{row}_v", edit), tooltip: TooltipOf(field));
    }

    public void Slider(string label, string field, float value, Action<float> set, float min, float max) =>
        // The value's box has room for four digits
        Row(label, field, set, (p, rid, edit) => Origami.Slider(p, rid, value, edit, min, max).Format(max > 10f ? "F1" : "F2").Show());

    public void IntSlider(string label, string field, int value, Action<int> set, int min, int max) =>
        Row(label, field, set, (p, rid, edit) => Origami.IntSlider(p, rid, value, edit, min, max).Show());

    public void Number(string label, string field, float value, Action<float> set) =>
        Row(label, field, set, (p, rid, edit) => Origami.NumericField<float>(p, rid, value, edit).Show());

    /// <summary>A number the object's scale multiplies, followed by what comes of it where the two differ.</summary>
    public void Scaled(string label, string field, float value, float scaled, Action<float> set) =>
        Row(label, field, set, (p, rid, edit) =>
        {
            NumericFieldBuilder<float> number = Origami.NumericField<float>(p, rid, value, edit);
            if (MathF.Abs(scaled - value) > 0.005f)
                number.Suffix($"({scaled:0.#} m after scale)");
            number.Show();
        });

    public void Integer(string label, string field, int value, Action<int> set) =>
        Row(label, field, set, (p, rid, edit) => Origami.NumericField<int>(p, rid, value, edit).Show());

    /// <summary>The number a random pattern goes by, with a die at its end that rolls another.</summary>
    public void Seed(string label, string field, int value, Action<int> set) =>
        Row(label, field, set, (p, rid, edit) =>
        {
            Action? roll = Origami.IsReadOnly ? null : () => { int rolled = Random.Shared.Next(int.MaxValue); edit(rolled == value ? rolled + 1 : rolled); };
            Origami.NumericField<int>(p, rid, value, edit).TrailingIcon(EditorIcons.Dice, roll).Show();
        });

    public void Toggle(string label, string field, bool value, Action<bool> set) =>
        Row(label, field, set, (p, rid, edit) => Origami.Checkbox(p, rid, value, edit).Show());

    public void Picker<T>(string label, string field, T? value, Action<T?> set) where T : Asset =>
        Row(label, field, set, (p, rid, edit) => PropertyGridUtils.DrawField(p, rid, "", typeof(T), value, v => edit(v as T), 0));

    /// <summary>
    /// The values of an enum side by side to pick one from, in the order they are declared, though the last can be left out.
    /// Takes the full width without a label, its name then only being that of the undo step.
    /// </summary>
    public void Choice(string name, string field, bool labeled, int value, Action<int> set, (string Label, string Tooltip)[] items) =>
        Row(name, field, set, (p, rid, edit) =>
        {
            ButtonGroupBuilder group = Origami.ButtonGroup(p, rid, value, edit).Segmented().FullWidth();
            foreach ((string label, string tooltip) in items)
                group.Item(label, tooltip: tooltip);
            group.Show();
        }, showLabel: labeled);

    public string TooltipOf(string field)
    {
        (Type, string) key = (holder.GetType(), field);
        if (s_tooltips.TryGetValue(key, out string known))
            return known;
        string tooltip = holder.GetType().GetField(field)?.GetCustomAttribute<TooltipAttribute>() is { } found ? found.Text : "";
        s_tooltips.Set(key, tooltip);
        return tooltip;
    }

    private Action<T> Editing<T>(string label, Action<T> set)
    {
        TerrainStampBase edited = stamp;
        return v => TerrainStampCommands.Edit(edited, label, () => set(v));
    }
}
