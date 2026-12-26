// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;


namespace Prowl.Runtime.Terrain;

/// <summary>A <see cref="TerrainHoleStamp"/> at one moment.</summary>
internal readonly record struct HoleEval(StampCoverage Coverage, bool Cut, float EdgeCutoff) : ISurfaceEval, IStampEval<HoleEval>
{
    public StampFootprint Footprint => Coverage.Footprint;
    public CellRect Bounds => Coverage.Footprint.Bounds;
    public HoleEval Over(StampFootprint footprint) => this with { Coverage = Coverage with { Footprint = footprint } };
}

/// <summary>
/// Cuts holes in the terrain it is placed under, such as a cave mouth, or fills holes back in, without altering the
/// terrain's own holes. Physics and navigation follow.
/// </summary>
[AddComponentMenu("Terrain/Hole Stamp")]
[ComponentIcon("\uf057")] // Circle xmark
public class TerrainHoleStamp : TerrainSurfaceStamp
{
    [Tooltip("Cuts the ground away. When off, fills existing holes back in instead. Holes are cut in whole squares of the terrain's heightmap, so a higher Heightmap setting gives them a smoother edge.")]
    public bool CutHole = true;

    [Tooltip("How strong the stamp has to be at a spot to change it. Higher shrinks the hole where the stamp fades out.")]
    public float EdgeCutoff = 0.5f;

    /// <summary>How much of its size the stamp cuts out before its image and mask, from 0 for nothing to 1 for all of it.</summary>
    public float GetCutScale()
    {
        if (FalloffShape == TerrainStampFalloff.None)
            return 1f;
        float inside = 0f, outside = 1f;
        for (int i = 0; i < 16; i++)
        {
            float middle = (inside + outside) * 0.5f;
            if (StampFootprint.ComputeFade(middle, Math.Clamp(Falloff, 0f, 1f), Math.Clamp(FalloffCurve, 0.25f, 4f)) >= Math.Clamp(EdgeCutoff, 0f, 1f))
                inside = middle;
            else
                outside = middle;
        }
        return inside;
    }

    internal override bool Snapshot(in StampGrid grid, StampSet set)
    {
        if (!TryGetCoverage(grid, out StampCoverage coverage))
            return false;
        set.Holes.Add(new HoleEval(coverage, CutHole, Math.Clamp(EdgeCutoff, 0f, 1f)));
        return true;
    }
}
