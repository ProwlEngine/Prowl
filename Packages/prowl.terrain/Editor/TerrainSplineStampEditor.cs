// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Globalization;

using Prowl.Editor.GUI;
using Prowl.Editor.GUI.SceneView.Editors;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Runtime;
using Prowl.Runtime.Terrain;
using Prowl.Vector;

namespace Prowl.Editor.Inspector;

/// <summary>The inspector controls of a <see cref="TerrainSplineStamp"/>.</summary>
internal static class TerrainSplineStampEditor
{
    // Only read for the tooltips of its fields, as a path can be without points
    private static readonly TerrainSplinePoint s_anyPoint = new();

    /// <summary>Draws every control of a stamp.</summary>
    public static void DrawControls(Paper paper, string id, TerrainSplineStamp stamp)
    {
        StampRows rows = new(paper, id, stamp, stamp);
        EditorGUI.SectionHeader(paper, $"{id}_pathh", "Path", first: true);
        rows.Toggle("Loop", nameof(stamp.Loop), stamp.Loop, v => stamp.Loop = v);
        EditorGUI.Row(paper, $"{id}_smooth", "Smoothness", () =>
            Origami.IntSlider(paper, $"{id}_smooth_v", stamp.Smoothness, v => TerrainStampCommands.Edit(stamp, "Smoothness", () => stamp.Smoothness = v), 2, 64).Show(),
            tooltip: rows.TooltipOf(nameof(stamp.Smoothness)));
        DrawPathActions(paper, $"{id}_act", stamp);
        EditorGUI.Note(paper, $"{id}_keys", "Drag a point to move it. Shift+click the ground to add one. Delete removes the picked point. Escape lets go of it.");

        EditorGUI.SectionHeader(paper, $"{id}_heighth", "Height Shaping");
        rows.Toggle("Affect Height", nameof(stamp.AffectHeight), stamp.AffectHeight, v => stamp.AffectHeight = v);
        if (stamp.AffectHeight)
        {
            // Multiply, the last mode, needs a shape to scale the ground by, which a path has none of
            EditorGUI.Row(paper, $"{id}_blend", "", () =>
                Origami.ButtonGroup(paper, $"{id}_blend_v", (int)stamp.HeightBlendMode, v => TerrainStampCommands.Edit(stamp, "Blend Mode", () => stamp.HeightBlendMode = (TerrainStampBlendMode)v))
                    .Segmented().FullWidth()
                    .Item("Add", tooltip: "Raises the ground by the height offset, wherever the points are.")
                    .Item("Subtract", tooltip: "Lowers the ground by the height offset, wherever the points are.")
                    .Item("Set", tooltip: "Moves the ground to the height of the path.")
                    .Item("Max", tooltip: "Raises the ground only where the path is higher, such as for a dam.")
                    .Item("Min", tooltip: "Lowers the ground only where the path is lower, such as for a river.")
                    .Show());
            rows.Number("Width (m)", nameof(stamp.Width), stamp.Width, v => stamp.Width = MathF.Max(v, 0f));
            rows.Number("Bank Falloff (m)", nameof(stamp.BankFalloff), stamp.BankFalloff, v => stamp.BankFalloff = MathF.Max(v, 0f));
            rows.Slider("Falloff Curve", nameof(stamp.FalloffCurve), stamp.FalloffCurve, v => stamp.FalloffCurve = v, 0.25f, 4f);
            rows.Number("Height Offset (m)", nameof(stamp.HeightOffset), stamp.HeightOffset, v => stamp.HeightOffset = v);
            TerrainStampGUI.DrawDepthNote(paper, $"{id}_deep", stamp);
            rows.Slider("Strength", nameof(stamp.Strength), stamp.Strength, v => stamp.Strength = v, 0f, 1f);
        }

        TerrainStampGUI.DrawPart(paper, $"{id}_paint", stamp, TerrainTab.Paint, () =>
        {
            EditorGUI.SectionHeader(paper, $"{id}_painth", "Paint");
            rows.Toggle("Paint Layer", nameof(stamp.PaintLayer), stamp.PaintLayer, v => stamp.PaintLayer = v);
            if (!stamp.PaintLayer) return;
            TerrainStampGUI.DrawLayerPicker(paper, $"{id}_layer", stamp, nameof(stamp.LayerIndex), stamp.LayerIndex, v => stamp.LayerIndex = v);
            rows.Number("Paint Width (m)", nameof(stamp.PaintWidth), stamp.PaintWidth, v => stamp.PaintWidth = MathF.Max(v, 0f));
            rows.Number("Paint Falloff (m)", nameof(stamp.PaintFalloff), stamp.PaintFalloff, v => stamp.PaintFalloff = MathF.Max(v, 0f));
            rows.Slider("Paint Strength", nameof(stamp.PaintStrength), stamp.PaintStrength, v => stamp.PaintStrength = v, 0f, 1f);
        });

        TerrainStampGUI.DrawPart(paper, $"{id}_clear", stamp, TerrainTab.Details, () =>
        {
            EditorGUI.SectionHeader(paper, $"{id}_clearh", "Grass");
            rows.Toggle("Clear Details", nameof(stamp.ClearDetails), stamp.ClearDetails, v => stamp.ClearDetails = v);
            if (!stamp.ClearDetails) return;
            rows.Number("Clear Width (m)", nameof(stamp.ClearDetailsWidth), stamp.ClearDetailsWidth, v => stamp.ClearDetailsWidth = MathF.Max(v, 0f));
            rows.Number("Clear Falloff (m)", nameof(stamp.ClearDetailsFalloff), stamp.ClearDetailsFalloff, v => stamp.ClearDetailsFalloff = MathF.Max(v, 0f));
        });

        DrawPoints(paper, $"{id}_points", stamp);
    }

    private static void DrawPathActions(Paper paper, string id, TerrainSplineStamp stamp)
    {
        using (paper.Row(id).Width(UnitValue.StretchOne).Height(UnitValue.Auto).Padding(Origami.Current.Metrics.PaddingLarge, 0).Gap(6).Enter())
        {
            Origami.Button(paper, $"{id}_add", "Add Point", () => { if (stamp.IsValid()) TerrainSplineSceneEditor.Pick(stamp, TerrainStampCommands.AddPoint(stamp)); })
                .Small().FullWidth().Soft().Tooltip("Carries the path on by another point.").Show();
            Origami.Button(paper, $"{id}_snap", "Drop Points to Ground", () => { if (stamp.IsValid()) TerrainStampCommands.SnapToGround(stamp); })
                .Small().FullWidth().Soft().Disabled(TerrainStampCommands.FindTerrain(stamp.GameObject).IsNotValid())
                .Tooltip("Puts every point on the ground the path runs over.").Show();
            Origami.Button(paper, $"{id}_rev", "Reverse Order", () => { if (stamp.IsValid()) TerrainStampCommands.ReverseOrder(stamp); })
                .Small().FullWidth().Soft().Tooltip("Makes the path run from its end to its start.").Show();
        }
    }

    // Where the picked point is over a row for each: pick it, set how wide the path is there, or remove it
    private static void DrawPoints(Paper paper, string id, TerrainSplineStamp stamp)
    {
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;
        EditorGUI.SectionHeader(paper, $"{id}_h", $"Control Points ({stamp.Points.Count})");
        StampRows tooltips = new(paper, id, stamp, s_anyPoint);
        string widthTooltip = tooltips.TooltipOf(nameof(TerrainSplinePoint.WidthScale));
        int picked = TerrainSplineSceneEditor.PickedPoint(stamp);
        if (picked >= 0)
            EditorGUI.Row(paper, $"{id}_place", $"Point {picked + 1}", () =>
                Origami.Float3Field(paper, $"{id}_place{picked}", stamp.Points[picked].LocalPosition, v => EditPoint(stamp, picked, "Move Path Point", p => p.LocalPosition = v)).Show(),
                tooltip: tooltips.TooltipOf(nameof(TerrainSplinePoint.LocalPosition)));
        using (paper.Column($"{id}_rows").Width(UnitValue.StretchOne).Height(UnitValue.Auto).Padding(8, 0).Gap(2).Enter())
        {
            for (int i = 0; i < stamp.Points.Count; i++)
            {
                int index = i;
                TerrainSplinePoint point = stamp.Points[i];
                Float3 at = point.LocalPosition;
                using (TerrainEditor.ListRow(paper, $"{id}_{i}", picked == i, () => TerrainSplineSceneEditor.Pick(stamp, index)))
                {
                    bool showsRemove = picked == i || paper.IsParentHovered;
                    paper.Box($"{id}_{i}_i").Width(18).Height(UnitValue.StretchOne).IsNotInteractable()
                        .Text((i + 1).ToString(CultureInfo.CurrentCulture), EditorTheme.FontMono ?? font).TextColor(picked == i ? EditorTheme.Ink400 : EditorTheme.InkDim)
                        .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft);
                    paper.Box($"{id}_{i}_at").Width(UnitValue.StretchOne).Height(UnitValue.StretchOne).IsNotInteractable()
                        .Text($"{at.X:0.#}, {at.Y:0.#}, {at.Z:0.#}", font).TextColor(picked == i ? EditorTheme.Ink500 : EditorTheme.Ink400)
                        .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft).TextTruncate();

                    // A click here would otherwise reach the row too
                    using (paper.Row($"{id}_{i}_a").Width(UnitValue.Auto).Height(UnitValue.StretchOne).Gap(6).StopEventPropagation().Tooltip(widthTooltip).Enter())
                    {
                        paper.Box($"{id}_{i}_wl").Width(UnitValue.Auto).Height(UnitValue.StretchOne).IsNotInteractable()
                            .Text("Width ×", font).TextColor(EditorTheme.Ink400).FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleRight);
                        using (paper.Row($"{id}_{i}_wc").Width(120).Height(20).Margin(0, UnitValue.Stretch()).Enter())
                            Origami.Slider(paper, $"{id}_{i}_w", point.WidthScale, v => EditPoint(stamp, index, "Path Point Width", p => p.WidthScale = v), 0f, 4f)
                                .Format("F2").Show();
                        if (showsRemove)
                            TerrainEditor.MiniButton(paper, $"{id}_{i}_del", EditorIcons.Trash_I, stamp.Points.Count > 2 ? "Remove" : "A path needs at least two points",
                                () => { if (stamp.IsValid() && index < stamp.Points.Count) TerrainStampCommands.RemovePoint(stamp, index); }, danger: true, enabled: stamp.Points.Count > 2);
                        else
                            paper.Box($"{id}_{i}_nodel").Width(20).IsNotInteractable();
                    }
                }
            }
        }
    }

    // Reached through the stamp, as an undo gives it other points
    private static void EditPoint(TerrainSplineStamp stamp, int index, string name, Action<TerrainSplinePoint> change)
    {
        if (stamp.IsValid() && index < stamp.Points.Count)
            TerrainStampCommands.Edit(stamp, name, () => change(stamp.Points[index]));
    }
}
