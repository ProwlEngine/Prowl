// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.GUI;
using Prowl.PaperUI;
using Prowl.Runtime.Terrain;

namespace Prowl.Editor.Inspector;

/// <summary>The inspector controls of a <see cref="TerrainHoleStamp"/>.</summary>
internal static class TerrainHoleStampEditor
{
    /// <summary>Draws every control of a stamp.</summary>
    public static void DrawControls(Paper paper, string id, TerrainHoleStamp stamp)
    {
        StampRows rows = new(paper, id, stamp, stamp);
        EditorGUI.SectionHeader(paper, $"{id}_holeh", "Hole", first: true);
        rows.Toggle("Cut Hole", nameof(stamp.CutHole), stamp.CutHole, v => stamp.CutHole = v);
        if (TerrainStampGUI.Fades(stamp))
            rows.Slider("Edge Cutoff", nameof(stamp.EdgeCutoff), stamp.EdgeCutoff, v => stamp.EdgeCutoff = v, 0f, 1f);
        TerrainStampGUI.DrawFootprintSection(paper, id, stamp);
        TerrainStampGUI.DrawMaskSection(paper, id, stamp);
    }
}
