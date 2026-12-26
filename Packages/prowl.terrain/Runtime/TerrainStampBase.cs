// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Runtime.Resources;
using Prowl.Vector;

namespace Prowl.Runtime.Terrain;

/// <summary>Edge blending shape for a terrain stamp.</summary>
public enum TerrainStampFalloff
{
    /// <summary>Fades smoothly in a circle or ellipse inside the footprint.</summary>
    Circular,

    /// <summary>Fades smoothly inward from all four sides of the footprint.</summary>
    Box,

    /// <summary>Applies at full strength right up to the edges of the footprint.</summary>
    None,
}

/// <summary>
/// The terrain stamps are measured against: where its corner stands, the metres between its samples, the samples it has,
/// and how many material layers and detail prototypes they carry.
/// </summary>
internal readonly record struct StampGrid(Float3 Origin, float Spacing, CellRect Cells, int Layers, int Details)
{
    /// <summary>The terrain's samples in a box of its x and z in metres, empty off the terrain.</summary>
    public CellRect CellsOver(Float2 min, Float2 max) => new CellRect(
        (int)MathF.Floor(min.X / Spacing),
        (int)MathF.Floor(min.Y / Spacing),
        (int)MathF.Ceiling(max.X / Spacing),
        (int)MathF.Ceiling(max.Y / Spacing)).Intersect(Cells);
}

/// <summary>A stamp at one moment, in the terrain's own metres. Two that are equal change the ground alike.</summary>
internal interface IStampEval<T> : IEquatable<T>
{
    StampFootprint Footprint { get; }

    /// <summary>The samples the stamp can change.</summary>
    CellRect Bounds { get; }

    /// <summary>The same stamp over another footprint.</summary>
    T Over(StampFootprint footprint);
}

/// <summary>Stamps at one moment by what they change, each in the order they apply.</summary>
internal sealed class StampSet
{
    public readonly List<HeightEval> Heights = [];
    public readonly List<SplatEval> Splats = [];
    public readonly List<HoleEval> Holes = [];
    public readonly List<DetailEval> Details = [];

    public void Clear()
    {
        Heights.Clear();
        Splats.Clear();
        Holes.Clear();
        Details.Clear();
    }
}

/// <summary>Where a stamp reaches and how it fades toward its edge, to evaluate on any thread.</summary>
internal readonly record struct StampFootprint
{
    /// <summary>Whether the stamp covers the terrain whole, its size then only setting how its image repeats.</summary>
    public required bool Everywhere { get; init; }
    public required TerrainStampFalloff FalloffShape { get; init; }
    public required Float2 Center { get; init; }
    public required Float2 HalfSize { get; init; }
    public required float CosYaw { get; init; }
    public required float SinYaw { get; init; }
    public required float Falloff { get; init; }
    public required float FalloffCurve { get; init; }

    /// <summary>The path the footprint follows in place of its center and size, null for one that stands in one place.</summary>
    public SplinePath? Path { get; init; }

    /// <summary>The metres to either side of the path at full strength, before the path's own width scale.</summary>
    public float PathHalfWidth { get; init; }

    /// <summary>The metres past those the footprint fades out over.</summary>
    public float PathFade { get; init; }

    /// <summary>The samples the footprint reaches, empty off the terrain.</summary>
    public required CellRect Bounds { get; init; }

    /// <summary>The metres to either side of a path the footprint reaches where it is widest.</summary>
    public float ReachOf(SplinePath path) => TerrainSplineStamp.GetReach(PathHalfWidth, path.WidestScale, PathFade);

    /// <summary>
    /// Adds the samples the footprint can reach, going along its path rather than taking all of <see cref="Bounds"/>. Leaves
    /// out the stretches another path shares with its own, null for none.
    /// </summary>
    public void AddCells(in StampGrid grid, CellRegion cells, SplinePath? shared)
    {
        if (Path != null)
            Path.AddCells(grid, ReachOf(Path), shared, cells);
        else
            cells.Add(Bounds);
    }

    /// <summary>
    /// Where a point of the terrain lies across the footprint, from -1 to 1 along both of its sides. Along a path it is
    /// how far into the fade the point is, from 0 to 1, and past 1 outside.
    /// </summary>
    public Float2 Locate(float localX, float localZ) => Locate(localX, localZ, out _);

    /// <summary>As the other overload, with the height of the path beside the point, 0 without one.</summary>
    public Float2 Locate(float localX, float localZ, out float pathHeight)
    {
        pathHeight = 0f;
        if (Path != null)
        {
            if (!Path.TryFindNearest(localX, localZ, ReachOf(Path), out SplineHit hit))
                return new Float2(2f, 0f);
            pathHeight = hit.Height;
            float past = hit.Distance - PathHalfWidth * hit.WidthScale;
            return new Float2(past <= 0f ? 0f : PathFade > 1e-4f ? past / PathFade : 2f, 0f);
        }
        float dx = localX - Center.X;
        float dz = localZ - Center.Y;
        return new Float2((dx * CosYaw - dz * SinYaw) / HalfSize.X, (dx * SinYaw + dz * CosYaw) / HalfSize.Y);
    }

    /// <summary>How strongly the stamp applies at a point <see cref="Locate(float, float)"/> gave, 0 to 1 and 0 outside.</summary>
    public float ComputeWeight(Float2 at)
    {
        if (Everywhere)
            return 1f;
        if (MathF.Abs(at.X) > 1f || MathF.Abs(at.Y) > 1f)
            return 0f;
        if (FalloffShape == TerrainStampFalloff.None)
            return 1f;

        float d = FalloffShape == TerrainStampFalloff.Circular
            ? MathF.Sqrt(at.X * at.X + at.Y * at.Y)
            : MathF.Max(MathF.Abs(at.X), MathF.Abs(at.Y));

        return ComputeFade(d, Falloff, FalloffCurve);
    }

    /// <summary>How strongly a stamp applies at a distance from its middle, from 1 there to 0 at its edge.</summary>
    public static float ComputeFade(float distance, float falloff, float curve)
    {
        if (distance >= 1f)
            return 0f;
        if (falloff <= 1e-4f)
            return 1f;

        float smooth = Easing.SmoothStep((1f - distance) / falloff);
        return MathF.Abs(curve - 1f) < 1e-4f ? smooth : MathF.Pow(smooth, curve);
    }
}

/// <summary>
/// Changes part of the terrain it is placed under without altering the terrain's own data. Move, rotate, scale, toggle,
/// reorder or delete stamps in the scene and the ground follows.
/// </summary>
[ExecuteAlways]
public abstract class TerrainStampBase : Component
{
    [Tooltip("Width and depth of the stamp in metres, before the object's scale.")]
    public Float2 Size = new(64f, 64f);

    [Tooltip("Shape used to fade the stamp out toward the edges of its footprint.")]
    public TerrainStampFalloff FalloffShape = TerrainStampFalloff.Circular;

    [Tooltip("How far the fade reaches in from the edge, from a hard edge to a fade all the way to the middle.")]
    public float Falloff = 0.35f;

    [Tooltip("How quickly the edge fades. Higher fades it sooner and keeps the full effect closer to the middle.")]
    public float FalloffCurve = 1f;

    /// <summary>Whether the stamp applies to the whole terrain, wherever it stands.</summary>
    public virtual bool CoversWholeTerrain => false;

    /// <summary>Stamp width and depth in metres after applying the GameObject's scale.</summary>
    public Float2 EffectiveSize
    {
        get
        {
            Float3 scale = Transform.LossyScale;
            return new Float2(
                MathF.Max(MathF.Abs(Size.X * scale.X), 0.1f),
                MathF.Max(MathF.Abs(Size.Y * scale.Z), 0.1f));
        }
    }

    /// <summary>Stamp rotation around world up in radians.</summary>
    public float YawRadians
    {
        get
        {
            Float3 right = Transform.Right;
            float lenSq = right.X * right.X + right.Z * right.Z;
            if (lenSq < 1e-6f)
                return 0f;
            return MathF.Atan2(-right.Z, right.X);
        }
    }

    /// <summary>The image the stamp takes its pattern from, null for one that uses none.</summary>
    internal abstract Texture2D? PatternImage { get; }

    /// <summary>Waits for what the stamp takes its shape from to load.</summary>
    internal virtual void EnsureAssetsLoaded()
    {
        Texture2D? image = PatternImage;
        if (image.IsValid())
            image.Load();
    }

    /// <summary>Adds the stamp as it stands to a set, false when it changes nothing on the terrain.</summary>
    internal abstract bool Snapshot(in StampGrid grid, StampSet set);

    /// <summary>
    /// The stamp's image, false while there is one that cannot be read. A stamp then leaves the ground alone, rather than
    /// applying without its pattern until the image loads.
    /// </summary>
    private protected bool TryGetImage(out StampHeightmap? pixels)
    {
        Texture2D? image = PatternImage;
        pixels = TerrainStampTextures.Get(image);
        return pixels != null || image.IsNotValid();
    }

    /// <summary>The stamp's footprint as it stands on a terrain.</summary>
    private protected StampFootprint ComputeFootprint(in StampGrid grid)
    {
        // Where a stamp over the whole terrain stands only matters to its image, so moving one without changes nothing
        if (CoversWholeTerrain && PatternImage.IsNotValid())
            return s_everywhere with { Bounds = grid.Cells };

        Float3 center = Transform.Position - grid.Origin;
        Float2 half = EffectiveSize * 0.5f;
        (float sin, float cos) = MathF.SinCos(YawRadians);
        return new StampFootprint
        {
            Everywhere = CoversWholeTerrain,
            FalloffShape = FalloffShape,
            Center = new Float2(center.X, center.Z),
            HalfSize = half,
            CosYaw = cos,
            SinYaw = sin,
            Falloff = Math.Clamp(Falloff, 0f, 1f),
            FalloffCurve = Math.Clamp(FalloffCurve, 0.25f, 4f),
            Bounds = CoversWholeTerrain ? grid.Cells : ComputeCellBounds(grid, center, half, sin, cos),
        };
    }

    private protected static readonly StampFootprint s_everywhere = new()
    {
        Everywhere = true,
        FalloffShape = TerrainStampFalloff.None,
        Center = Float2.Zero,
        HalfSize = Float2.One,
        CosYaw = 1f,
        SinYaw = 0f,
        Falloff = 0f,
        FalloffCurve = 1f,
        Bounds = CellRect.Empty,
    };

    private static CellRect ComputeCellBounds(in StampGrid grid, Float3 center, Float2 half, float sin, float cos)
    {
        float reachX = MathF.Abs(cos) * half.X + MathF.Abs(sin) * half.Y;
        float reachZ = MathF.Abs(sin) * half.X + MathF.Abs(cos) * half.Y;
        return grid.CellsOver(new Float2(center.X - reachX, center.Z - reachZ), new Float2(center.X + reachX, center.Z + reachZ));
    }
}
