// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Buffers;
using System.Runtime.InteropServices;

namespace Prowl.Aperture.Decoders.Dds;

/// <summary>The block compressed layouts this library can expand.</summary>
internal enum BlockKind : byte
{
    None,
    Bc1,
    Bc2,
    Bc3,
    Bc4,
    Bc5,
    Bc6h,
    Bc7,
    Astc,
}

/// <summary>
/// Everything needed to expand a surface of blocks: which layout it is, how big a block is, and
/// the variations a DDS file can state that a <see cref="TextureFormat"/> cannot.
/// </summary>
/// <param name="Kind">The block layout.</param>
/// <param name="BlockWidth">Pixels a block covers across.</param>
/// <param name="BlockHeight">Pixels a block covers down.</param>
/// <param name="Signed">Whether BC4, BC5 or BC6H values are signed.</param>
/// <param name="Premultiplied">Whether BC2 or BC3 colour has alpha multiplied into it.</param>
/// <param name="RedInAlpha">Whether a BC3 block stores red in its alpha channel.</param>
internal readonly record struct BlockLayout(BlockKind Kind, int BlockWidth, int BlockHeight, bool Signed = false,
                                            bool Premultiplied = false, bool RedInAlpha = false)
{
    /// <summary>Bytes one block occupies.</summary>
    public int BytesPerBlock => Kind is BlockKind.Bc1 or BlockKind.Bc4 ? 8 : 16;

    /// <summary>The layout a block expands into without losing channels or precision.</summary>
    public PixelFormat NaturalFormat => Kind switch
    {
        BlockKind.Bc4 => PixelFormat.L8,
        BlockKind.Bc5 => PixelFormat.Rgb8,
        BlockKind.Bc6h => PixelFormat.RgbF16,
        _ => RedInAlpha ? PixelFormat.Rgb8 : PixelFormat.Rgba8,
    };

    /// <summary>Finds the block layout a <see cref="TextureFormat"/> names, or false for any other layout.</summary>
    public static bool TryFrom(TextureFormat format, out BlockLayout layout)
    {
        BlockKind kind = format switch
        {
            TextureFormat.Bc1Unorm or TextureFormat.Bc1UnormSrgb => BlockKind.Bc1,
            TextureFormat.Bc2Unorm or TextureFormat.Bc2UnormSrgb => BlockKind.Bc2,
            TextureFormat.Bc3Unorm or TextureFormat.Bc3UnormSrgb => BlockKind.Bc3,
            TextureFormat.Bc4Unorm or TextureFormat.Bc4Snorm => BlockKind.Bc4,
            TextureFormat.Bc5Unorm or TextureFormat.Bc5Snorm => BlockKind.Bc5,
            TextureFormat.Bc6hUf16 or TextureFormat.Bc6hSf16 => BlockKind.Bc6h,
            TextureFormat.Bc7Unorm or TextureFormat.Bc7UnormSrgb => BlockKind.Bc7,
            _ => BlockKind.None,
        };

        if (kind != BlockKind.None)
        {
            bool signed = format is TextureFormat.Bc4Snorm or TextureFormat.Bc5Snorm or TextureFormat.Bc6hSf16;
            layout = new BlockLayout(kind, 4, 4, signed);
            return true;
        }

        (int width, int height) = format switch
        {
            TextureFormat.Astc4x4Unorm or TextureFormat.Astc4x4UnormSrgb => (4, 4),
            TextureFormat.Astc5x4Unorm or TextureFormat.Astc5x4UnormSrgb => (5, 4),
            TextureFormat.Astc5x5Unorm or TextureFormat.Astc5x5UnormSrgb => (5, 5),
            TextureFormat.Astc6x5Unorm or TextureFormat.Astc6x5UnormSrgb => (6, 5),
            TextureFormat.Astc6x6Unorm or TextureFormat.Astc6x6UnormSrgb => (6, 6),
            TextureFormat.Astc8x5Unorm or TextureFormat.Astc8x5UnormSrgb => (8, 5),
            TextureFormat.Astc8x6Unorm or TextureFormat.Astc8x6UnormSrgb => (8, 6),
            TextureFormat.Astc8x8Unorm or TextureFormat.Astc8x8UnormSrgb => (8, 8),
            TextureFormat.Astc10x5Unorm or TextureFormat.Astc10x5UnormSrgb => (10, 5),
            TextureFormat.Astc10x6Unorm or TextureFormat.Astc10x6UnormSrgb => (10, 6),
            TextureFormat.Astc10x8Unorm or TextureFormat.Astc10x8UnormSrgb => (10, 8),
            TextureFormat.Astc10x10Unorm or TextureFormat.Astc10x10UnormSrgb => (10, 10),
            TextureFormat.Astc12x10Unorm or TextureFormat.Astc12x10UnormSrgb => (12, 10),
            TextureFormat.Astc12x12Unorm or TextureFormat.Astc12x12UnormSrgb => (12, 12),
            _ => (0, 0),
        };

        layout = width != 0 ? new BlockLayout(BlockKind.Astc, width, height) : default;
        return width != 0;
    }
}

/// <summary>
/// Expands a surface of blocks into any <see cref="PixelFormat"/>. Each row of blocks is expanded
/// into its <see cref="BlockLayout.NaturalFormat"/> first and converted a row at a time from there,
/// so the block code only ever writes one layout per kind.
/// </summary>
internal static class BlockDecoder
{
    /// <summary>
    /// Expands <paramref name="blocks"/> into rows of <paramref name="format"/> pixels
    /// <paramref name="stride"/> bytes apart, bottom row first when <paramref name="flip"/> is set.
    /// Returns false when <paramref name="blocks"/> is too short for the surface.
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<byte> blocks, in BlockLayout layout, int width, int height,
                                 Span<byte> destination, int stride, PixelFormat format, bool flip)
    {
        int blockWidth = layout.BlockWidth;
        int blockHeight = layout.BlockHeight;
        int bytesPerBlock = layout.BytesPerBlock;

        if (blockWidth <= 0 || blockHeight <= 0 || width <= 0 || height <= 0)
            return false;

        int across = (width + blockWidth - 1) / blockWidth;
        int down = (height + blockHeight - 1) / blockHeight;

        if ((long)across * down * bytesPerBlock > blocks.Length)
            return false;

        PixelFormat natural = layout.NaturalFormat;
        int naturalBytes = natural.BytesPerPixel();
        int stripStride = across * blockWidth * naturalBytes;
        int stripLength = stripStride * blockHeight;
        int rowBytes = width * format.BytesPerPixel();

        byte[] rented = ArrayPool<byte>.Shared.Rent(stripLength);
        try
        {
            Span<byte> strip = rented.AsSpan(0, stripLength);
            Span<uint> colours = stackalloc uint[12 * 12];
            Span<ushort> halves = stackalloc ushort[16 * 3];
            Span<byte> first = stackalloc byte[16];
            Span<byte> second = stackalloc byte[16];

            for (int blockY = 0; blockY < down; blockY++)
            {
                for (int blockX = 0; blockX < across; blockX++)
                {
                    ReadOnlySpan<byte> block = blocks.Slice(((blockY * across) + blockX) * bytesPerBlock, bytesPerBlock);
                    int left = blockX * blockWidth * naturalBytes;

                    if (layout.Kind == BlockKind.Bc6h)
                    {
                        Bc6h.Decode(block, layout.Signed, halves);
                        for (int y = 0; y < 4; y++)
                            MemoryMarshal.AsBytes(halves.Slice(y * 12, 12)).CopyTo(strip[((y * stripStride) + left)..]);

                        continue;
                    }

                    Expand(layout, block, colours, first, second);
                    WriteColours(colours, blockWidth, blockHeight, natural, strip, stripStride, left);
                }

                for (int y = 0; y < blockHeight; y++)
                {
                    int row = (blockY * blockHeight) + y;
                    if (row >= height)
                        break;

                    int target = flip ? height - 1 - row : row;
                    PixelConverter.ConvertRow(strip.Slice(y * stripStride, width * naturalBytes), natural,
                                              destination.Slice(target * stride, rowBytes), format, width);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        return true;
    }

    /// <summary>Writes one block of packed ARGB colours into the strip in the given 8 bit layout.</summary>
    private static void WriteColours(ReadOnlySpan<uint> colours, int blockWidth, int blockHeight, PixelFormat natural,
                                     Span<byte> strip, int stripStride, int left)
    {
        int channels = natural.ChannelCount();

        for (int y = 0; y < blockHeight; y++)
        {
            Span<byte> line = strip.Slice((y * stripStride) + left, blockWidth * channels);

            for (int x = 0; x < blockWidth; x++)
            {
                uint colour = colours[(y * blockWidth) + x];
                int to = x * channels;

                line[to] = (byte)(colour >> 16);
                if (channels == 1)
                    continue;

                line[to + 1] = (byte)(colour >> 8);
                line[to + 2] = (byte)colour;

                if (channels == 4)
                    line[to + 3] = (byte)(colour >> 24);
            }
        }
    }

    /// <summary>
    /// Expands one block into packed ARGB colours. The BC layouts differ only in what precedes the
    /// colour block and what the result stands for: an alpha channel, a single channel on its own,
    /// or two channels that together describe a direction.
    /// </summary>
    private static void Expand(in BlockLayout layout, ReadOnlySpan<byte> block, Span<uint> colours,
                               Span<byte> alpha, Span<byte> second)
    {
        switch (layout.Kind)
        {
            case BlockKind.Bc1:
                BlockCompression.DecodeColour(block, colours, allowTransparent: true);
                return;

            case BlockKind.Bc2:
                BlockCompression.DecodeSharpAlpha(block, alpha);
                BlockCompression.DecodeColour(block[8..], colours, allowTransparent: false);
                Combine(colours, alpha);
                if (layout.Premultiplied)
                    Separate(colours);
                return;

            case BlockKind.Bc3:
                BlockCompression.DecodeAlpha(block, alpha, signed: false);
                BlockCompression.DecodeColour(block[8..], colours, allowTransparent: false);
                Combine(colours, alpha);
                if (layout.Premultiplied)
                    Separate(colours);
                if (layout.RedInAlpha)
                    MoveAlphaToRed(colours);
                return;

            case BlockKind.Bc4:
                BlockCompression.DecodeAlpha(block, alpha, layout.Signed);
                for (int i = 0; i < 16; i++)
                    colours[i] = 0xFF000000u | (alpha[i] * 0x00010101u);
                return;

            case BlockKind.Bc5:
                // A direction with its third component left to the renderer, so blue is zero.
                BlockCompression.DecodeAlpha(block, alpha, layout.Signed);
                BlockCompression.DecodeAlpha(block[8..], second, layout.Signed);
                uint blue = layout.Signed ? 128u : 0u;
                for (int i = 0; i < 16; i++)
                    colours[i] = 0xFF000000u | ((uint)alpha[i] << 16) | ((uint)second[i] << 8) | blue;
                return;

            case BlockKind.Bc7:
                Bc7.Decode(block, colours);
                return;

            case BlockKind.Astc:
                Astc.Decode(block, layout.BlockWidth, layout.BlockHeight, colours);
                return;
        }
    }

    /// <summary>Puts the red channel back where it belongs and makes the pixel opaque.</summary>
    private static void MoveAlphaToRed(Span<uint> colours)
    {
        for (int i = 0; i < 16; i++)
            colours[i] = 0xFF000000u | ((colours[i] >> 24) << 16) | (colours[i] & 0x0000FFFF);
    }

    /// <summary>Divides an alpha back out of the colour it was multiplied into.</summary>
    private static void Separate(Span<uint> colours)
    {
        for (int i = 0; i < 16; i++)
        {
            uint alpha = colours[i] >> 24;

            // Multiplied by nothing leaves nothing to recover, so the colour stands.
            if (alpha is 0 or 255)
                continue;

            uint result = alpha << 24;
            for (int shift = 0; shift <= 16; shift += 8)
            {
                uint value = (colours[i] >> shift) & 255;
                result |= Math.Min(255u, value * 255 / alpha) << shift;
            }

            colours[i] = result;
        }
    }

    private static void Combine(Span<uint> colours, ReadOnlySpan<byte> alpha)
    {
        for (int i = 0; i < 16; i++)
            colours[i] = (colours[i] & 0x00FFFFFF) | ((uint)alpha[i] << 24);
    }
}
