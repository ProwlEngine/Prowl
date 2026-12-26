// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.GUI;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Runtime.Terrain;

namespace Prowl.Editor.Inspector;

/// <summary>The inspector controls of a <see cref="TerrainHeightStamp"/>.</summary>
internal static class TerrainHeightStampEditor
{
    /// <summary>Draws every control of a stamp.</summary>
    public static void DrawControls(Paper paper, string id, TerrainHeightStamp stamp)
    {
        StampRows rows = new(paper, id, stamp, stamp);
        EditorGUI.SectionHeader(paper, $"{id}_srch", "Shape", first: true);
        EditorGUI.EnumRow(paper, $"{id}_src", "Source", stamp.Source,
            v => TerrainStampCommands.Edit(stamp, "Source", () => stamp.Source = v), tooltip: rows.TooltipOf(nameof(stamp.Source)));
        switch (stamp.Source)
        {
            case TerrainStampSource.Texture:
                rows.Texture("Heightmap", nameof(stamp.Heightmap), stamp.Heightmap, v => stamp.Heightmap = v);
                break;
            case TerrainStampSource.Crater:
                rows.Slider("Rim Height", nameof(stamp.RimHeight), stamp.RimHeight, v => stamp.RimHeight = v, 0f, 1f);
                break;
            case TerrainStampSource.Noise:
                rows.Integer("Seed", nameof(stamp.Seed), stamp.Seed, v => stamp.Seed = v);
                rows.Slider("Bumps Across", nameof(stamp.BumpsAcross), stamp.BumpsAcross, v => stamp.BumpsAcross = v, 0.25f, 32f);
                EditorGUI.Row(paper, $"{id}_oct", "Detail Layers", () =>
                    Origami.IntSlider(paper, $"{id}_oct_v", stamp.DetailLayers, v => TerrainStampCommands.Edit(stamp, "Detail Layers", () => stamp.DetailLayers = v), 1, 6).Show(),
                    tooltip: rows.TooltipOf(nameof(stamp.DetailLayers)));
                rows.Slider("Detail Strength", nameof(stamp.DetailStrength), stamp.DetailStrength, v => stamp.DetailStrength = v, 0.1f, 0.9f);
                rows.Toggle("Ridged", nameof(stamp.RidgedNoise), stamp.RidgedNoise, v => stamp.RidgedNoise = v);
                break;
        }
        rows.Toggle("Invert", nameof(stamp.Invert), stamp.Invert, v => stamp.Invert = v);

        EditorGUI.SectionHeader(paper, $"{id}_blendh", "Blending");
        EditorGUI.Row(paper, $"{id}_blend", "", () =>
            Origami.ButtonGroup(paper, $"{id}_blend_v", (int)stamp.BlendMode, v => TerrainStampCommands.Edit(stamp, "Blend Mode", () => stamp.BlendMode = (TerrainStampBlendMode)v))
                .Segmented().FullWidth()
                .Item("Add", tooltip: "Raises the ground by the stamp.")
                .Item("Subtract", tooltip: "Lowers the ground by the stamp.")
                .Item("Set", tooltip: "Moves the ground to the stamp's own height.")
                .Item("Max", tooltip: "Raises the ground only where the stamp is higher.")
                .Item("Min", tooltip: "Lowers the ground only where the stamp is lower.")
                .Item("Multiply", tooltip: "Scales the ground's height by the stamp's shape.")
                .Show());
        // Multiplying only goes by the shape
        if (stamp.BlendMode != TerrainStampBlendMode.Multiply)
        {
            string height = stamp.Source == TerrainStampSource.Crater ? "Depth (m)"
                : stamp.BlendMode is TerrainStampBlendMode.Set or TerrainStampBlendMode.Max or TerrainStampBlendMode.Min ? "Height Above Object (m)"
                : "Height (m)";
            rows.Scaled(height, nameof(stamp.Height), stamp.Height, stamp.EffectiveHeight, v => stamp.Height = v);
            TerrainStampGUI.DrawDepthNote(paper, $"{id}_deep", stamp);
        }
        rows.Slider("Strength", nameof(stamp.Strength), stamp.Strength, v => stamp.Strength = v, 0f, 1f);

        TerrainStampGUI.DrawFootprintSection(paper, id, stamp);
    }
}
