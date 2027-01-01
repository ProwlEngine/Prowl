// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Encoders.Blocks;

/// <summary>Compresses one block of pixels, using scratch state owned by the calling thread.</summary>
internal interface IBlockEncoder
{
    /// <summary>The layout of the pixels <see cref="EncodeBlock"/> is handed.</summary>
    PixelFormat InputFormat => PixelFormat.Rgba8;

    /// <summary>
    /// Returns a per-thread state object.
    /// </summary>
    object CreateScratch();

    /// <summary>
    /// Performs block compression
    /// </summary>
    /// <param name="pixels">The uncompressed block of pixels in <see cref="InputFormat"/>, row by row.</param>
    /// <param name="output">A span to write the block-compressed data to.</param>
    /// <param name="scratch">The per-thread state.</param>
    void EncodeBlock(ReadOnlySpan<byte> pixels, Span<byte> output, object scratch);
}
