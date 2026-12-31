// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Vector;

namespace Prowl.Runtime.Terrain;

/// <summary>A stamp that changes the terrain within a box or an ellipse around its object, fading out toward the edge.</summary>
public abstract class TerrainAreaStamp : TerrainStampBase
{
    [Tooltip("Width and depth of the stamp in metres, before the object's scale.")]
    public Float2 Size = new(64f, 64f);

    [Tooltip("Shape used to fade the stamp out toward the edges of its footprint.")]
    public TerrainStampFalloff FalloffShape = TerrainStampFalloff.Circular;

    [Tooltip("How far the fade reaches in from the edge, from a hard edge to a fade all the way to the middle.")]
    public float Falloff = 0.35f;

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

    /// <summary>The stamp's footprint as it stands on a terrain.</summary>
    private protected StampFootprint ComputeFootprint(in StampGrid grid)
    {
        // Where a stamp over the whole terrain stands only matters to its image, so moving one without changes nothing
        if (CoversWholeTerrain && PatternImage.IsNotValid())
            return s_everywhere with { Bounds = grid.Cells };

        Float3 center = Transform.Position - grid.Origin;
        Float2 half = EffectiveSize * 0.5f;
        Float3 scale = Transform.LossyScale;
        (float sin, float cos) = MathF.SinCos(YawRadians);
        return new StampFootprint
        {
            Everywhere = CoversWholeTerrain,
            FalloffShape = FalloffShape,
            Center = new Float2(center.X, center.Z),
            HalfSize = new Float2(Size.X * scale.X < 0f ? -half.X : half.X, Size.Y * scale.Z < 0f ? -half.Y : half.Y),
            CosYaw = cos,
            SinYaw = sin,
            Falloff = Math.Clamp(Falloff, 0f, 1f),
            FalloffCurve = ClampedFalloffCurve,
            Bounds = CoversWholeTerrain ? grid.Cells : ComputeCellBounds(grid, center, half, sin, cos, FalloffShape == TerrainStampFalloff.Circular),
        };
    }

    private static CellRect ComputeCellBounds(in StampGrid grid, Float3 center, Float2 half, float sin, float cos, bool ellipse)
    {
        Float2 middle = new(center.X, center.Z), extent = ComputeExtent(half, cos, sin, ellipse);
        if (!float.IsFinite(extent.X) || !float.IsFinite(extent.Y))
            return CellRect.Empty;
        return grid.CellsOver(middle - extent, middle + extent);
    }

    /// <summary>How far a turned footprint of some half size goes along the world's x and z, as the whole box or only the ellipse in it.</summary>
    internal static Float2 ComputeExtent(Float2 half, float cos, float sin, bool ellipse)
    {
        Float2 x = new(MathF.Abs(cos) * half.X, MathF.Abs(sin) * half.Y), z = new(MathF.Abs(sin) * half.X, MathF.Abs(cos) * half.Y);
        return ellipse ? new Float2(Float2.Length(x), Float2.Length(z)) : new Float2(x.X + x.Y, z.X + z.Y);
    }
}
