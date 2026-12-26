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
            ColorSpace working = stored == ColorSpace.Srgb ? ColorSpace.LinearSrgb : stored;
            int width = frame.Width;
            float[] buffer = BufferPool.Floats.Rent(width * 4);
            try
            {
                Span<float> floats = buffer.AsSpan(0, width * 4);
                Span<byte> bytes = MemoryMarshal.AsBytes(floats);
                for (int y = 0; y < frame.Height; y++)
                {
                    Span<byte> row = frame.GetRow(y);
                    PixelConverter.ConvertRow(row, format, stored, bytes, PixelFormat.RgbaF32, working, width);
                    ConvertRow(floats, to == AlphaMode.Premultiplied);
                    PixelConverter.ConvertRow(bytes, PixelFormat.RgbaF32, working, row, format, stored, width);
                }
            }
            finally
            {
                BufferPool.Floats.Return(buffer);
            }
        }

        frame.Alpha = to;
    }
}
