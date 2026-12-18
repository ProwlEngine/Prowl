// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture;

/// <summary>
/// Layout of a decoded pixel buffer. Every value is interleaved, tightly packed and stored in
/// the machine's native endianness, so a row is exactly <c>Width * <see cref="PixelFormatInfo.BytesPerPixel"/></c>
/// bytes with no padding. Names list channels in memory order.
/// </summary>
public enum PixelFormat
{
    /// <summary>Unset or not yet known.</summary>
    Unknown = 0,

    /// <summary>Single 8 bit luminance channel.</summary>
    L8,

    /// <summary>8 bit luminance followed by 8 bit alpha.</summary>
    La8,

    /// <summary>Three 8 bit channels, red first.</summary>
    Rgb8,

    /// <summary>Four 8 bit channels, red first, alpha last.</summary>
    Rgba8,

    /// <summary>Single 16 bit luminance channel.</summary>
    L16,

    /// <summary>16 bit luminance followed by 16 bit alpha.</summary>
    La16,

    /// <summary>Three 16 bit channels, red first.</summary>
    Rgb16,

    /// <summary>Four 16 bit channels, red first, alpha last.</summary>
    Rgba16,

    /// <summary>Three IEEE 754 half precision channels, red first.</summary>
    RgbF16,

    /// <summary>Four IEEE 754 half precision channels, red first, alpha last.</summary>
    RgbaF16,

    /// <summary>Single IEEE 754 single precision luminance channel.</summary>
    LF32,

    /// <summary>Three IEEE 754 single precision channels, red first.</summary>
    RgbF32,

    /// <summary>Four IEEE 754 single precision channels, red first, alpha last.</summary>
    RgbaF32,
}
