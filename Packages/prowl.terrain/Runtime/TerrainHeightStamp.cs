// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Runtime.Resources;
using Prowl.Vector;

namespace Prowl.Runtime.Terrain;

/// <summary>Input source used by a <see cref="TerrainHeightStamp"/>.</summary>
public enum TerrainStampSource
{
    /// <summary>A built-in geometric shape chosen by <see cref="TerrainHeightStamp.Shape"/>.</summary>
    Shape,

    /// <summary>Procedural multi-octave terrain noise.</summary>
    Noise,

    /// <summary>A grayscale heightmap texture.</summary>
    Texture,
}

/// <summary>Built-in geometric shape used when a <see cref="TerrainHeightStamp"/> has <see cref="TerrainStampSource.Shape"/>.</summary>
public enum TerrainStampShape
{
    /// <summary>A flat raised or lowered platform shaped by the falloff settings.</summary>
    Plateau,

    /// <summary>A smooth rounded hill.</summary>
    Dome,

    /// <summary>A pointed conical peak.</summary>
    [InspectorName("Peak")] Cone,

    /// <summary>A recessed bowl with an optional raised rim.</summary>
    Crater,

    /// <summary>A pointed peak with four flat sides.</summary>
    Pyramid,

    /// <summary>A straight mountain crest running along the stamp's X axis.</summary>
    Ridge,

    /// <summary>A straight ramp rising along the stamp's X axis, from nothing on one side to full height on the other.</summary>
    Slope,
}

/// <summary>How a <see cref="TerrainHeightStamp"/> combines its heights with the terrain beneath it.</summary>
public enum TerrainStampBlendMode
{
    /// <summary>Raises the terrain by the stamp height.</summary>
    Add,

    /// <summary>Lowers the terrain by the stamp height.</summary>
    Subtract,

    /// <summary>Moves the terrain toward the stamp elevation.</summary>
    Set,

    /// <summary>Raises the terrain only where the stamp sits higher than it.</summary>
    Max,

    /// <summary>Lowers the terrain only where the stamp sits lower than it.</summary>
    Min,

    /// <summary>Scales existing terrain heights by the stamp shape from 0 to 1.</summary>
    Multiply,
}

/// <summary>
/// What a <see cref="TerrainHeightStamp"/>, a <see cref="TerrainSplineStamp"/> or a <see cref="TerrainMeshStamp"/> does to
/// heights at one moment, to evaluate on any thread. A path and a mesh only need what is required: the source and shape left
/// out are a plateau, whose height is added to their own.
/// </summary>
internal readonly record struct HeightEval : IStampEval<HeightEval>
{
    public required StampFootprint Footprint { get; init; }
    public TerrainStampSource Source { get; init; }
    public TerrainStampShape Shape { get; init; }
    public required TerrainStampBlendMode BlendMode { get; init; }

    /// <summary>The height the stamp stands at, in metres above the terrain's base.</summary>
    public required float Elevation { get; init; }
    public required float Height { get; init; }
    public required float Strength { get; init; }
    public bool Invert { get; init; }
    public float RimHeight { get; init; }
    public int Seed { get; init; }
    public float BumpsAcross { get; init; }
    public int DetailLayers { get; init; }
    public float DetailStrength { get; init; }
    public bool RidgedNoise { get; init; }
    public StampHeightmap? Heightmap { get; init; }

    /// <summary>The mesh whose heights and outline stand in for the footprint's shape and fade, null for none.</summary>
    public MeshProjection? Mesh { get; init; }

    public HeightEval Over(StampFootprint footprint) => this with { Footprint = footprint };

    /// <summary>Evaluates this stamp at terrain-local coordinates <paramref name="localX"/> and <paramref name="localZ"/>.</summary>
    public float Apply(float terrainHeight, float localX, float localZ)
    {
        if (Mesh != null)
        {
            Mesh.Sample(localX, localZ, out float projected, out float cover);
            cover *= Strength;
            // Added to the ground, the lowest point of the mesh lies on it
            return cover <= 0f ? terrainHeight : Blend(terrainHeight, cover, shape: 1f, projected - Mesh.MinY + Height, Elevation + projected + Height);
        }

        Float2 at = Footprint.Locate(localX, localZ, out float pathHeight);
        float weight = Footprint.ComputeWeight(at) * Strength;
        if (weight <= 0f)
            return terrainHeight;

        float shape = ShapeAt(at);
        float lift = shape * Height;
        return Blend(terrainHeight, weight, shape, lift, Elevation + pathHeight + lift);
    }

    // The ground with some of the stamp over it, which raises it by a lift, brings it to a target or scales it by a shape
    private float Blend(float terrainHeight, float weight, float shape, float lift, float target) => BlendMode switch
    {
        TerrainStampBlendMode.Add => terrainHeight + lift * weight,
        TerrainStampBlendMode.Subtract => terrainHeight - lift * weight,
        TerrainStampBlendMode.Set => terrainHeight + (target - terrainHeight) * weight,
        TerrainStampBlendMode.Max => terrainHeight + MathF.Max(target - terrainHeight, 0f) * weight,
        TerrainStampBlendMode.Min => terrainHeight + MathF.Min(target - terrainHeight, 0f) * weight,
        TerrainStampBlendMode.Multiply => terrainHeight * (1f + (shape - 1f) * weight),
        _ => terrainHeight,
    };

    /// <summary>What <see cref="Height"/> is multiplied by at a point of the footprint, below 0 where the shape is sunken.</summary>
    public float ShapeAt(Float2 at)
    {
        float shape = SampleShape(at.X, at.Y);
        if (!Invert)
            return shape;
        return Source == TerrainStampSource.Shape && Shape == TerrainStampShape.Crater ? -shape : 1f - shape;
    }

    private float SampleShape(float nx, float nz) => Source switch
    {
        TerrainStampSource.Shape => SampleBuiltInShape(nx, nz),
        TerrainStampSource.Noise => TerrainStampNoise.Fractal((nx * 0.5f + 0.5f) * BumpsAcross, (nz * 0.5f + 0.5f) * BumpsAcross, Seed, DetailLayers, DetailStrength, RidgedNoise),
        TerrainStampSource.Texture => Heightmap != null ? Heightmap.Sample(nx * 0.5f + 0.5f, nz * 0.5f + 0.5f) : 0f,
        _ => 0f,
    };

    private float SampleBuiltInShape(float nx, float nz)
    {
        switch (Shape)
        {
            case TerrainStampShape.Plateau:
                return 1f;

            case TerrainStampShape.Dome:
            {
                float r = MathF.Min(MathF.Sqrt(nx * nx + nz * nz), 1f);
                return 0.5f * (1f + MathF.Cos(r * MathF.PI));
            }

            case TerrainStampShape.Cone:
            {
                float r = MathF.Min(MathF.Sqrt(nx * nx + nz * nz), 1f);
                return 1f - r;
            }

            case TerrainStampShape.Crater:
            {
                float r = MathF.Min(MathF.Sqrt(nx * nx + nz * nz), 1f);
                float bowl = 0f;
                if (r < 0.7f)
                {
                    float u = r / 0.7f;
                    bowl = -1f + u * u;
                }
                float rim = 0f;
                if (r > 0.55f && r < 1f)
                {
                    float u = (r - 0.55f) / 0.45f;
                    float hump = MathF.Sin(u * MathF.PI);
                    rim = hump * hump * RimHeight;
                }
                return bowl + rim;
            }

            case TerrainStampShape.Pyramid:
                return 1f - MathF.Min(MathF.Max(MathF.Abs(nx), MathF.Abs(nz)), 1f);

            case TerrainStampShape.Ridge:
                return 1f - MathF.Min(MathF.Abs(nz), 1f);

            case TerrainStampShape.Slope:
                return Math.Clamp(nx * 0.5f + 0.5f, 0f, 1f);

            default:
                return 0f;
        }
    }
}

/// <summary>
/// Non-destructive height modifier placed under a <see cref="TerrainComponent"/>. Move, rotate, scale, toggle, reorder,
/// or delete stamps in the scene without altering the underlying terrain asset.
/// </summary>
[AddComponentMenu("Terrain/Height Stamp")]
[ComponentIcon("\uf5bf")] // Stamp
public class TerrainHeightStamp : TerrainAreaStamp
{
    /// <summary>The lowest <see cref="BumpsAcross"/> that makes a difference.</summary>
    public const float MinBumpsAcross = 0.25f;

    /// <summary>The highest <see cref="BumpsAcross"/> that makes a difference.</summary>
    public const float MaxBumpsAcross = 32f;

    /// <summary>The fewest <see cref="DetailLayers"/> the noise can have.</summary>
    public const int MinDetailLayers = 1;

    /// <summary>The most <see cref="DetailLayers"/> the noise can have.</summary>
    public const int MaxDetailLayers = 6;

    /// <summary>The lowest <see cref="DetailStrength"/> that makes a difference.</summary>
    public const float MinDetailStrength = 0.1f;

    /// <summary>The highest <see cref="DetailStrength"/> that makes a difference.</summary>
    public const float MaxDetailStrength = 0.9f;

    [Tooltip("Where this stamp gets its form: a built-in shape, random noise or an image.")]
    public TerrainStampSource Source = TerrainStampSource.Shape;

    [Tooltip("The built-in shape that defines this stamp's silhouette when Source is Shape.")]
    public TerrainStampShape Shape = TerrainStampShape.Dome;

    [Tooltip("How this stamp combines its heights with the terrain underneath it.")]
    public TerrainStampBlendMode BlendMode = TerrainStampBlendMode.Add;

    [Tooltip("Grayscale image whose bright areas are high ground, used when Source is Texture.")]
    public Texture2D? Heightmap;

    [Tooltip("How tall the stamp is in metres, before the object's scale. Set, Max and Min measure it up from the object.")]
    public float Height = 20f;

    [Tooltip("How strongly this stamp changes the terrain, from no effect to full strength.")]
    public float Strength = 1f;

    [Tooltip("Flips the stamp height profile upside down.")]
    public bool Invert;

    [Tooltip("Height of the raised ridge around a crater relative to its depth.")]
    public float RimHeight = 0.25f;

    [Tooltip("Picks a different random pattern for the noise.")]
    public int Seed = 1337;

    [Tooltip("How many bumps the noise fits across the stamp.")]
    public float BumpsAcross = 3f;

    [Tooltip("How many layers of finer detail the noise adds.")]
    public int DetailLayers = 4;

    [Tooltip("How strongly the finer layers show in the noise.")]
    public float DetailStrength = 0.5f;

    [Tooltip("Turns soft noise hills into sharp ridges and crests.")]
    public bool RidgedNoise;

    /// <summary>Stamp height in metres after applying the GameObject's vertical scale.</summary>
    public float EffectiveHeight => Height * Transform.LossyScale.Y;

    /// <summary>How many metres the middle of the stamp's shape stands above what it is measured from, below 0 for a bowl.</summary>
    public float GetMiddleHeight()
    {
        TryGetImage(out StampHeightmap? heightmap);
        return Evaluate(s_everywhere, 0f, heightmap).ShapeAt(Float2.Zero) * EffectiveHeight;
    }

    internal override Texture2D? PatternImage => Source == TerrainStampSource.Texture ? Heightmap : null;

    internal override bool Snapshot(in StampGrid grid, StampSet set)
    {
        // Unlike a mask, a missing heightmap leaves the stamp without a shape
        StampFootprint footprint = ComputeFootprint(grid);
        if (!TryGetImage(out StampHeightmap? heightmap) || Source == TerrainStampSource.Texture && heightmap == null || footprint.Bounds.IsEmpty)
            return false;

        set.Heights.Add(Evaluate(footprint, Transform.Position.Y - grid.Origin.Y, heightmap));
        return true;
    }

    private HeightEval Evaluate(StampFootprint footprint, float elevation, StampHeightmap? heightmap) => new()
    {
        Footprint = footprint,
        Source = Source,
        Shape = Shape,
        BlendMode = BlendMode,
        Elevation = elevation,
        Height = EffectiveHeight,
        Strength = Math.Clamp(Strength, 0f, 1f),
        Invert = Invert,
        RimHeight = Math.Clamp(RimHeight, 0f, 1f),
        Seed = Seed,
        BumpsAcross = Math.Clamp(BumpsAcross, MinBumpsAcross, MaxBumpsAcross),
        DetailLayers = Math.Clamp(DetailLayers, MinDetailLayers, MaxDetailLayers),
        DetailStrength = Math.Clamp(DetailStrength, MinDetailStrength, MaxDetailStrength),
        RidgedNoise = RidgedNoise,
        Heightmap = heightmap,
    };
}
