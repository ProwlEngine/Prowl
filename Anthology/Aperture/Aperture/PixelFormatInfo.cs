// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture;

/// <summary>Shape queries for a <see cref="PixelFormat"/>.</summary>
public static class PixelFormatInfo
{
    /// <summary>Number of colour channels, counting alpha.</summary>
    public static int ChannelCount(this PixelFormat format) => format switch
    {
        PixelFormat.L8 or PixelFormat.L16 or PixelFormat.LF32 => 1,
        PixelFormat.La8 or PixelFormat.La16 => 2,
        PixelFormat.Rgb8 or PixelFormat.Rgb16 or PixelFormat.RgbF16 or PixelFormat.RgbF32 => 3,
        PixelFormat.Rgba8 or PixelFormat.Rgba16 or PixelFormat.RgbaF16 or PixelFormat.RgbaF32 => 4,
        _ => 0,
    };

    /// <summary>Storage size of one channel in bytes.</summary>
    public static int BytesPerChannel(this PixelFormat format) => format switch
    {
        PixelFormat.L8 or PixelFormat.La8 or PixelFormat.Rgb8 or PixelFormat.Rgba8 => 1,
        PixelFormat.L16 or PixelFormat.La16 or PixelFormat.Rgb16 or PixelFormat.Rgba16 => 2,
        PixelFormat.RgbF16 or PixelFormat.RgbaF16 => 2,
        PixelFormat.LF32 or PixelFormat.RgbF32 or PixelFormat.RgbaF32 => 4,
        _ => 0,
    };

    /// <summary>Storage size of one pixel in bytes.</summary>
    public static int BytesPerPixel(this PixelFormat format) => format.ChannelCount() * format.BytesPerChannel();

    /// <summary>Whether <paramref name="format"/> carries an alpha channel.</summary>
    public static bool HasAlpha(this PixelFormat format) => format switch
    {
        PixelFormat.La8 or PixelFormat.La16 or PixelFormat.Rgba8 or PixelFormat.Rgba16
            or PixelFormat.RgbaF16 or PixelFormat.RgbaF32 => true,
        _ => false,
    };

    /// <summary>Whether channels are floating point rather than normalised integers.</summary>
    public static bool IsFloatingPoint(this PixelFormat format) => format switch
    {
        PixelFormat.RgbF16 or PixelFormat.RgbaF16 or PixelFormat.LF32
            or PixelFormat.RgbF32 or PixelFormat.RgbaF32 => true,
        _ => false,
    };
}
