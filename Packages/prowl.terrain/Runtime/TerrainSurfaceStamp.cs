// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Runtime.Resources;
using Prowl.Vector;

namespace Prowl.Runtime.Terrain;

/// <summary>The ground at one of its samples: metres from the terrain's corner and above its base, slope in degrees, and curvature.</summary>
internal readonly record struct GroundSample(float X, float Z, float Height, float SlopeDeg, float Curvature);

/// <summary>A stamp that changes what lies on the ground, at one moment.</summary>
internal interface ISurfaceEval
{
    StampCoverage Coverage { get; }
}

/// <summary>How strongly a surface stamp applies across the terrain: its footprint, image and mask together.</summary>
internal readonly record struct StampCoverage
{
    public required StampFootprint Footprint { get; init; }
    public required StampMaskEval Mask { get; init; }
    public required StampHeightmap? Image { get; init; }
    public required bool InvertImage { get; init; }

    /// <summary>
    /// The weight over a sample from 0 to 1, its footprint and image taken <paramref name="offset"/> metres further along
    /// both axes.
    /// </summary>
    public float Evaluate(in GroundSample ground, float offset)
    {
        float x = ground.X + offset, z = ground.Z + offset;
        Float2 at = Footprint.Locate(x, z, out _);
        float weight = Footprint.ComputeWeight(at);
        if (weight <= 0f)
            return 0f;
        if (Image != null)
        {
            float u = at.X * 0.5f + 0.5f, v = at.Y * 0.5f + 0.5f;
            if (Footprint.Everywhere)
                (u, v) = (u - MathF.Floor(u), v - MathF.Floor(v));
            float bright = Image.Sample(u, v);
            weight *= InvertImage ? 1f - bright : bright;
        }
        return weight > 0f ? weight * Mask.Evaluate(ground.Height, ground.SlopeDeg, ground.Curvature, x, z) : 0f;
    }
}

/// <summary>A stamp that changes what lies on the ground rather than its height, limited by an image and a mask.</summary>
public abstract class TerrainSurfaceStamp : TerrainAreaStamp
{
    [Tooltip("Optional grayscale image that shapes the stamp. It applies where the image is bright.")]
    public Texture2D? Image;

    [Tooltip("Applies the stamp where the image is dark instead.")]
    public bool InvertImage;

    [Tooltip("Limits the stamp by the height, steepness and shape of the ground, and breaks it up with noise.")]
    public TerrainStampMask Mask = new();

    internal override Texture2D? PatternImage => Image;

    /// <summary>The stamp's coverage as it stands, false when it reaches no sample or its image cannot be read.</summary>
    private protected bool TryGetCoverage(in StampGrid grid, out StampCoverage coverage)
    {
        bool ready = TryGetImage(out StampHeightmap? image);
        coverage = new StampCoverage
        {
            Footprint = ComputeFootprint(grid),
            Mask = Mask is { } mask ? mask.Snapshot() : default,
            Image = image,
            InvertImage = image != null && InvertImage,
        };
        return ready && !coverage.Footprint.Bounds.IsEmpty;
    }
}
