// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture;

/// <summary>
/// The arrangement of bytes a texture is stored in, numbered as DXGI numbers them, which every
/// graphics API publishes a mapping from. A file written the older way names its layout with four
/// letters or channel masks; where that is the same arrangement of bits it is reported as this
/// one. Anything unlisted reports <see cref="Unknown"/> and still hands back its bytes.
/// </summary>
public enum TextureFormat : uint
{
    /// <summary>No layout this library can name, though the bytes are still there.</summary>
    Unknown = 0,

    /// <summary>Red, green, blue and alpha at 32 bits each, floating point.</summary>
    R32G32B32A32Float = 2,

    /// <summary>Red, green, blue and alpha at 32 bits each, unsigned integers.</summary>
    R32G32B32A32Uint = 3,

    /// <summary>Red, green and blue at 32 bits each, floating point.</summary>
    R32G32B32Float = 6,

    /// <summary>Red, green, blue and alpha at 16 bits each, floating point.</summary>
    R16G16B16A16Float = 10,

    /// <summary>Red, green, blue and alpha at 16 bits each, normalised.</summary>
    R16G16B16A16Unorm = 11,

    /// <summary>Red and green at 32 bits each, floating point.</summary>
    R32G32Float = 16,

    /// <summary>Red, green, blue and alpha at 10, 10, 10 and 2 bits, normalised.</summary>
    R10G10B10A2Unorm = 24,

    /// <summary>Red, green and blue packed into 32 bits as unsigned floats of 11, 11 and 10 bits.</summary>
    R11G11B10Float = 26,

    /// <summary>Red, green, blue and alpha at 8 bits each, normalised.</summary>
    R8G8B8A8Unorm = 28,

    /// <summary>Red, green, blue and alpha at 8 bits each, normalised, sRGB encoded.</summary>
    R8G8B8A8UnormSrgb = 29,

    /// <summary>Red, green, blue and alpha at 8 bits each, signed normalised.</summary>
    R8G8B8A8Snorm = 31,

    /// <summary>Red and green at 16 bits each, floating point.</summary>
    R16G16Float = 34,

    /// <summary>Red and green at 16 bits each, normalised.</summary>
    R16G16Unorm = 35,

    /// <summary>Red at 32 bits, floating point.</summary>
    R32Float = 41,

    /// <summary>Red and green at 8 bits each, normalised.</summary>
    R8G8Unorm = 49,

    /// <summary>Red at 16 bits, floating point.</summary>
    R16Float = 54,

    /// <summary>Red at 16 bits, normalised.</summary>
    R16Unorm = 56,

    /// <summary>Red at 8 bits, normalised.</summary>
    R8Unorm = 61,

    /// <summary>Alpha at 8 bits, normalised.</summary>
    A8Unorm = 65,

    /// <summary>Red, green and blue packed into 32 bits as nine bit mantissas with a shared five bit exponent.</summary>
    R9G9B9E5SharedExponent = 67,

    /// <summary>Pairs of pixels sharing red and blue, in the byte order red, green, blue, green.</summary>
    R8G8B8G8Unorm = 68,

    /// <summary>Pairs of pixels sharing red and blue, in the byte order green, red, green, blue.</summary>
    G8R8G8B8Unorm = 69,

    /// <summary>BC1 (DXT1) blocks: colour with one bit alpha.</summary>
    Bc1Unorm = 71,

    /// <summary>BC1 (DXT1) blocks: colour with one bit alpha, sRGB encoded.</summary>
    Bc1UnormSrgb = 72,

    /// <summary>BC2 (DXT3) blocks: colour with four bit alpha.</summary>
    Bc2Unorm = 74,

    /// <summary>BC2 (DXT3) blocks: colour with four bit alpha, sRGB encoded.</summary>
    Bc2UnormSrgb = 75,

    /// <summary>BC3 (DXT5) blocks: colour with interpolated alpha.</summary>
    Bc3Unorm = 77,

    /// <summary>BC3 (DXT5) blocks: colour with interpolated alpha, sRGB encoded.</summary>
    Bc3UnormSrgb = 78,

    /// <summary>BC4 blocks: red alone, unsigned.</summary>
    Bc4Unorm = 80,

    /// <summary>BC4 blocks: red alone, signed.</summary>
    Bc4Snorm = 81,

    /// <summary>BC5 blocks: red and green, unsigned.</summary>
    Bc5Unorm = 83,

    /// <summary>BC5 blocks: red and green, signed.</summary>
    Bc5Snorm = 84,

    /// <summary>Blue, green and red at 5, 6 and 5 bits, normalised.</summary>
    B5G6R5Unorm = 85,

    /// <summary>Blue, green, red and alpha at 5, 5, 5 and 1 bits, normalised.</summary>
    B5G5R5A1Unorm = 86,

    /// <summary>Blue, green, red and alpha at 8 bits each, normalised.</summary>
    B8G8R8A8Unorm = 87,

    /// <summary>Blue, green and red at 8 bits each, normalised, with 8 bits unused.</summary>
    B8G8R8X8Unorm = 88,

    /// <summary>Blue, green, red and alpha at 8 bits each, normalised, sRGB encoded.</summary>
    B8G8R8A8UnormSrgb = 91,

    /// <summary>BC6H blocks: red, green and blue as unsigned half floats.</summary>
    Bc6hUf16 = 95,

    /// <summary>BC6H blocks: red, green and blue as signed half floats.</summary>
    Bc6hSf16 = 96,

    /// <summary>BC7 blocks: high quality colour with optional alpha.</summary>
    Bc7Unorm = 98,

    /// <summary>BC7 blocks: high quality colour with optional alpha, sRGB encoded.</summary>
    Bc7UnormSrgb = 99,

    /// <summary>Blue, green, red and alpha at 4 bits each, normalised.</summary>
    B4G4R4A4Unorm = 115,

    /// <summary>ASTC blocks of 4 by 4 pixels, not sRGB encoded.</summary>
    Astc4x4Unorm = 134,

    /// <summary>ASTC blocks of 4 by 4 pixels, sRGB encoded.</summary>
    Astc4x4UnormSrgb = 135,

    /// <summary>ASTC blocks of 5 by 4 pixels, not sRGB encoded.</summary>
    Astc5x4Unorm = 138,

    /// <summary>ASTC blocks of 5 by 4 pixels, sRGB encoded.</summary>
    Astc5x4UnormSrgb = 139,

    /// <summary>ASTC blocks of 5 by 5 pixels, not sRGB encoded.</summary>
    Astc5x5Unorm = 142,

    /// <summary>ASTC blocks of 5 by 5 pixels, sRGB encoded.</summary>
    Astc5x5UnormSrgb = 143,

    /// <summary>ASTC blocks of 6 by 5 pixels, not sRGB encoded.</summary>
    Astc6x5Unorm = 146,

    /// <summary>ASTC blocks of 6 by 5 pixels, sRGB encoded.</summary>
    Astc6x5UnormSrgb = 147,

    /// <summary>ASTC blocks of 6 by 6 pixels, not sRGB encoded.</summary>
    Astc6x6Unorm = 150,

    /// <summary>ASTC blocks of 6 by 6 pixels, sRGB encoded.</summary>
    Astc6x6UnormSrgb = 151,

    /// <summary>ASTC blocks of 8 by 5 pixels, not sRGB encoded.</summary>
    Astc8x5Unorm = 154,

    /// <summary>ASTC blocks of 8 by 5 pixels, sRGB encoded.</summary>
    Astc8x5UnormSrgb = 155,

    /// <summary>ASTC blocks of 8 by 6 pixels, not sRGB encoded.</summary>
    Astc8x6Unorm = 158,

    /// <summary>ASTC blocks of 8 by 6 pixels, sRGB encoded.</summary>
    Astc8x6UnormSrgb = 159,

    /// <summary>ASTC blocks of 8 by 8 pixels, not sRGB encoded.</summary>
    Astc8x8Unorm = 162,

    /// <summary>ASTC blocks of 8 by 8 pixels, sRGB encoded.</summary>
    Astc8x8UnormSrgb = 163,

    /// <summary>ASTC blocks of 10 by 5 pixels, not sRGB encoded.</summary>
    Astc10x5Unorm = 166,

    /// <summary>ASTC blocks of 10 by 5 pixels, sRGB encoded.</summary>
    Astc10x5UnormSrgb = 167,

    /// <summary>ASTC blocks of 10 by 6 pixels, not sRGB encoded.</summary>
    Astc10x6Unorm = 170,

    /// <summary>ASTC blocks of 10 by 6 pixels, sRGB encoded.</summary>
    Astc10x6UnormSrgb = 171,

    /// <summary>ASTC blocks of 10 by 8 pixels, not sRGB encoded.</summary>
    Astc10x8Unorm = 174,

    /// <summary>ASTC blocks of 10 by 8 pixels, sRGB encoded.</summary>
    Astc10x8UnormSrgb = 175,

    /// <summary>ASTC blocks of 10 by 10 pixels, not sRGB encoded.</summary>
    Astc10x10Unorm = 178,

    /// <summary>ASTC blocks of 10 by 10 pixels, sRGB encoded.</summary>
    Astc10x10UnormSrgb = 179,

    /// <summary>ASTC blocks of 12 by 10 pixels, not sRGB encoded.</summary>
    Astc12x10Unorm = 182,

    /// <summary>ASTC blocks of 12 by 10 pixels, sRGB encoded.</summary>
    Astc12x10UnormSrgb = 183,

    /// <summary>ASTC blocks of 12 by 12 pixels, not sRGB encoded.</summary>
    Astc12x12Unorm = 186,

    /// <summary>ASTC blocks of 12 by 12 pixels, sRGB encoded.</summary>
    Astc12x12UnormSrgb = 187,
}
