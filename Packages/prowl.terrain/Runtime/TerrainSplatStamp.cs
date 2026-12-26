// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

namespace Prowl.Runtime.Terrain;

/// <summary>A <see cref="TerrainSplatStamp"/> at one moment.</summary>
internal readonly record struct SplatEval(StampCoverage Coverage, int Layer, float Strength) : ISurfaceEval, IStampEval<SplatEval>
{
    public StampFootprint Footprint => Coverage.Footprint;
    public CellRect Bounds => Coverage.Footprint.Bounds;
    public SplatEval Over(StampFootprint footprint) => this with { Coverage = Coverage with { Footprint = footprint } };
}

/// <summary>
/// Paints a material layer over the terrain it is placed under without altering the terrain's own paint. Can follow the
/// shape of the ground, such as rock on every cliff, updating as the ground changes.
/// </summary>
[AddComponentMenu("Terrain/Paint Stamp")]
[ComponentIcon("\uf5aa")] // Paint roller
public class TerrainSplatStamp : TerrainSurfaceStamp
{
    [Tooltip("Paints the whole terrain instead of just the area under the stamp. Use the mask to choose where.")]
    public bool CoverWholeTerrain;

    [Tooltip("The material layer to paint.")]
    public int LayerIndex;

    [Tooltip("How strongly the layer covers what is painted beneath it, from not at all to completely.")]
    public float Strength = 1f;

    /// <inheritdoc/>
    public override bool CoversWholeTerrain => CoverWholeTerrain;

    internal override bool Snapshot(in StampGrid grid, StampSet set)
    {
        // A terrain of one layer has nothing to paint over it
        if (grid.Layers < 2 || !TryGetCoverage(grid, out StampCoverage coverage))
            return false;
        set.Splats.Add(new SplatEval(coverage, Math.Clamp(LayerIndex, 0, grid.Layers - 1), Math.Clamp(Strength, 0f, 1f)));
        return true;
    }
}
