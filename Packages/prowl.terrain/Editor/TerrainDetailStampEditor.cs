// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.GUI;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Runtime.Terrain;

namespace Prowl.Editor.Inspector;

/// <summary>The inspector controls of a <see cref="TerrainDetailStamp"/>.</summary>
internal static class TerrainDetailStampEditor
{
    /// <summary>Draws every control of a stamp.</summary>
    public static void DrawControls(Paper paper, string id, TerrainDetailStamp stamp)
    {
        StampRows rows = new(paper, id, stamp, stamp);
        EditorGUI.SectionHeader(paper, $"{id}_detailh", "Detail", first: true);
        EditorGUI.Row(paper, $"{id}_mode", "", () =>
            Origami.ButtonGroup(paper, $"{id}_mode_v", (int)stamp.Mode, v => TerrainStampCommands.Edit(stamp, "Mode", () => stamp.Mode = (TerrainDetailStampMode)v))
                .Segmented().FullWidth()
                .Item("Add", tooltip: "Grows more of the detail.")
                .Item("Subtract", tooltip: "Thins the detail out.")
                .Item("Set", tooltip: "Brings the detail to the stamp's own density.")
                .Item("Clear", tooltip: "Clears every kind of detail away.")
                .Show());
        if (stamp.Mode != TerrainDetailStampMode.ClearAll)
        {
            TerrainStampGUI.DrawDetailPrototypePicker(paper, $"{id}_proto", stamp);
            // When adding or taking away it does the same as Strength, and only shows where it holds that back
            if (stamp.Mode == TerrainDetailStampMode.Set || stamp.Density < 1f)
                rows.Slider("Density", nameof(stamp.Density), stamp.Density, v => stamp.Density = v, 0f, 1f);
        }
        rows.Slider("Strength", nameof(stamp.Strength), stamp.Strength, v => stamp.Strength = v, 0f, 1f);
        rows.Toggle("Only on Layer", nameof(stamp.OnlyOnLayer), stamp.OnlyOnLayer, v => stamp.OnlyOnLayer = v);
        if (stamp.OnlyOnLayer)
            TerrainStampGUI.DrawLayerPicker(paper, $"{id}_layer", stamp, nameof(stamp.RequiredLayerIndex), stamp.RequiredLayerIndex, v => stamp.RequiredLayerIndex = v);
        TerrainStampGUI.DrawFootprintSection(paper, id, stamp);
        TerrainStampGUI.DrawMaskSection(paper, id, stamp);
    }
}
