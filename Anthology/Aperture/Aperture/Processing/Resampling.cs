// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Processing;

/// <summary>The filtering that resizing, halving and mip chains share, on working surfaces.</summary>
internal static class Resampling
{
    /// <summary>The size a surface halves to: each side halved and rounded down, but at least one.</summary>
    public static (int Width, int Height) HalfSize(int width, int height) => (Math.Max(1, width / 2), Math.Max(1, height / 2));

    /// <summary>
    /// Fills <paramref name="destination"/>, half the size of <paramref name="source"/>, with the average of each two
    /// by two block. At odd sizes the last row or column is left out, as mip sizes round down.
    /// </summary>
    public static void Halve(WorkingSurface source, WorkingSurface destination)
    {
        float[] from = source.Buffer, to = destination.Buffer;
        int sourceWidth = source.Width, sourceHeight = source.Height, width = destination.Width;

        WorkingSurface.ForEachRow(destination.Height, source.IsLarge, y =>
        {
            int y0 = Math.Min(y * 2, sourceHeight - 1), y1 = Math.Min((y * 2) + 1, sourceHeight - 1);
            int row0 = y0 * sourceWidth, row1 = y1 * sourceWidth;

            for (int x = 0; x < width; x++)
            {
                int x0 = Math.Min(x * 2, sourceWidth - 1), x1 = Math.Min((x * 2) + 1, sourceWidth - 1);
                int a = (row0 + x0) * 4, b = (row0 + x1) * 4, c = (row1 + x0) * 4, d = (row1 + x1) * 4;
                int at = ((y * width) + x) * 4;

                for (int channel = 0; channel < 4; channel++)
                    to[at + channel] = (from[a + channel] + from[b + channel] + from[c + channel] + from[d + channel]) * 0.25f;
            }
        });
    }

    /// <summary>
    /// For each target pixel on one axis, the first source pixel it reads and the weight of each from there, summing
    /// to one.
    /// </summary>
    public static (int Start, float[] Weights)[] AxisWeights(int source, int target, ResizeFilter filter)
    {
        var axis = new (int Start, float[] Weights)[target];
        double scale = (double)source / target;

        for (int i = 0; i < target; i++)
        {
            if (filter == ResizeFilter.Lanczos)
            {
                axis[i] = LanczosWeights(source, scale, i);
            }
            else if (filter == ResizeFilter.Box)
            {
                int start = (int)((long)i * source / target);
                int end = Math.Max((int)((long)(i + 1) * source / target), start + 1);
                float[] weights = new float[end - start];
                weights.AsSpan().Fill(1f / weights.Length);
                axis[i] = (start, weights);
            }
            else if (target <= source)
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

    /// <summary>Lobes on each side of a Lanczos kernel's centre.</summary>
    private const int LanczosLobes = 3;

    /// <summary>
    /// The Lanczos weights of one target pixel on one axis, the kernel stretched by the scale when shrinking so it
    /// covers every source pixel. Taps beyond the edge read the edge pixel.
    /// </summary>
    private static (int Start, float[] Weights) LanczosWeights(int source, double scale, int i)
    {
        double stretch = Math.Max(scale, 1);
        double center = ((i + 0.5) * scale) - 0.5;
        double radius = LanczosLobes * stretch;
        int first = (int)Math.Ceiling(center - radius), last = (int)Math.Floor(center + radius);
        int start = Math.Clamp(first, 0, source - 1), end = Math.Clamp(last, 0, source - 1);

        float[] weights = new float[end - start + 1];
        double sum = 0;
        for (int tap = first; tap <= last; tap++)
        {
            double weight = Lanczos((tap - center) / stretch);
            weights[Math.Clamp(tap, 0, source - 1) - start] += (float)weight;
            sum += weight;
        }

        for (int k = 0; k < weights.Length; k++)
            weights[k] = (float)(weights[k] / sum);
        return (start, weights);
    }

    /// <summary>The Lanczos kernel: a sinc windowed by a wider sinc, zero from <see cref="LanczosLobes"/> out.</summary>
    private static double Lanczos(double x)
    {
        if (x == 0)
            return 1;
        if (Math.Abs(x) >= LanczosLobes)
            return 0;

        double px = Math.PI * x;
        return LanczosLobes * Math.Sin(px) * Math.Sin(px / LanczosLobes) / (px * px);
    }

    /// <summary>
    /// Resizes <paramref name="source"/> to the size of <paramref name="destination"/>. With
    /// <paramref name="weightByAlpha"/>, straight alpha is weighted into the colour while filtering, so the colour of
    /// transparent pixels does not bleed into their neighbours; a pixel made only of transparent ones keeps their plain
    /// average colour rather than turning black. A Lanczos filter can overshoot, so its results are kept
    /// to colour of zero or more and alpha from zero to one.
    /// </summary>
    public static void Resize(WorkingSurface source, WorkingSurface destination, ResizeFilter filter, bool weightByAlpha = true)
    {
        int width = source.Width, height = source.Height;
        int targetWidth = destination.Width, targetHeight = destination.Height;
        bool straight = weightByAlpha && source.Info.Alpha == AlphaMode.Straight;
        bool overshoots = filter == ResizeFilter.Lanczos;

        (int Start, float[] Weights)[] columns = AxisWeights(width, targetWidth, filter);
        (int Start, float[] Weights)[] rows = AxisWeights(height, targetHeight, filter);

        // Premultiplied pixels, one row per source row, already at the target width.
        float[] across = BufferPool.Floats.Rent(targetWidth * height * 4);
        try
        {
            float[] from = source.Buffer;
            WorkingSurface.ForEachRow(height, source.IsLarge, y =>
            {
                for (int x = 0; x < targetWidth; x++)
                {
                    (int start, float[] weights) = columns[x];
                    float r = 0, g = 0, b = 0, a = 0;
                    for (int k = 0; k < weights.Length; k++)
                    {
                        int at = ((y * width) + start + k) * 4;
                        float alpha = from[at + 3];
                        float weight = weights[k];
                        float colourWeight = straight ? weight * alpha : weight;
                        r += colourWeight * from[at];
                        g += colourWeight * from[at + 1];
                        b += colourWeight * from[at + 2];
                        a += weight * alpha;
                    }

                    int to = ((y * targetWidth) + x) * 4;
                    across[to] = r;
                    across[to + 1] = g;
                    across[to + 2] = b;
                    across[to + 3] = a;
                }
            });

            float[] result = destination.Buffer;
            WorkingSurface.ForEachRow(targetHeight, destination.IsLarge || source.IsLarge, y =>
            {
                (int start, float[] weights) = rows[y];
                for (int x = 0; x < targetWidth; x++)
                {
                    float r = 0, g = 0, b = 0, a = 0;
                    for (int k = 0; k < weights.Length; k++)
                    {
                        int at = ((((start + k) * targetWidth) + x) * 4);
                        float weight = weights[k];
                        r += weight * across[at];
                        g += weight * across[at + 1];
                        b += weight * across[at + 2];
                        a += weight * across[at + 3];
                    }

                    int to = ((y * targetWidth) + x) * 4;
                    if (overshoots)
                        a = Math.Clamp(a, 0f, 1f);

                    if (straight && a > 0)
                    {
                        // Colour comes back out of the alpha weighting.
                        float scale = 1f / a;
                        r *= scale;
                        g *= scale;
                        b *= scale;
                    }
                    else if (straight)
                    {
                        // Nothing visible to weight by: keep the plain average rather than black, since mips and
                        // filtering can still pull this colour into visible edges.
                        (r, g, b) = Unweighted(from, width, columns[x], (start, weights));
                    }

                    if (overshoots)
                    {
                        r = MathF.Max(r, 0f);
                        g = MathF.Max(g, 0f);
                        b = MathF.Max(b, 0f);
                    }

                    result[to] = r;
                    result[to + 1] = g;
                    result[to + 2] = b;
                    result[to + 3] = a;
                }
            });
        }
        finally
        {
            BufferPool.Floats.Return(across);
        }
    }

    /// <summary>The colour under one target pixel, averaged by the filter's weights alone.</summary>
    private static (float R, float G, float B) Unweighted(float[] source, int width, (int Start, float[] Weights) column,
                                                          (int Start, float[] Weights) row)
    {
        float r = 0, g = 0, b = 0;
        for (int j = 0; j < row.Weights.Length; j++)
        {
            for (int k = 0; k < column.Weights.Length; k++)
            {
                int at = (((row.Start + j) * width) + column.Start + k) * 4;
                float weight = row.Weights[j] * column.Weights[k];
                r += weight * source[at];
                g += weight * source[at + 1];
                b += weight * source[at + 2];
            }
        }

        return (r, g, b);
    }

    /// <summary>The fraction of pixels whose alpha, scaled and capped at one, passes an alpha test at <paramref name="cutoff"/>.</summary>
    public static float Coverage(WorkingSurface surface, float cutoff, float scale)
    {
        ReadOnlySpan<float> pixels = surface.Pixels;
        int passed = 0;
        for (int i = 3; i < pixels.Length; i += 4)
            if (MathF.Min(1f, pixels[i] * scale) >= cutoff)
                passed++;
        return passed / (float)(pixels.Length / 4);
    }

    /// <summary>Scales alpha so the alpha test at <paramref name="cutoff"/> passes as many pixels as <paramref name="target"/> says.</summary>
    public static void KeepCoverage(WorkingSurface surface, float cutoff, float target)
    {
        // Alpha that already gives the target coverage, as fully opaque alpha does, is left alone.
        if (Coverage(surface, cutoff, 1f) == target)
            return;

        float low = 0f, high = 8f;
        for (int step = 0; step < 16; step++)
        {
            float middle = (low + high) * 0.5f;
            if (Coverage(surface, cutoff, middle) < target)
                low = middle;
            else
                high = middle;
        }

        float scale = (low + high) * 0.5f;

        Span<float> pixels = surface.Pixels;
        for (int i = 3; i < pixels.Length; i += 4)
            pixels[i] = MathF.Min(1f, pixels[i] * scale);
    }

    /// <summary>Rebuilds each normal's Z from its X and Y and scales it to unit length, as shaders read it.</summary>
    public static void Renormalize(WorkingSurface surface, NormalEncoding encoding)
    {
        float[] pixels = surface.Buffer;
        int width = surface.Width;
        bool unsigned = encoding == NormalEncoding.Unsigned;

        WorkingSurface.ForEachRow(surface.Height, surface.IsLarge, y =>
        {
            int end = (y + 1) * width * 4;
            for (int i = y * width * 4; i < end; i += 4)
            {
                float x = unsigned ? (pixels[i] * 2f) - 1f : pixels[i];
                float yy = unsigned ? (pixels[i + 1] * 2f) - 1f : pixels[i + 1];
                float z = MathF.Sqrt(MathF.Max(0f, 1f - (x * x) - (yy * yy)));
                float length = MathF.Sqrt((x * x) + (yy * yy) + (z * z));
                if (length < 1e-6f)
                {
                    x = 0;
                    yy = 0;
                    z = 1;
                    length = 1;
                }

                x /= length;
                yy /= length;
                z /= length;
                pixels[i] = unsigned ? (x * 0.5f) + 0.5f : x;
                pixels[i + 1] = unsigned ? (yy * 0.5f) + 0.5f : yy;
                pixels[i + 2] = unsigned ? (z * 0.5f) + 0.5f : z;
            }
        });
    }
}
