// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

namespace Prowl.Runtime.Terrain;

/// <summary>The smooth random patterns stamps are made with: the same everywhere for the same seed.</summary>
internal static class TerrainStampNoise
{
    /// <summary>Layers of value noise from 0 to 1, each about twice as fine as the last and weaker by the detail strength.</summary>
    public static float Fractal(float x, float z, int seed, int detailLayers, float detailStrength, bool ridged)
    {
        float sum = 0f;
        float amplitude = 1f;
        float totalAmplitude = 0f;

        for (int o = 0; o < detailLayers; o++)
        {
            float n = Value(x, z, seed + o * 1013);
            if (ridged)
                n = 1f - MathF.Abs(2f * n - 1f);
            sum += n * amplitude;
            totalAmplitude += amplitude;
            x *= 2.02f;
            z *= 2.02f;
            amplitude *= detailStrength;
        }

        return totalAmplitude > 0f ? sum / totalAmplitude : 0f;
    }

    private static float Value(float x, float z, int seed)
    {
        int x0 = (int)MathF.Floor(x);
        int z0 = (int)MathF.Floor(z);
        float fx = x - x0;
        float fz = z - z0;
        float sx = fx * fx * (3f - 2f * fx);
        float sz = fz * fz * (3f - 2f * fz);

        float a = Hash01(x0, z0, seed);
        float b = Hash01(x0 + 1, z0, seed);
        float c = Hash01(x0, z0 + 1, seed);
        float d = Hash01(x0 + 1, z0 + 1, seed);
        return (a + (b - a) * sx) * (1f - sz) + (c + (d - c) * sx) * sz;
    }

    private static float Hash01(int x, int z, int seed)
    {
        unchecked
        {
            uint h = (uint)seed;
            h ^= (uint)x * 0x27D4EB2Du;
            h = (h << 13) | (h >> 19);
            h ^= (uint)z * 0x165667B1u;
            h *= 0x85EBCA6Bu;
            h ^= h >> 13;
            h *= 0xC2B2AE35u;
            h ^= h >> 16;
            return (h & 0x00FFFFFFu) / (float)0x01000000;
        }
    }
}
