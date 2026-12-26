// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Editor.GUI;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Runtime.Terrain;

namespace Prowl.Editor.Inspector;

/// <summary>The inspector controls of a <see cref="TerrainMeshStamp"/>.</summary>
internal static class TerrainMeshStampEditor
{
    /// <summary>Draws every control of a stamp.</summary>
    public static void DrawControls(Paper paper, string id, TerrainMeshStamp stamp)
    {
        StampRows rows = new(paper, id, stamp, stamp);
        EditorGUI.SectionHeader(paper, $"{id}_meshh", "Mesh", first: true);
        rows.Picker("Mesh", nameof(stamp.Mesh), stamp.Mesh, v => stamp.Mesh = v);
        Mesh? resolved = stamp.ResolvedMesh;
        if (stamp.Mesh.IsNotValid() && resolved.IsValid())
            EditorGUI.Note(paper, $"{id}_resolved", $"Using Mesh Renderer's mesh ({resolved.Name})");
        EditorGUI.Row(paper, $"{id}_surface", "Surface", () =>
            Origami.ButtonGroup(paper, $"{id}_surface_v", (int)stamp.Surface, v => TerrainStampCommands.Edit(stamp, "Surface", () => stamp.Surface = (TerrainMeshSurface)v))
                .Segmented().FullWidth()
                .Item("Top", tooltip: "Follows the highest surface of the mesh, such as for a rock or a ramp.")
                .Item("Bottom", tooltip: "Follows the lowest surface of the mesh, such as for the underside of a hull.")
                .Show(), tooltip: rows.TooltipOf(nameof(stamp.Surface)));

        EditorGUI.SectionHeader(paper, $"{id}_blendh", "Blending");
        rows.BlendMode(stamp.BlendMode, v => stamp.BlendMode = v,
        [
            "Raises the ground by the mesh, as if its lowest point lay on it.",
            "Lowers the ground by the mesh, as if its lowest point lay on it.",
            "Moves the ground to the mesh.",
            "Raises the ground only where the mesh is higher.",
            "Lowers the ground only where the mesh is lower.",
        ]);
        rows.Number("Height Offset (m)", nameof(stamp.HeightOffset), stamp.HeightOffset, v => stamp.HeightOffset = v);
        TerrainStampGUI.DrawDepthNote(paper, $"{id}_deep", stamp);
        rows.Slider("Strength", nameof(stamp.Strength), stamp.Strength, v => stamp.Strength = v, 0f, 1f);
        rows.Number("Skirt Width (m)", nameof(stamp.SkirtWidth), stamp.SkirtWidth, v => stamp.SkirtWidth = MathF.Max(v, 0f));
        if (stamp.SkirtWidth > 0.01f)
            rows.Slider("Falloff Curve", nameof(stamp.FalloffCurve), stamp.FalloffCurve, v => stamp.FalloffCurve = v, 0.25f, 4f);
    }
}
