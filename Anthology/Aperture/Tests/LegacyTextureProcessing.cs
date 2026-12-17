// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Tests;

// A copy of Prowl.Runtime's TextureProcessing as it stood before Prowl.Aperture.Processing replaced it, kept so the
// equivalence tests can check the new pipeline against it. Delete it with the original once every caller has moved.

/// <summary>How <see cref="LegacyTextureProcessing.BuildMipChain"/> filters each level.</summary>
internal readonly record struct LegacyMipChainOptions(bool Srgb, bool NormalMap = false, float? CoverageCutoff = null);

internal static class LegacyTextureProcessing
{
    private static readonly float[] s_srgbToLinear = BuildSrgbTable();

    /// <summary>Whether any pixel is less than opaque.</summary>
    public static bool HasAlpha(ReadOnlySpan<byte> pixels)
    {
        for (int i = 3; i < pixels.Length; i += 4)
            if (pixels[i] != 255) return true;
        return false;
    }

    /// <summary>Halves the image until neither side exceeds <paramref name="maxSize"/>.</summary>
    public static byte[] FitMaxSize(byte[] pixels, ref int width, ref int height, int maxSize, bool srgb)
    {
        while (width > maxSize || height > maxSize)
            pixels = Downsample(pixels, ref width, ref height, srgb);
        return pixels;
    }

    /// <summary>
    /// Halves an image with a two by two box. At odd sizes the last row or column is left out, as the mip sizes round
    /// down. sRGB colour is averaged as light rather than as stored values, as the GPU does for an sRGB mip chain.
    /// </summary>
    public static byte[] Downsample(byte[] source, ref int width, ref int height, bool srgb)
    {
        int sourceWidth = width, sourceHeight = height;
        width = Math.Max(1, width / 2);
        height = Math.Max(1, height / 2);
        byte[] result = new byte[width * height * 4];

        for (int y = 0; y < height; y++)
        {
            int y0 = Math.Min(y * 2, sourceHeight - 1), y1 = Math.Min((y * 2) + 1, sourceHeight - 1);
            for (int x = 0; x < width; x++)
            {
                int x0 = Math.Min(x * 2, sourceWidth - 1), x1 = Math.Min((x * 2) + 1, sourceWidth - 1);
                int a = ((y0 * sourceWidth) + x0) * 4, b = ((y0 * sourceWidth) + x1) * 4;
                int c = ((y1 * sourceWidth) + x0) * 4, d = ((y1 * sourceWidth) + x1) * 4;
                int to = ((y * width) + x) * 4;

                for (int channel = 0; channel < 4; channel++)
                {
                    if (srgb && channel < 3)
                    {
                        float light = s_srgbToLinear[source[a + channel]] + s_srgbToLinear[source[b + channel]]
                            + s_srgbToLinear[source[c + channel]] + s_srgbToLinear[source[d + channel]];
                        result[to + channel] = LinearToSrgb(light * 0.25f);
                    }
                    else
                    {
                        result[to + channel] = (byte)((source[a + channel] + source[b + channel] + source[c + channel] + source[d + channel] + 2) >> 2);
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Scales an image to the target size: a shrinking axis averages the source pixels each target pixel covers and a
    /// growing one blends the nearest two, with color weighted by alpha so transparent pixels don't darken edges, and
    /// averaged as light when sRGB. Returns <paramref name="source"/> itself when the size already matches.
    /// </summary>
    public static byte[] Resize(byte[] source, int width, int height, int targetWidth, int targetHeight, bool srgb)
    {
        if (targetWidth < 1)
            throw new ArgumentOutOfRangeException(nameof(targetWidth), targetWidth, nameof(targetWidth) + " must be greater than 0");

        if (targetHeight < 1)
            throw new ArgumentOutOfRangeException(nameof(targetHeight), targetHeight, nameof(targetHeight) + " must be greater than 0");

        if (width == targetWidth && height == targetHeight) return source;

        // Premultiplied RGBA, one row per source row, already at the target width.
        (int Start, float[] Weights)[] columns = AxisWeights(width, targetWidth);
        float[] across = new float[targetWidth * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < targetWidth; x++)
            {
                (int start, float[] weights) = columns[x];
                int to = ((y * targetWidth) + x) * 4;
                for (int k = 0; k < weights.Length; k++)
                {
                    int from = ((y * width) + start + k) * 4;
                    float alpha = source[from + 3] / 255f;
                    for (int channel = 0; channel < 3; channel++)
                        across[to + channel] += weights[k] * alpha * (srgb ? s_srgbToLinear[source[from + channel]] : source[from + channel] / 255f);
                    across[to + 3] += weights[k] * alpha;
                }
            }
        }

        (int Start, float[] Weights)[] rows = AxisWeights(height, targetHeight);
        byte[] result = new byte[targetWidth * targetHeight * 4];
        float[] sum = new float[4];
        for (int y = 0; y < targetHeight; y++)
        {
            (int start, float[] weights) = rows[y];
            for (int x = 0; x < targetWidth; x++)
            {
                Array.Clear(sum);
                for (int k = 0; k < weights.Length; k++)
                    for (int channel = 0; channel < 4; channel++)
                        sum[channel] += weights[k] * across[((((start + k) * targetWidth) + x) * 4) + channel];

                int to = ((y * targetWidth) + x) * 4;
                byte alphaByte = (byte)Math.Clamp((int)((sum[3] * 255f) + 0.5f), 0, 255);
                result[to + 3] = alphaByte;
                if (alphaByte == 0) continue;

                for (int channel = 0; channel < 3; channel++)
                {
                    float value = Math.Clamp(sum[channel] / sum[3], 0f, 1f);
                    result[to + channel] = srgb ? LinearToSrgb(value) : (byte)((value * 255f) + 0.5f);
                }
            }
        }

        return result;
    }

    // For each target pixel, the first source pixel it reads and the weight of each one from there, summing to one.
    private static (int Start, float[] Weights)[] AxisWeights(int source, int target)
    {
        var axis = new (int Start, float[] Weights)[target];
        double scale = (double)source / target;
        for (int i = 0; i < target; i++)
        {
            if (target <= source)
            {
                double from = i * scale, to = from + scale;
                int first = (int)from, last = Math.Min((int)Math.Ceiling(to), source) - 1;
                float[] weights = new float[last - first + 1];
                for (int k = 0; k < weights.Length; k++)
                    weights[k] = (float)((Math.Min(to, first + k + 1) - Math.Max(from, first + k)) / scale);
                axis[i] = (first, weights);
            }
            else
            {
                double center = Math.Clamp(((i + 0.5) * scale) - 0.5, 0, source - 1);
                int first = (int)center;
                float t = (float)(center - first);
                axis[i] = first + 1 < source ? (first, [1f - t, t]) : (first, [1f]);
            }
        }
        return axis;
    }

    /// <summary>Every level from <paramref name="level0"/> down to one pixel, each filtered from the one above.</summary>
    public static List<byte[]> BuildMipChain(byte[] level0, int width, int height, LegacyMipChainOptions options)
    {
        List<byte[]> levels = [level0];
        float coverage = options.CoverageCutoff is float cutoff ? Coverage(level0, cutoff, 1f) : 0f;
        byte[] level = level0;

        while (width > 1 || height > 1)
        {
            level = Downsample(level, ref width, ref height, options.Srgb && !options.NormalMap);
            if (options.NormalMap) Renormalize(level);
            if (options.CoverageCutoff is float threshold) KeepCoverage(level, threshold, coverage);
            levels.Add(level);
        }

        return levels;
    }

    /// <summary>Rebuilds each normal from its X and Y at unit length, as the shaders read it, which averaging shortens.</summary>
    public static void Renormalize(byte[] pixels)
    {
        for (int i = 0; i < pixels.Length; i += 4)
        {
            float x = (pixels[i] / 127.5f) - 1f, y = (pixels[i + 1] / 127.5f) - 1f;
            float z = MathF.Sqrt(MathF.Max(0f, 1f - (x * x) - (y * y)));
            float length = MathF.Sqrt((x * x) + (y * y) + (z * z));
            if (length < 1e-6f) { x = 0; y = 0; z = 1; length = 1; }
            pixels[i] = Encode(x / length);
            pixels[i + 1] = Encode(y / length);
            pixels[i + 2] = Encode(z / length);
        }
    }

    /// <summary>
    /// Replaces the image with the normals of its brightness as a height field, tiling at the edges. Smooth takes the
    /// slope across three by three texels, sharp across the nearest two.
    /// </summary>
    public static void NormalsFromHeight(byte[] pixels, int width, int height, float bumpiness, bool smooth)
    {
        float[] heights = new float[width * height];
        for (int i = 0; i < heights.Length; i++)
            heights[i] = ((pixels[i * 4] * 0.2126f) + (pixels[(i * 4) + 1] * 0.7152f) + (pixels[(i * 4) + 2] * 0.0722f)) / 255f;

        float H(int x, int y) => heights[(((y % height) + height) % height * width) + (((x % width) + width) % width)];
        float strength = bumpiness * 16f;

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                float dx, dy;
                if (smooth)
                {
                    dx = ((H(x + 1, y - 1) + (2 * H(x + 1, y)) + H(x + 1, y + 1)) - (H(x - 1, y - 1) + (2 * H(x - 1, y)) + H(x - 1, y + 1))) / 8f;
                    dy = ((H(x - 1, y + 1) + (2 * H(x, y + 1)) + H(x + 1, y + 1)) - (H(x - 1, y - 1) + (2 * H(x, y - 1)) + H(x + 1, y - 1))) / 8f;
                }
                else
                {
                    dx = (H(x + 1, y) - H(x - 1, y)) * 0.5f;
                    dy = (H(x, y + 1) - H(x, y - 1)) * 0.5f;
                }

                float nx = -dx * strength, ny = -dy * strength;
                float length = MathF.Sqrt((nx * nx) + (ny * ny) + 1f);
                int at = ((y * width) + x) * 4;
                pixels[at] = Encode(nx / length);
                pixels[at + 1] = Encode(ny / length);
                pixels[at + 2] = Encode(1f / length);
                pixels[at + 3] = 255;
            }
        }
    }

    /// <summary>Inverts green, turning a Y down normal map into the Y up one Prowl reads.</summary>
    public static void FlipGreen(byte[] pixels)
    {
        for (int i = 1; i < pixels.Length; i += 4)
            pixels[i] = (byte)(255 - pixels[i]);
    }

    /// <summary>Sets alpha to the brightness of each pixel.</summary>
    public static void AlphaFromGrayscale(byte[] pixels)
    {
        for (int i = 0; i < pixels.Length; i += 4)
            pixels[i + 3] = (byte)(((pixels[i] * 54) + (pixels[i + 1] * 183) + (pixels[i + 2] * 19) + 128) >> 8);
    }

    /// <summary>Makes every pixel opaque.</summary>
    public static void ClearAlpha(byte[] pixels)
    {
        for (int i = 3; i < pixels.Length; i += 4)
            pixels[i] = 255;
    }

    /// <summary>Moves one channel into red, alpha when <paramref name="fromAlpha"/>, leaving the rest black and opaque.</summary>
    public static void ToSingleChannel(byte[] pixels, bool fromAlpha)
    {
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = fromAlpha ? pixels[i + 3] : pixels[i];
            pixels[i + 1] = 0;
            pixels[i + 2] = 0;
            pixels[i + 3] = 255;
        }
    }

    /// <summary>The red channel of every pixel.</summary>
    public static byte[] Red(byte[] pixels)
    {
        byte[] red = new byte[pixels.Length / 4];
        for (int i = 0; i < red.Length; i++)
            red[i] = pixels[i * 4];
        return red;
    }

    /// <summary>
    /// Fills the colour of fully transparent pixels from their visible neighbours, so filtering and compression across
    /// an edge do not pull in whatever colour the invisible pixels held. Alpha is untouched.
    /// </summary>
    public static void DilateTransparent(byte[] pixels, int width, int height)
    {
        int count = width * height;
        bool[] known = new bool[count];
        int unknown = 0;
        long r = 0, g = 0, b = 0, visible = 0;

        for (int i = 0; i < count; i++)
        {
            known[i] = pixels[(i * 4) + 3] != 0;
            if (!known[i]) { unknown++; continue; }
            r += pixels[i * 4];
            g += pixels[(i * 4) + 1];
            b += pixels[(i * 4) + 2];
            visible++;
        }

        if (unknown == 0 || visible == 0) return;

        bool[] next = new bool[count];
        for (int pass = 0; pass < 16 && unknown > 0; pass++)
        {
            Array.Copy(known, next, count);
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int i = (y * width) + x;
                    if (known[i]) continue;

                    int sr = 0, sg = 0, sb = 0, n = 0;
                    for (int oy = Math.Max(0, y - 1); oy <= Math.Min(height - 1, y + 1); oy++)
                    {
                        for (int ox = Math.Max(0, x - 1); ox <= Math.Min(width - 1, x + 1); ox++)
                        {
                            int j = (oy * width) + ox;
                            if (!known[j]) continue;
                            sr += pixels[j * 4];
                            sg += pixels[(j * 4) + 1];
                            sb += pixels[(j * 4) + 2];
                            n++;
                        }
                    }

                    if (n == 0) continue;
                    pixels[i * 4] = (byte)(sr / n);
                    pixels[(i * 4) + 1] = (byte)(sg / n);
                    pixels[(i * 4) + 2] = (byte)(sb / n);
                    next[i] = true;
                    unknown--;
                }
            }

            (known, next) = (next, known);
        }

        for (int i = 0; i < count; i++)
        {
            if (known[i]) continue;
            pixels[i * 4] = (byte)(r / visible);
            pixels[(i * 4) + 1] = (byte)(g / visible);
            pixels[(i * 4) + 2] = (byte)(b / visible);
        }
    }

    /// <summary>Fraction of pixels that pass an alpha test at <paramref name="cutoff"/> after alpha is scaled.</summary>
    private static float Coverage(byte[] pixels, float cutoff, float scale)
    {
        int passed = 0;
        for (int i = 3; i < pixels.Length; i += 4)
            if (MathF.Min(1f, pixels[i] / 255f * scale) >= cutoff) passed++;
        return passed / (float)(pixels.Length / 4);
    }

    /// <summary>Scales alpha so as many pixels pass the alpha test as in level 0, which plain averaging thins out.</summary>
    private static void KeepCoverage(byte[] pixels, float cutoff, float target)
    {
        float low = 0f, high = 8f;
        for (int step = 0; step < 16; step++)
        {
            float mid = (low + high) * 0.5f;
            if (Coverage(pixels, cutoff, mid) < target) low = mid;
            else high = mid;
        }

        float scale = (low + high) * 0.5f;
        for (int i = 3; i < pixels.Length; i += 4)
            pixels[i] = (byte)Math.Clamp((int)((pixels[i] * scale) + 0.5f), 0, 255);
    }

    private static byte Encode(float value) => (byte)Math.Clamp((int)(((value * 0.5f) + 0.5f) * 255f + 0.5f), 0, 255);

    private static float[] BuildSrgbTable()
    {
        float[] table = new float[256];
        for (int i = 0; i < 256; i++)
        {
            float v = i / 255f;
            table[i] = v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);
        }
        return table;
    }

    private static byte LinearToSrgb(float linear)
    {
        float v = linear <= 0.0031308f ? linear * 12.92f : (1.055f * MathF.Pow(linear, 1f / 2.4f)) - 0.055f;
        return (byte)Math.Clamp((int)((v * 255f) + 0.5f), 0, 255);
    }
}
