// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

namespace Prowl.Runtime.Terrain;

/// <summary>How a <see cref="TerrainDetailStamp"/> changes the grass and details beneath it.</summary>
public enum TerrainDetailStampMode
{
    /// <summary>Grows more of the detail.</summary>
    Add,

    /// <summary>Thins the detail out.</summary>
    Subtract,

    /// <summary>Brings the detail to the stamp's own density.</summary>
    Set,

    /// <summary>Clears every kind of detail away.</summary>
    ClearAll,
}

/// <summary>A <see cref="TerrainDetailStamp"/> at one moment, its layer -1 when it grows on any.</summary>
internal readonly record struct DetailEval(StampCoverage Coverage, TerrainDetailStampMode Mode, int Prototype, float Density, float Strength, int RequiredLayer)
    : ISurfaceEval, IStampEval<DetailEval>
{
    public StampFootprint Footprint => Coverage.Footprint;
    public CellRect Bounds => Coverage.Footprint.Bounds;
    public DetailEval Over(StampFootprint footprint) => this with { Coverage = Coverage with { Footprint = footprint } };
}

/// <summary>
/// Grows, thins or clears grass and details on the terrain it is placed under without altering the terrain's own. Can
/// follow the shape and paint of the ground, such as grass on every level meadow, updating as they change.
/// </summary>
[AddComponentMenu("Terrain/Detail Stamp")]
[ComponentIcon("\uf4d8")] // Seedling
public class TerrainDetailStamp : TerrainSurfaceStamp
{
    [Tooltip("Applies to the whole terrain instead of just the area under the stamp. Use the mask to choose where.")]
    public bool CoverWholeTerrain;

    [Tooltip("Whether the stamp grows more, thins out, sets how much there is, or clears everything.")]
    public TerrainDetailStampMode Mode = TerrainDetailStampMode.Set;

    [Tooltip("Which grass or detail to change.")]
    public int PrototypeIndex;

    [Tooltip("How thickly the detail grows, or how much of it is added or taken away.")]
    public float Density = 1f;

    [Tooltip("How strongly the stamp changes what already grows there, from not at all to completely.")]
    public float Strength = 1f;

    [Tooltip("Only changes details where one material layer is painted.")]
    public bool OnlyOnLayer;

    [Tooltip("The material layer that has to be painted there.")]
    public int RequiredLayerIndex;

    /// <inheritdoc/>
    public override bool CoversWholeTerrain => CoverWholeTerrain;

    internal override bool Snapshot(in StampGrid grid, StampSet set)
    {
        if (grid.Details < 1 || !TryGetCoverage(grid, out StampCoverage coverage))
            return false;
        set.Details.Add(new DetailEval(coverage, Mode, Math.Clamp(PrototypeIndex, 0, grid.Details - 1), Math.Clamp(Density, 0f, 1f),
            Math.Clamp(Strength, 0f, 1f), OnlyOnLayer ? Math.Clamp(RequiredLayerIndex, 0, grid.Layers - 1) : -1));
        return true;
    }
}
