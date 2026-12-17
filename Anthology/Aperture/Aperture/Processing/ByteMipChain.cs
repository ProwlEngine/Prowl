// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Processing;

/// <summary>
/// Builds a mip chain straight from eight-bit pixels, for a pipeline that does nothing else but perhaps renormalize
/// first. It skips the trip
/// through the float working format, at the cost of rounding each level to bytes before filtering the next, and
/// agrees with the float path to within one step.
/// </summary>
internal static class ByteMipChain
{
    /// <summary>
    /// Whether a pipeline can take this path: a box-filtered mip chain, perhaps after an unsigned renormalize, of
    /// eight-bit pixels, with no change of format.
    /// </summary>
    public static bool Applies(IReadOnlyList<ImageOperation> operations, PixelFormat format, ColorSpace colorSpace)
    {
        if (format is not (PixelFormat.L8 or PixelFormat.La8 or PixelFormat.Rgb8 or PixelFormat.Rgba8))
            return false;

        int count = operations.Count;
        if (count > 0 && operations[^1] is PixelFormatOperation output)
        {
            if (output.Format != format)
                return false;
            count--;
        }

        if (count == 1)
            return operations[0] is BuildMipChainOperation { Filter: MipmapFilter.Box };

        // Renormalizing reads stored values as they are only when they carry no sRGB curve, and a normal needs X and Y
        // to rebuild from.
        return count == 2
            && operations[0] is RenormalizeOperation { Encoding: NormalEncoding.Unsigned }
            && operations[1] is BuildMipChainOperation { Filter: MipmapFilter.Box }
            && colorSpace != ColorSpace.Srgb && format.ChannelCount() >= 3;
    }

    /// <summary>
    /// Every level of one surface, level zero first, each a packed buffer rented from the pool. With
    /// <paramref name="normals"/>, every level is renormalized, level zero included.
    /// </summary>
    public static List<(byte[] Pixels, int Width, int Height)> Build(ImageFrame frame, BuildMipChainOperation options,
                                                                     ColorSpace colorSpace, bool normals)
    {
        PixelFormat format = frame.PixelFormat;
        int channels = format.ChannelCount();
        int colour = format.HasAlpha() ? channels - 1 : channels;
        bool srgb = colorSpace == ColorSpace.Srgb;
        float? cutoff = format.HasAlpha() ? options.CoverageCutoff : null;

        List<(byte[] Pixels, int Width, int Height)> levels = [];
        try
        {
            int width = frame.Width, height = frame.Height;
            byte[] level = BufferPool.Bytes.Rent(width * height * channels);
            frame.CopyTo(level, width * channels);
            levels.Add((level, width, height));

            if (normals)
                Renormalize(level, width * height, channels);

            float coverage = cutoff is float threshold ? Coverage(level, width * height, channels, threshold, 1f) : 0f;

            while (width > 1 || height > 1)
            {
                (int nextWidth, int nextHeight) = Resampling.HalfSize(width, height);
                byte[] next = BufferPool.Bytes.Rent(nextWidth * nextHeight * channels);
                levels.Add((next, nextWidth, nextHeight));

                Halve(level, width, height, next, nextWidth, nextHeight, channels, colour, srgb);
                if (normals)
                    Renormalize(next, nextWidth * nextHeight, channels);
                if (cutoff is float limit)
                    KeepCoverage(next, nextWidth * nextHeight, channels, limit, coverage);

                (level, width, height) = (next, nextWidth, nextHeight);
            }

            return levels;
        }
        catch
        {
            foreach ((byte[] pixels, _, _) in levels)
                BufferPool.Bytes.Return(pixels);
            throw;
        }
    }

    /// <summary>
    /// Halves one level into the next with a two by two box. sRGB colour is averaged as light; alpha and linear values
    /// are averaged as stored.
    /// </summary>
    private static void Halve(byte[] source, int sourceWidth, int sourceHeight, byte[] destination, int width, int height,
                              int channels, int colour, bool srgb)
    {
        WorkingSurface.ForEachRow(height, (long)sourceWidth * sourceHeight >= 1 << 16, y =>
        {
            ReadOnlySpan<float> toLinear = SrgbCurve.ByteToLinear;
            int y0 = Math.Min(y * 2, sourceHeight - 1), y1 = Math.Min((y * 2) + 1, sourceHeight - 1);
            for (int x = 0; x < width; x++)
            {
                int x0 = Math.Min(x * 2, sourceWidth - 1), x1 = Math.Min((x * 2) + 1, sourceWidth - 1);
                int a = ((y0 * sourceWidth) + x0) * channels, b = ((y0 * sourceWidth) + x1) * channels;
                int c = ((y1 * sourceWidth) + x0) * channels, d = ((y1 * sourceWidth) + x1) * channels;
                int to = ((y * width) + x) * channels;

                for (int channel = 0; channel < channels; channel++)
                {
                    if (srgb && channel < colour)
                    {
                        float light = toLinear[source[a + channel]] + toLinear[source[b + channel]]
                            + toLinear[source[c + channel]] + toLinear[source[d + channel]];
                        destination[to + channel] = SrgbCurve.LinearToByte(light * 0.25f);
                    }
                    else
                    {
                        destination[to + channel] = (byte)((source[a + channel] + source[b + channel]
                            + source[c + channel] + source[d + channel] + 2) >> 2);
                    }
                }
            }
        });
    }

    /// <summary>Rebuilds each normal from its X and Y at unit length, stored as <see cref="NormalEncoding.Unsigned"/>.</summary>
    private static void Renormalize(byte[] pixels, int count, int channels)
    {
        for (int i = 0; i < count * channels; i += channels)
        {
            float x = (pixels[i] / 127.5f) - 1f, y = (pixels[i + 1] / 127.5f) - 1f;
            float z = MathF.Sqrt(MathF.Max(0f, 1f - (x * x) - (y * y)));
            float length = MathF.Sqrt((x * x) + (y * y) + (z * z));
            if (length < 1e-6f)
            {
                x = 0;
                y = 0;
                z = 1;
                length = 1;
            }

            pixels[i] = Encode(x / length);
            pixels[i + 1] = Encode(y / length);
            pixels[i + 2] = Encode(z / length);
        }
    }

    /// <summary>The fraction of pixels whose alpha, scaled and capped at one, passes an alpha test at <paramref name="cutoff"/>.</summary>
    private static float Coverage(byte[] pixels, int count, int channels, float cutoff, float scale)
    {
        int passed = 0;
        for (int i = channels - 1; i < count * channels; i += channels)
            if (MathF.Min(1f, pixels[i] / 255f * scale) >= cutoff)
                passed++;
        return passed / (float)count;
    }

    /// <summary>Scales alpha so the alpha test at <paramref name="cutoff"/> passes as many pixels as <paramref name="target"/> says.</summary>
    private static void KeepCoverage(byte[] pixels, int count, int channels, float cutoff, float target)
    {
        float low = 0f, high = 8f;
        for (int step = 0; step < 16; step++)
        {
            float middle = (low + high) * 0.5f;
            if (Coverage(pixels, count, channels, cutoff, middle) < target)
                low = middle;
            else
                high = middle;
        }

        float scale = (low + high) * 0.5f;
        for (int i = channels - 1; i < count * channels; i += channels)
            pixels[i] = (byte)Math.Clamp((int)((pixels[i] * scale) + 0.5f), 0, 255);
    }

    private static byte Encode(float value) => (byte)Math.Clamp((int)((((value * 0.5f) + 0.5f) * 255f) + 0.5f), 0, 255);
}
