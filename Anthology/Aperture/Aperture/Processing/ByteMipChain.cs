// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Processing;

/// <summary>
/// Processes eight-bit pixels without leaving bytes, for a pipeline that at most renormalizes, builds a box-filtered
/// mip chain and widens the format, once operations that keep every pixel are set aside. It skips the trip through the
/// float working format, at the cost of rounding each level to bytes before filtering the next, and agrees with the
/// float path to within one step.
/// </summary>
internal static class ByteMipChain
{
    /// <summary>What the byte path does to each surface: the mip chain to build, if any, and whether to renormalize.</summary>
    public readonly record struct Work(BuildMipChainOperation? Mips, bool Normals);

    /// <summary>
    /// The work a pipeline comes to on this path, or <c>null</c> when it needs the float path. The operations must
    /// already have been planned from <paramref name="info"/>, the description of a surface in <paramref name="format"/>,
    /// and <paramref name="output"/> resolved from that.
    /// </summary>
    public static Work? Match(ImageOperation[] operations, WorkingSurfaceInfo info, PixelFormat format, OutputSpecification output)
    {
        if (!IsByteFormat(format) || !Widens(format, output.PixelFormat))
            return null;

        BuildMipChainOperation? mips = null;
        bool normals = false;
        foreach (ImageOperation operation in operations)
        {
            // Converting the input takes the float path.
            if (ImageProcessor.InputFor(operation, info) != info)
                return null;

            WorkingSurfaceInfo next = operation.GetOutputInfo(info);
            if (operation.CanSkip(info))
            {
                info = next;
                continue;
            }

            switch (operation)
            {
                // Renormalizing rebuilds a normal from X and Y, read as stored.
                case RenormalizeOperation { Encoding: NormalEncoding.Unsigned } when !normals && format.ChannelCount() >= 3
                                                                                     && info.ColorSpace != ColorSpace.Srgb:
                    normals = true;
                    break;

                case BuildMipChainOperation { Filter: MipmapFilter.Box } chain:
                    mips = chain;
                    break;

                default:
                    return null;
            }

            info = next;
        }

        // Storing colour under another curve, or with alpha multiplied in or divided out, changes every byte.
        return info.ColorSpace == output.ColorSpace && !output.ChangesAlpha(info) ? new Work(mips, normals) : null;
    }

    /// <summary>
    /// Every level of one surface, level zero first, each a packed buffer of <paramref name="output"/> pixels rented
    /// from the pool: one level without <paramref name="mips"/>, a full chain with it. With <paramref name="normals"/>,
    /// every level is renormalized, level zero included.
    /// </summary>
    public static List<(byte[] Pixels, int Width, int Height)> Build(ImageFrame frame, BuildMipChainOperation? mips,
                                                                     ColorSpace colorSpace, bool normals, PixelFormat output)
    {
        List<(byte[] Pixels, int Width, int Height)> levels = BuildLevels(frame, mips, colorSpace, normals);
        if (output == frame.PixelFormat)
            return levels;

        try
        {
            for (int i = 0; i < levels.Count; i++)
            {
                (byte[] pixels, int width, int height) = levels[i];
                levels[i] = (Widen(pixels, width, height, frame.PixelFormat, output), width, height);
                BufferPool.Bytes.Return(pixels);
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

    private static bool IsByteFormat(PixelFormat format) =>
        format is PixelFormat.L8 or PixelFormat.La8 or PixelFormat.Rgb8 or PixelFormat.Rgba8;

    /// <summary>Whether storing <paramref name="from"/> pixels as <paramref name="to"/> keeps every channel as it is.</summary>
    private static bool Widens(PixelFormat from, PixelFormat to) => from == to || (from, to) switch
    {
        (PixelFormat.L8, PixelFormat.La8 or PixelFormat.Rgb8 or PixelFormat.Rgba8) => true,
        (PixelFormat.La8 or PixelFormat.Rgb8, PixelFormat.Rgba8) => true,
        _ => false,
    };

    /// <summary>A new pooled buffer holding a packed level in a wider format.</summary>
    private static byte[] Widen(byte[] pixels, int width, int height, PixelFormat from, PixelFormat to)
    {
        int fromStride = width * from.BytesPerPixel(), toStride = width * to.BytesPerPixel();
        byte[] wide = BufferPool.Bytes.Rent(toStride * height);
        WorkingSurface.ForEachRow(height, (long)width * height >= 1 << 16, y =>
            PixelConverter.ConvertRow(pixels.AsSpan(y * fromStride, fromStride), from, wide.AsSpan(y * toStride, toStride), to, width));
        return wide;
    }

    /// <summary>The levels of one surface in its own format, as <see cref="Build"/> describes.</summary>
    private static List<(byte[] Pixels, int Width, int Height)> BuildLevels(ImageFrame frame, BuildMipChainOperation? mips,
                                                                            ColorSpace colorSpace, bool normals)
    {
        PixelFormat format = frame.PixelFormat;
        int channels = format.ChannelCount();
        int colour = format.HasAlpha() ? channels - 1 : channels;
        bool srgb = colorSpace == ColorSpace.Srgb;
        float? cutoff = format.HasAlpha() ? mips?.CoverageCutoff : null;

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

            while (mips is not null && (width > 1 || height > 1))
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
        // Alpha that already gives the target coverage, as fully opaque alpha does, is left alone.
        if (Coverage(pixels, count, channels, cutoff, 1f) == target)
            return;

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
