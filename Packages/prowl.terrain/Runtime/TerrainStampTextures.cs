// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Runtime.CompilerServices;

using Prowl.Runtime.Resources;

namespace Prowl.Runtime.Terrain;

/// <summary>A texture's red channel as heights from 0 to 1, row by row from V 0.</summary>
internal sealed class StampHeightmap(int width, int height, float[] values, int contentVersion)
{
    public int ContentVersion => contentVersion;

    /// <summary>False when nothing could be read from the texture, which then has no heights to sample.</summary>
    public bool IsReadable => values.Length > 0;

    /// <summary>The height at u and v, blended between the four texels around it and held at the edge.</summary>
    public float Sample(float u, float v)
    {
        float x = Math.Clamp(u, 0f, 1f) * (width - 1), z = Math.Clamp(v, 0f, 1f) * (height - 1);
        int x0 = (int)x, z0 = (int)z;
        int x1 = Math.Min(x0 + 1, width - 1), z1 = Math.Min(z0 + 1, height - 1);
        float tx = x - x0, tz = z - z0;
        float a = values[z0 * width + x0], b = values[z0 * width + x1], c = values[z1 * width + x0], d = values[z1 * width + x1];
        return (a + (b - a) * tx) * (1f - tz) + (c + (d - c) * tx) * tz;
    }
}

/// <summary>Reads textures back as heightmaps and masks for the stamps, keeping each until its texture loads anew.</summary>
internal static class TerrainStampTextures
{
    private sealed class CacheEntry(int contentVersion, WeakReference<StampHeightmap>? pixels)
    {
        public int ContentVersion { get; } = contentVersion;
        public WeakReference<StampHeightmap>? Pixels { get; } = pixels;
    }

    // Weak values let unused decoded arrays collect even while AssetDatabase keeps the Texture2D shell alive.
    private static readonly ConditionalWeakTable<Texture2D, CacheEntry> s_cache = [];

    /// <summary>The texture's heights, or null while it loads and where it holds none. Starts loading it when it is not.</summary>
    public static StampHeightmap? Get(Texture2D? texture)
    {
        if (texture.IsNotValid())
            return null;
        if (s_cache.TryGetValue(texture, out CacheEntry? entry) && entry.ContentVersion == texture.ContentVersion)
        {
            if (entry.Pixels == null)
                return null;
            if (entry.Pixels.TryGetTarget(out StampHeightmap? cached))
                return cached;
        }
        if (!texture.IsLoaded)
        {
            texture.RequestLoad();
            return null;
        }
        StampHeightmap kept = Read(texture);
        s_cache.AddOrUpdate(texture, new CacheEntry(texture.ContentVersion, kept.IsReadable ? new WeakReference<StampHeightmap>(kept) : null));
        if (!kept.IsReadable)
            Debug.LogWarning(Graphics.Device == null
                ? $"Terrain stamps read '{texture.Name}' back from the GPU, so they leave the ground alone without one. Bake them into the terrain for a server."
                : $"'{texture.Name}' is in the format {texture.Format}, which terrain stamps cannot read.");
        return kept is { IsReadable: true } ? kept : null;
    }

    private static StampHeightmap Read(Texture2D texture)
    {
        // Eight bits a channel at most comes back as RGBA8, whatever it is stored as
        byte[]? raw = Graphics.Device == null ? null : ReaderOf(texture.Format) != null ? texture.GetMipData(0) : texture.GetMipRgba8(0);
        return Decode(texture.Format, raw ?? [], (int)texture.Width, (int)texture.Height, texture.ContentVersion);
    }

    /// <summary>Heights from a texture's texels: as stored for formats of 16 bits a channel or more, else as RGBA8.</summary>
    internal static StampHeightmap Decode(TextureFormat format, byte[] raw, int width, int height, int contentVersion)
    {
        if (width <= 0 || height <= 0)
            return new StampHeightmap(0, 0, [], contentVersion);
        int sampleBytes = format switch
        {
            TextureFormat.R16 or TextureFormat.RG16 or TextureFormat.RGBA16
                or TextureFormat.R16Float or TextureFormat.RG16Float or TextureFormat.RGBA16Float => 2,
            TextureFormat.R32Float or TextureFormat.RG32Float or TextureFormat.RGBA32Float => 4,
            _ => 1,
        };
        long texels = (long)width * height;
        if (texels > int.MaxValue || texels * sampleBytes > raw.Length)
            return new StampHeightmap(0, 0, [], contentVersion);
        Func<byte[], int, float> read = ReaderOf(format) ?? ((bytes, at) => bytes[at] / 255f);
        float[] values = new float[(int)texels];
        int stride = (int)(raw.Length / texels);
        for (int i = 0; i < values.Length; i++)
        {
            float sample = read(raw, i * stride);
            values[i] = sample > 0f ? MathF.Min(sample, 1f) : 0f;
        }
        return new StampHeightmap(width, height, values, contentVersion);
    }

    // How the red channel reads at a byte offset, null for formats of eight bits a channel or fewer
    private static Func<byte[], int, float>? ReaderOf(TextureFormat format) => format switch
    {
        TextureFormat.R16 or TextureFormat.RG16 or TextureFormat.RGBA16 => (bytes, at) => BitConverter.ToUInt16(bytes, at) / 65535f,
        TextureFormat.R16Float or TextureFormat.RG16Float or TextureFormat.RGBA16Float => (bytes, at) => (float)BitConverter.ToHalf(bytes, at),
        TextureFormat.R32Float or TextureFormat.RG32Float or TextureFormat.RGBA32Float => BitConverter.ToSingle,
        _ => null,
    };
}
