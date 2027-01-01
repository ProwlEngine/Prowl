// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture;

/// <summary>How the stored samples in a file relate to colour, before any conversion to RGB.</summary>
public enum ColorModel
{
    /// <summary>Not determined.</summary>
    Unknown = 0,

    /// <summary>Single luminance channel.</summary>
    Grayscale,

    /// <summary>Red, green and blue components.</summary>
    Rgb,

    /// <summary>Palette indices into a colour table.</summary>
    Indexed,

    /// <summary>Luma plus two chroma difference channels, usually subsampled.</summary>
    YCbCr,

    /// <summary>Subtractive four channel process colour.</summary>
    Cmyk,

    /// <summary>Perceptual lightness with two opponent channels.</summary>
    Lab,

    /// <summary>Undemosaiced sensor samples behind a colour filter array.</summary>
    ColorFilterArray,

    /// <summary>Two channel luminance and subsampled chroma, as used by EXR luminance/chroma images.</summary>
    LuminanceChroma,
}
