// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.GUI;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Runtime.Resources;
using Prowl.Runtime.Terrain;

namespace Prowl.Editor.Inspector;

/// <summary>The inspector controls of a <see cref="TerrainHeightStamp"/>.</summary>
internal static class TerrainHeightStampEditor
{
    /// <summary>Draws every control of a stamp.</summary>
    public static void DrawControls(Paper paper, string id, TerrainHeightStamp stamp)
    {
        StampRows rows = new(paper, id, stamp, stamp);
        EditorGUI.SectionHeader(paper, $"{id}_srch", "Source", first: true);
        rows.Choice("Source", nameof(stamp.Source), labeled: false, (int)stamp.Source, v => stamp.Source = (TerrainStampSource)v,
        [
            ("Shape", "Uses a built-in shape, such as a dome or a crater."),
            ("Noise", "Makes random, rolling ground."),
            ("Texture", "Follows a grayscale image, bright areas being high ground."),
        ]);
        switch (stamp.Source)
        {
            case TerrainStampSource.Shape:
                EditorGUI.EnumRow(paper, $"{id}_shp", "Shape", stamp.Shape,
                    v => TerrainStampCommands.Edit(stamp, "Shape", () => stamp.Shape = v), tooltip: rows.TooltipOf(nameof(stamp.Shape)));
                if (stamp.Shape == TerrainStampShape.Crater)
                    rows.Slider("Rim Height", nameof(stamp.RimHeight), stamp.RimHeight, v => stamp.RimHeight = v, 0f, 1f);
                break;
            case TerrainStampSource.Texture:
                rows.Picker("Heightmap", nameof(stamp.Heightmap), stamp.Heightmap, v => stamp.Heightmap = v);
                if (TerrainStampCommands.HeightmapImportWarning(stamp.Heightmap, out bool canFix) is { } warning && EditorTheme.DefaultFont is { } font)
                {
                    Texture2D? map = stamp.Heightmap;
                    TerrainEditor.DrawBanner(paper, $"{id}_hmwarn", font, EditorTheme.Amber400, warning, canFix
                        ? () => Origami.Button(paper, $"{id}_hmfix", "Set as Heightmap", () => TerrainStampCommands.SetAsHeightmap(map)).Primary().Small().Show()
                        : null);
                }
                break;
            case TerrainStampSource.Noise:
                rows.Seed("Seed", nameof(stamp.Seed), stamp.Seed, v => stamp.Seed = v);
                rows.Slider("Bumps Across", nameof(stamp.BumpsAcross), stamp.BumpsAcross, v => stamp.BumpsAcross = v, TerrainHeightStamp.MinBumpsAcross, TerrainHeightStamp.MaxBumpsAcross);
                EditorGUI.Row(paper, $"{id}_oct", "Detail Layers", () =>
                    Origami.IntSlider(paper, $"{id}_oct_v", stamp.DetailLayers, v => TerrainStampCommands.Edit(stamp, "Detail Layers", () => stamp.DetailLayers = v),
                        TerrainHeightStamp.MinDetailLayers, TerrainHeightStamp.MaxDetailLayers).Show(), tooltip: rows.TooltipOf(nameof(stamp.DetailLayers)));
                rows.Slider("Detail Strength", nameof(stamp.DetailStrength), stamp.DetailStrength, v => stamp.DetailStrength = v, TerrainHeightStamp.MinDetailStrength, TerrainHeightStamp.MaxDetailStrength);
                rows.Toggle("Ridged", nameof(stamp.RidgedNoise), stamp.RidgedNoise, v => stamp.RidgedNoise = v);
                break;
        }
        rows.Toggle("Invert", nameof(stamp.Invert), stamp.Invert, v => stamp.Invert = v);

        EditorGUI.SectionHeader(paper, $"{id}_blendh", "Blending");
        rows.Choice("Blend Mode", nameof(stamp.BlendMode), labeled: false, (int)stamp.BlendMode, v => stamp.BlendMode = (TerrainStampBlendMode)v,
        [
            ("Add", "Raises the ground by the stamp."),
            ("Subtract", "Lowers the ground by the stamp."),
            ("Set", "Moves the ground to the stamp's own height."),
            ("Max", "Raises the ground only where the stamp is higher."),
            ("Min", "Lowers the ground only where the stamp is lower."),
            ("Multiply", "Scales the ground's height by the stamp's shape."),
        ]);
        // Multiplying only goes by the shape
        if (stamp.BlendMode != TerrainStampBlendMode.Multiply)
        {
            string height = stamp.Source == TerrainStampSource.Shape && stamp.Shape == TerrainStampShape.Crater ? "Depth (m)"
                : stamp.BlendMode is TerrainStampBlendMode.Set or TerrainStampBlendMode.Max or TerrainStampBlendMode.Min ? "Height Above Object (m)"
                : "Height (m)";
            rows.Scaled(height, nameof(stamp.Height), stamp.Height, stamp.EffectiveHeight, v => stamp.Height = v);
            TerrainStampGUI.DrawDepthNote(paper, $"{id}_deep", stamp);
        }
        rows.Slider("Strength", nameof(stamp.Strength), stamp.Strength, v => stamp.Strength = v, 0f, 1f);

        TerrainStampGUI.DrawFootprintSection(paper, id, stamp);
    }
}
