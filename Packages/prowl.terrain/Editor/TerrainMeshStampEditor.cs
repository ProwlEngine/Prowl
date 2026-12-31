// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Editor.GUI;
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
        rows.Choice("Surface", nameof(stamp.Surface), labeled: true, (int)stamp.Surface, v => stamp.Surface = (TerrainMeshSurface)v,
        [
            ("Top", "Follows the highest surface of the mesh, such as for a rock or a ramp."),
            ("Bottom", "Follows the lowest surface of the mesh, such as for the underside of a hull."),
        ]);

        EditorGUI.SectionHeader(paper, $"{id}_blendh", "Blending");
        // A mesh has no shape to scale the ground by, which leaves out Multiply
        rows.Choice("Blend Mode", nameof(stamp.BlendMode), labeled: false, (int)stamp.BlendMode, v => stamp.BlendMode = (TerrainStampBlendMode)v,
        [
            ("Add", "Raises the ground by the mesh, as if its lowest point lay on it."),
            ("Subtract", "Lowers the ground by the mesh, as if its lowest point lay on it."),
            ("Set", "Moves the ground to the mesh."),
            ("Max", "Raises the ground only where the mesh is higher."),
            ("Min", "Lowers the ground only where the mesh is lower."),
        ]);
        rows.Number("Height Offset (m)", nameof(stamp.HeightOffset), stamp.HeightOffset, v => stamp.HeightOffset = v);
        TerrainStampGUI.DrawDepthNote(paper, $"{id}_deep", stamp);
        rows.Slider("Strength", nameof(stamp.Strength), stamp.Strength, v => stamp.Strength = v, 0f, 1f);
        rows.Number("Skirt Width (m)", nameof(stamp.SkirtWidth), stamp.SkirtWidth, v => stamp.SkirtWidth = MathF.Max(v, 0f));
        if (stamp.SkirtWidth > 0.01f)
            rows.Slider("Falloff Curve", nameof(stamp.FalloffCurve), stamp.FalloffCurve, v => stamp.FalloffCurve = v, TerrainStampBase.MinFalloffCurve, TerrainStampBase.MaxFalloffCurve);
    }
}
