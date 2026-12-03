// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Aperture.Decoders.Dds;
using Prowl.Aperture.Encoders.Blocks;

namespace Prowl.Aperture;

/// <summary>How long a block encoder searches for the best block. The output size never changes.</summary>
public enum TextureEncodeQuality
{
    /// <summary>A quick search, for previews and iteration.</summary>
    Fast,

    /// <summary>Most of the quality of a thorough search at a fraction of the time.</summary>
    Balanced,

    /// <summary>Searches far more candidates per block, for final builds.</summary>
    Thorough,
}

/// <summary>Settings for <see cref="TextureEncoder"/>.</summary>
public sealed class TextureEncodeOptions
{
    /// <summary>The settings used when a caller passes none.</summary>
    public static TextureEncodeOptions Default { get; } = new();

    public TextureEncodeQuality Quality { get; set; } = TextureEncodeQuality.Balanced;

    /// <summary>Threads used across rows of blocks. Zero or less uses every core.</summary>
    public int MaxDegreeOfParallelism { get; set; }
}

/// <summary>
/// Compresses pixels into the block layouts a GPU samples directly. BC1 keeps alpha as a one bit
/// cutout below 128, BC3 keeps full alpha, BC4 stores red, BC5 stores red and green, BC6H stores
/// red, green and blue as half floats (unsigned values clamp at zero, and infinities clamp to the
/// largest finite half), BC7 stores all four channels at higher quality, and ASTC stores all four
/// channels at any of its block sizes.
/// Each layout reads its pixels in the <see cref="PixelFormat"/> reported by
/// <see cref="GetSourceFormat(TextureFormat)"/>; pixels in any other layout are converted a row of
/// blocks at a time on the way in.
/// </summary>
public static class TextureEncoder
{
    /// <summary>Whether <paramref name="format"/> can be written.</summary>
    /// <param name="format">The layout to check.</param>
    /// <returns><c>true</c> if pixels can be compressed into <paramref name="format"/>; otherwise <c>false</c>.</returns>
    public static bool CanEncode(TextureFormat format) =>
        BlockLayout.TryFrom(format, out BlockLayout layout) && layout.Kind switch
        {
            BlockKind.Bc1 or BlockKind.Bc3 or BlockKind.Bc7 or BlockKind.Astc => true,
            BlockKind.Bc4 or BlockKind.Bc5 => !layout.Signed,
            BlockKind.Bc6h => true,
            _ => false,
        };

    /// <summary>
    /// The layout the block encoder for <paramref name="format"/> works in. Pixels already in this
    /// layout are read in place; any other layout is converted first.
    /// </summary>
    /// <param name="format">The block compressed layout to encode to.</param>
    /// <returns>The working layout, or <see cref="PixelFormat.Unknown"/> where <paramref name="format"/> cannot be encoded.</returns>
    public static PixelFormat GetSourceFormat(TextureFormat format) =>
        !CanEncode(format) ? PixelFormat.Unknown
        : format is TextureFormat.Bc6hUf16 or TextureFormat.Bc6hSf16 ? PixelFormat.RgbF16
        : PixelFormat.Rgba8;

    /// <summary>Pixels a block of <paramref name="format"/> covers, and the bytes it takes.</summary>
    /// <param name="format">The layout to describe.</param>
    /// <param name="blockWidth">Pixels a block covers across.</param>
    /// <param name="blockHeight">Pixels a block covers down.</param>
    /// <param name="bytesPerBlock">Bytes one block occupies.</param>
    /// <returns><c>true</c> if <paramref name="format"/> is block compressed; otherwise <c>false</c>.</returns>
    public static bool TryGetBlockInfo(TextureFormat format, out int blockWidth, out int blockHeight, out int bytesPerBlock)
    {
        if (BlockLayout.TryFrom(format, out BlockLayout layout))
        {
            blockWidth = layout.BlockWidth;
            blockHeight = layout.BlockHeight;
            bytesPerBlock = layout.BytesPerBlock;
            return true;
        }

        blockWidth = 0;
        blockHeight = 0;
        bytesPerBlock = 0;
        return false;
    }

    /// <summary>Bytes one surface of <paramref name="format"/> takes, edge blocks included.</summary>
    /// <param name="format">The block compressed layout.</param>
    /// <param name="width">Width of the surface in pixels.</param>
    /// <param name="height">Height of the surface in pixels.</param>
    /// <returns>The size of the compressed surface in bytes.</returns>
    /// <exception cref="NotSupportedException"><paramref name="format"/> is not block compressed.</exception>
    public static int GetEncodedSize(TextureFormat format, int width, int height)
    {
        if (!TryGetBlockInfo(format, out int blockWidth, out int blockHeight, out int bytesPerBlock))
            throw new NotSupportedException($"{format} is not a block compressed layout.");

        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);

        long size = (((long)width + blockWidth - 1) / blockWidth) * (((long)height + blockHeight - 1) / blockHeight) * bytesPerBlock;
        if (size > Array.MaxLength)
            throw new ArgumentOutOfRangeException(nameof(width), $"A {width} by {height} surface needs {size} bytes, more than an array holds.");

        return (int)size;
    }

    /// <summary>Compresses tightly packed RGBA8 pixels into a new array.</summary>
    /// <param name="rgba">The pixels, top row first.</param>
    /// <param name="width">Width in pixels.</param>
    /// <param name="height">Height in pixels.</param>
    /// <param name="format">The block compressed layout to write.</param>
    /// <param name="options">Search settings, or null for <see cref="TextureEncodeOptions.Default"/>.</param>
    /// <returns>The compressed blocks.</returns>
    /// <exception cref="NotSupportedException"><paramref name="format"/> cannot be encoded.</exception>
    public static byte[] Encode(ReadOnlySpan<byte> rgba, int width, int height, TextureFormat format,
                                TextureEncodeOptions? options = null) =>
        Encode(rgba, width, height, PixelFormat.Rgba8, format, options);

    /// <summary>Compresses tightly packed pixels of any layout into a new array.</summary>
    /// <param name="pixels">The pixels, top row first.</param>
    /// <param name="width">Width in pixels.</param>
    /// <param name="height">Height in pixels.</param>
    /// <param name="sourceFormat">Layout of <paramref name="pixels"/>.</param>
    /// <param name="format">The block compressed layout to write.</param>
    /// <param name="options">Search settings, or null for <see cref="TextureEncodeOptions.Default"/>.</param>
    /// <returns>The compressed blocks.</returns>
    /// <exception cref="NotSupportedException"><paramref name="format"/> cannot be encoded.</exception>
    public static byte[] Encode(ReadOnlySpan<byte> pixels, int width, int height, PixelFormat sourceFormat,
                                TextureFormat format, TextureEncodeOptions? options = null)
    {
        if (sourceFormat == PixelFormat.Unknown)
            throw new ArgumentException("The source layout must be known.", nameof(sourceFormat));

        byte[] output = new byte[GetEncodedSize(format, width, height)];
        Encode(pixels, width, height, width * sourceFormat.BytesPerPixel(), sourceFormat, format, output, options);
        return output;
    }

    /// <summary>Compresses one frame, converting its pixels a row of blocks at a time where the encoder needs another layout.</summary>
    /// <param name="frame">The frame to compress.</param>
    /// <param name="format">The block compressed layout to write.</param>
    /// <param name="options">Search settings, or null for <see cref="TextureEncodeOptions.Default"/>.</param>
    /// <returns>The compressed blocks.</returns>
    /// <exception cref="NotSupportedException"><paramref name="format"/> cannot be encoded.</exception>
    public static byte[] Encode(ImageFrame frame, TextureFormat format, TextureEncodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(frame);

        byte[] output = new byte[GetEncodedSize(format, frame.Width, frame.Height)];
        Encode(frame.Pixels, frame.Width, frame.Height, frame.Stride, frame.PixelFormat, format, output, options);
        return output;
    }

    /// <summary>Compresses RGBA8 rows <paramref name="stride"/> bytes apart into <paramref name="destination"/>.</summary>
    /// <param name="rgba">The pixels, top row first.</param>
    /// <param name="width">Width in pixels.</param>
    /// <param name="height">Height in pixels.</param>
    /// <param name="stride">Bytes between the start of one row and the next in <paramref name="rgba"/>.</param>
    /// <param name="format">The block compressed layout to write.</param>
    /// <param name="destination">Receives the compressed blocks; at least <see cref="GetEncodedSize"/> bytes.</param>
    /// <param name="options">Search settings, or null for <see cref="TextureEncodeOptions.Default"/>.</param>
    /// <exception cref="NotSupportedException"><paramref name="format"/> cannot be encoded.</exception>
    public static void Encode(ReadOnlySpan<byte> rgba, int width, int height, int stride, TextureFormat format,
                              Span<byte> destination, TextureEncodeOptions? options = null) =>
        Encode(rgba, width, height, stride, PixelFormat.Rgba8, format, destination, options);

    /// <summary>Compresses rows of any layout <paramref name="stride"/> bytes apart into <paramref name="destination"/>.</summary>
    /// <param name="pixels">The pixels, top row first.</param>
    /// <param name="width">Width in pixels.</param>
    /// <param name="height">Height in pixels.</param>
    /// <param name="stride">Bytes between the start of one row and the next in <paramref name="pixels"/>.</param>
    /// <param name="sourceFormat">Layout of <paramref name="pixels"/>.</param>
    /// <param name="format">The block compressed layout to write.</param>
    /// <param name="destination">Receives the compressed blocks; at least <see cref="GetEncodedSize"/> bytes.</param>
    /// <param name="options">Search settings, or null for <see cref="TextureEncodeOptions.Default"/>.</param>
    /// <exception cref="NotSupportedException"><paramref name="format"/> cannot be encoded.</exception>
    public static unsafe void Encode(ReadOnlySpan<byte> pixels, int width, int height, int stride, PixelFormat sourceFormat,
                                     TextureFormat format, Span<byte> destination, TextureEncodeOptions? options = null)
    {
        if (!CanEncode(format))
            throw new NotSupportedException($"Encoding to {format} is not supported.");

        if (sourceFormat == PixelFormat.Unknown)
            throw new ArgumentException("The source layout must be known.", nameof(sourceFormat));

        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);

        long rowBytes = (long)width * sourceFormat.BytesPerPixel();
        if (stride < rowBytes)
            throw new ArgumentOutOfRangeException(nameof(stride), stride, $"A row of {width} pixels needs {rowBytes} bytes.");

        if (pixels.Length < ((long)stride * (height - 1)) + rowBytes)
            throw new ArgumentException("The source is smaller than the stated size.", nameof(pixels));

        int size = GetEncodedSize(format, width, height);
        if (destination.Length < size)
            throw new ArgumentException($"The destination needs {size} bytes.", nameof(destination));

        options ??= TextureEncodeOptions.Default;
        BlockLayout.TryFrom(format, out BlockLayout layout);

        IBlockEncoder encoder = layout.Kind switch
        {
            BlockKind.Bc1 => new Bc1BlockEncoder(options.Quality),
            BlockKind.Bc3 => new Bc3BlockEncoder(options.Quality),
            BlockKind.Bc4 => new Bc4BlockEncoder(options.Quality, 1),
            BlockKind.Bc5 => new Bc4BlockEncoder(options.Quality, 2),
            BlockKind.Bc6h => new Bc6hBlockEncoder(options.Quality, layout.Signed),
            BlockKind.Bc7 => new Bc7BlockEncoder(options.Quality),
            _ => AstcEncoder.For(layout.BlockWidth, layout.BlockHeight, options.Quality),
        };

        int across = (width + layout.BlockWidth - 1) / layout.BlockWidth;
        int down = (height + layout.BlockHeight - 1) / layout.BlockHeight;

        fixed (byte* source = pixels)
        fixed (byte* target = destination)
        {
            BlockJob job = new(source, stride, sourceFormat, width, height, target, across,
                               layout.BlockWidth, layout.BlockHeight, layout.BytesPerBlock, encoder);
            ParallelOptions parallel = new()
            {
                MaxDegreeOfParallelism = options.MaxDegreeOfParallelism > 0 ? options.MaxDegreeOfParallelism : -1,
            };

            Parallel.For(0, down, parallel, job.CreateScratch, job.Row, _ => { });
        }
    }

    /// <summary>
    /// One row of blocks per call, gathering each block with its edge pixels repeated. Where the
    /// source is not in the encoder's layout, the rows a block row covers are converted into a
    /// per-thread strip first.
    /// </summary>
    private sealed unsafe class BlockJob(byte* source, int stride, PixelFormat sourceFormat, int width, int height,
                                         byte* target, int across, int blockWidth, int blockHeight, int bytesPerBlock,
                                         IBlockEncoder encoder)
    {
        private readonly PixelFormat _input = encoder.InputFormat;
        private readonly int _pixelBytes = encoder.InputFormat.BytesPerPixel();

        /// <summary>Per-thread state: the encoder's scratch, and a strip for converted rows when one is needed.</summary>
        private sealed class Scratch(object encoder, byte[]? strip)
        {
            public object Encoder { get; } = encoder;

            public byte[]? Strip { get; } = strip;
        }

        /// <summary>Creates the state one worker thread reuses across rows.</summary>
        public object CreateScratch() => new Scratch(
            encoder.CreateScratch(),
            sourceFormat == _input ? null : new byte[(long)width * _pixelBytes * blockHeight]);

        /// <summary>Encodes every block in row <paramref name="blockY"/>.</summary>
        public object Row(int blockY, ParallelLoopState state, object scratch)
        {
            Scratch local = (Scratch)scratch;
            Span<byte> pixels = stackalloc byte[blockWidth * blockHeight * _pixelBytes];

            if (local.Strip is byte[] strip)
            {
                // Convert just the rows this block row covers, so the whole image is never copied.
                int firstRow = blockY * blockHeight;
                int count = Math.Min(blockHeight, height - firstRow);
                int stripStride = width * _pixelBytes;
                int sourceRowBytes = width * sourceFormat.BytesPerPixel();

                for (int y = 0; y < count; y++)
                {
                    ReadOnlySpan<byte> from = new(source + ((long)(firstRow + y) * stride), sourceRowBytes);
                    PixelConverter.ConvertRow(from, sourceFormat, strip.AsSpan(y * stripStride, stripStride), _input, width);
                }

                return EncodeRow(blockY, local, strip, stripStride, firstRow, firstRow + count - 1, pixels);
            }

            return EncodeRow(blockY, local, source, stride, 0, height - 1, pixels);
        }

        /// <summary>Encodes a row of blocks from a managed strip of converted rows.</summary>
        private object EncodeRow(int blockY, Scratch local, byte[] strip, int stripStride, int firstRow, int lastRow,
                                 Span<byte> pixels)
        {
            fixed (byte* rows = strip)
                return EncodeRow(blockY, local, rows, stripStride, firstRow, lastRow, pixels);
        }

        /// <summary>
        /// Gathers and encodes each block in a row. <paramref name="rows"/> holds image row
        /// <paramref name="firstRow"/> onwards; rows past <paramref name="lastRow"/> repeat the last one.
        /// </summary>
        private object EncodeRow(int blockY, Scratch local, byte* rows, long rowStride, int firstRow, int lastRow,
                                 Span<byte> pixels)
        {
            int pixelBytes = _pixelBytes;
            int blockRowBytes = blockWidth * pixelBytes;

            for (int blockX = 0; blockX < across; blockX++)
            {
                int left = blockX * blockWidth;
                int inside = Math.Min(blockWidth, width - left);

                for (int y = 0; y < blockHeight; y++)
                {
                    int row = Math.Min((blockY * blockHeight) + y, lastRow);
                    ReadOnlySpan<byte> line = new(rows + ((row - firstRow) * rowStride), width * pixelBytes);
                    Span<byte> to = pixels.Slice(y * blockRowBytes, blockRowBytes);

                    line.Slice(left * pixelBytes, inside * pixelBytes).CopyTo(to);

                    // Repeat the right edge pixel across the part of the block past the image.
                    ReadOnlySpan<byte> edge = line.Slice((width - 1) * pixelBytes, pixelBytes);
                    for (int x = inside; x < blockWidth; x++)
                        edge.CopyTo(to[(x * pixelBytes)..]);
                }

                long at = (((long)blockY * across) + blockX) * bytesPerBlock;
                encoder.EncodeBlock(pixels, new Span<byte>(target + at, bytesPerBlock), local.Encoder);
            }

            return local;
        }
    }
}
