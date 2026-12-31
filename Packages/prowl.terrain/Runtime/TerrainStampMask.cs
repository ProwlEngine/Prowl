// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Vector;

namespace Prowl.Runtime.Terrain;

/// <summary>Limits a stamp to ground of a certain height, steepness or shape, and breaks its edges up with noise.</summary>
[Serializable]
public class TerrainStampMask
{
    /// <summary>The lowest <see cref="PatchDensity"/> that makes a difference.</summary>
    public const float MinPatchDensity = 0.01f;

    /// <summary>The highest <see cref="PatchDensity"/> that makes a difference.</summary>
    public const float MaxPatchDensity = 1f;

    [Tooltip("Limits the stamp to ground between two heights.")]
    public bool UseHeightFilter;

    [Tooltip("Lowest ground the stamp fully covers, in metres above the bottom of the terrain.")]
    public float MinHeight;

    [Tooltip("Highest ground the stamp fully covers, in metres above the bottom of the terrain.")]
    public float MaxHeight = 100f;

    [Tooltip("How many metres above and below that range the stamp takes to fade out.")]
    public float HeightFalloff = 5f;

    [Tooltip("Limits the stamp to ground of a certain steepness.")]
    public bool UseSlopeFilter;

    [Tooltip("Gentlest slope the stamp fully covers, in degrees from level ground.")]
    public float MinSlope;

    [Tooltip("Steepest slope the stamp fully covers, in degrees from level ground.")]
    public float MaxSlope = 90f;

    [Tooltip("How many degrees either side of that range the stamp takes to fade out.")]
    public float SlopeFalloff = 5f;

    [Tooltip("Limits the stamp to dips or to bumps in the ground.")]
    public bool UseCurvatureFilter;

    [Tooltip("Start of the range the stamp fully covers. Below zero is dips and valleys, above zero is bumps and ridges.")]
    public float MinCurvature = -1f;

    [Tooltip("End of the range the stamp fully covers. Below zero is dips and valleys, above zero is bumps and ridges.")]
    public float MaxCurvature = 1f;

    [Tooltip("How far either side of that range the stamp takes to fade out.")]
    public float CurvatureFalloff = 0.2f;

    [Tooltip("Thins the stamp out in random patches, for a more natural look.")]
    public bool UseNoiseBreakup;

    [Tooltip("Picks a different random pattern for the patches.")]
    public int BreakupSeed = 1337;

    [Tooltip("How closely the patches are packed. Higher makes them smaller.")]
    public float PatchDensity = 0.05f;

    [Tooltip("How much the patches thin the stamp out, from not at all to bare gaps.")]
    public float BreakupAmount = 0.35f;

    /// <summary>Whether what the mask lets through depends on the ground's heights, and so changes as they do.</summary>
    public bool UsesTerrainShape => UseHeightFilter || UseSlopeFilter || UseCurvatureFilter;

    /// <summary>The mask as it stands. Settings of filters turned off are left out, so changing them changes nothing.</summary>
    internal StampMaskEval Snapshot() => new()
    {
        Height = UseHeightFilter ? new StampBand(true, MathF.Min(MinHeight, MaxHeight), MathF.Max(MinHeight, MaxHeight), HeightFalloff) : default,
        Slope = UseSlopeFilter ? new StampBand(true, MathF.Min(MinSlope, MaxSlope), MathF.Max(MinSlope, MaxSlope), SlopeFalloff) : default,
        Curvature = UseCurvatureFilter ? new StampBand(true, MathF.Min(MinCurvature, MaxCurvature), MathF.Max(MinCurvature, MaxCurvature), CurvatureFalloff) : default,
        BreakupSeed = UseNoiseBreakup ? BreakupSeed : 0,
        PatchDensity = UseNoiseBreakup ? Math.Clamp(PatchDensity, MinPatchDensity, MaxPatchDensity) : 0f,
        BreakupAmount = UseNoiseBreakup ? Math.Clamp(BreakupAmount, 0f, 1f) : 0f,
    };
}

/// <summary>A range of values let through whole, fading to nothing past either end. Lets everything through when off.</summary>
internal readonly record struct StampBand(bool On, float Min, float Max, float Falloff)
{
    /// <summary>How much of a value gets through, 0 to 1.</summary>
    public float Evaluate(float value)
    {
        if (!On || value >= Min && value <= Max)
            return 1f;
        float past = value < Min ? Min - value : value - Max;
        return Falloff > 1e-4f ? Easing.SmoothStep(1f - past / Falloff) : 0f;
    }
}

/// <summary>A <see cref="TerrainStampMask"/> at one moment, to evaluate on any thread. The default lets everything through.</summary>
internal readonly record struct StampMaskEval
{
    public StampBand Height { get; init; }
    public StampBand Slope { get; init; }
    public StampBand Curvature { get; init; }
    public int BreakupSeed { get; init; }
    public float PatchDensity { get; init; }
    public float BreakupAmount { get; init; }

    /// <summary>Whether the result depends on the ground's heights.</summary>
    public bool UsesTerrainShape => Height.On || Slope.On || Curvature.On;

    /// <summary>
    /// How much gets through at a point, 0 to 1: its height in metres above the terrain's base, its slope in degrees, how
    /// it curves, negative for dips and positive for bumps, and where it is in metres from the terrain's corner.
    /// </summary>
    public float Evaluate(float height, float slopeDeg, float curvature, float localX, float localZ)
    {
        float weight = Height.Evaluate(height) * Slope.Evaluate(slopeDeg) * Curvature.Evaluate(curvature);
        if (weight <= 0f || BreakupAmount <= 0f)
            return weight;
        // Layered noise keeps near its middle, so the span it does reach is spread over the whole range
        float noise = TerrainStampNoise.Fractal(localX * PatchDensity, localZ * PatchDensity, BreakupSeed, 3, 0.5f, ridged: false);
        return weight * (1f - BreakupAmount * Easing.SmoothStep((noise - 0.3f) / 0.4f));
    }
}
