// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Runtime.InteropServices;

namespace Prowl.Aperture;

/// <summary>Converts colour between straight and premultiplied alpha.</summary>
internal static class AlphaConverter
{
    /// <summary>Multiplies or divides the colour of every pixel in a row of RGBA floats by its alpha.</summary>
    public static void ConvertRow(Span<float> rgba, bool premultiply)
    {
        for (int i = 0; i + 3 < rgba.Length; i += 4)
        {
            float alpha = rgba[i + 3];
            float scale = premultiply ? alpha : alpha > 0 ? 1f / alpha : 0f;
            rgba[i] *= scale;
            rgba[i + 1] *= scale;
            rgba[i + 2] *= scale;
        }
    }

    /// <summary>
    /// Multiplies or divides the colour of every pixel in a row of any layout by its alpha, in place, in linear light
    /// where the row is sRGB.
    /// </summary>
    /// <param name="row">The pixels, at least <paramref name="width"/> of them.</param>
    /// <param name="format">Layout of <paramref name="row"/>.</param>
    /// <param name="colorSpace">What the values in <paramref name="row"/> mean.</param>
    /// <param name="width">Number of pixels to convert.</param>
    /// <param name="premultiply">Whether to multiply by alpha rather than divide by it.</param>
    /// <param name="scratch">Working memory, at least four floats a pixel.</param>
    public static void ConvertRow(Span<byte> row, PixelFormat format, ColorSpace colorSpace, int width,
                                  bool premultiply, Span<float> scratch)
    {
        ColorSpace working = colorSpace == ColorSpace.Srgb ? ColorSpace.LinearSrgb : colorSpace;
        Span<float> floats = scratch[..(width * 4)];
        Span<byte> bytes = MemoryMarshal.AsBytes(floats);
        PixelConverter.ConvertRow(row, format, colorSpace, bytes, PixelFormat.RgbaF32, working, width);
        ConvertRow(floats, premultiply);
        PixelConverter.ConvertRow(bytes, PixelFormat.RgbaF32, working, row, format, colorSpace, width);
    }

    /// <summary>
    /// Multiplies the colour of every pixel in a row of linear RGBA floats by its alpha as sRGB values, for blending
    /// that works on those.
    /// </summary>
    public static void PremultiplyRowAsSrgb(Span<float> rgba)
    {
        for (int i = 0; i + 3 < rgba.Length; i += 4)
        {
            float alpha = rgba[i + 3];
            if (alpha == 1f)
                continue;

            for (int channel = i; channel < i + 3; channel++)
                rgba[channel] = SrgbCurve.ToLinear(SrgbCurve.ToSrgb(rgba[channel]) * alpha);
        }
    }

    /// <summary>
    /// Converts a frame's pixels in place to <paramref name="to"/>, in linear light where the frame is sRGB, and labels
    /// it so. A frame that does not say is taken as straight.
    /// </summary>
    public static void Convert(ImageFrame frame, AlphaMode to)
    {
        AlphaMode from = frame.Alpha == AlphaMode.Unspecified ? AlphaMode.Straight : frame.Alpha;
        if (from != to && frame.PixelFormat.HasAlpha())
        {
            PixelFormat format = frame.PixelFormat;
            ColorSpace stored = frame.ColorSpace;
            int width = frame.Width;
            float[] buffer = BufferPool.Floats.Rent(width * 4);
            try
            {
                for (int y = 0; y < frame.Height; y++)
                    ConvertRow(frame.GetRow(y), format, stored, width, to == AlphaMode.Premultiplied, buffer);
            }
            finally
            {
                BufferPool.Floats.Return(buffer);
            }
        }

        frame.Alpha = to;
    }
}
