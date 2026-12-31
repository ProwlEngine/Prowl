// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.GUI;
using Prowl.PaperUI;
using Prowl.Runtime.Terrain;

namespace Prowl.Editor.Inspector;

/// <summary>The inspector controls of a <see cref="TerrainSplatStamp"/>.</summary>
internal static class TerrainSplatStampEditor
{
    /// <summary>Draws every control of a stamp.</summary>
    public static void DrawControls(Paper paper, string id, TerrainSplatStamp stamp)
    {
        EditorGUI.SectionHeader(paper, $"{id}_layerh", "Layer", first: true);
        TerrainStampGUI.DrawLayerPicker(paper, $"{id}_layer", stamp, nameof(stamp.LayerIndex), stamp.LayerIndex, v => stamp.LayerIndex = v);
        new StampRows(paper, id, stamp, stamp).Slider("Strength", nameof(stamp.Strength), stamp.Strength, v => stamp.Strength = v, 0f, 1f);
        TerrainStampGUI.DrawFootprintSection(paper, id, stamp);
        TerrainStampGUI.DrawMaskSection(paper, id, stamp);
    }
}
