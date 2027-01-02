// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Aperture.Decoders.Dds;

namespace Prowl.Aperture;

/// <summary>
/// Expands block compressed surfaces back into pixels. Every layout has a natural
/// <see cref="PixelFormat"/> it expands into without loss, reported by
/// <see cref="GetDecodedFormat(TextureFormat)"/>, and can be converted to any other on the way out.
/// </summary>
public static class TextureDecoder
{
    /// <summary>Whether <paramref name="format"/> can be expanded.</summary>
    /// <param name="format">The layout to check.</param>
    /// <returns><c>true</c> if surfaces of <paramref name="format"/> can be decoded; otherwise <c>false</c>.</returns>
    public static bool CanDecode(TextureFormat format) => BlockLayout.TryFrom(format, out _);

    /// <summary>
    /// The layout <paramref name="format"/> expands into without losing channels or precision:
    /// <see cref="PixelFormat.L8"/> for BC4, <see cref="PixelFormat.Rgb8"/> for BC5,
    /// <see cref="PixelFormat.RgbF16"/> for BC6H and <see cref="PixelFormat.Rgba8"/> for the rest.
    /// </summary>
    /// <param name="format">The block compressed layout.</param>
    /// <returns>The natural decoded layout, or <see cref="PixelFormat.Unknown"/> where <paramref name="format"/> cannot be decoded.</returns>
    public static PixelFormat GetDecodedFormat(TextureFormat format) =>
        BlockLayout.TryFrom(format, out BlockLayout layout) ? layout.NaturalFormat : PixelFormat.Unknown;

    /// <summary>Expands one surface into a new tightly packed RGBA8 array.</summary>
    /// <param name="blocks">The compressed blocks, row of blocks by row of blocks.</param>
    /// <param name="width">Width of the surface in pixels.</param>
    /// <param name="height">Height of the surface in pixels.</param>
    /// <param name="format">The layout <paramref name="blocks"/> are stored in.</param>
    /// <returns>The expanded RGBA8 pixels.</returns>
    /// <exception cref="NotSupportedException"><paramref name="format"/> cannot be decoded.</exception>
    public static byte[] Decode(ReadOnlySpan<byte> blocks, int width, int height, TextureFormat format) =>
        Decode(blocks, width, height, format, PixelFormat.Rgba8);

    /// <summary>Expands one surface into a new tightly packed array of <paramref name="destinationFormat"/> pixels.</summary>
    /// <param name="blocks">The compressed blocks, row of blocks by row of blocks.</param>
    /// <param name="width">Width of the surface in pixels.</param>
    /// <param name="height">Height of the surface in pixels.</param>
    /// <param name="sourceFormat">The layout <paramref name="blocks"/> are stored in.</param>
    /// <param name="destinationFormat">
    /// The layout to expand into. Pass <see cref="GetDecodedFormat(TextureFormat)"/> to avoid any conversion.
    /// Converting colour to greyscale stores its luminance.
    /// </param>
    /// <returns>The expanded pixels.</returns>
    /// <exception cref="NotSupportedException"><paramref name="sourceFormat"/> cannot be decoded.</exception>
    public static byte[] Decode(ReadOnlySpan<byte> blocks, int width, int height, TextureFormat sourceFormat,
                                PixelFormat destinationFormat)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        if (destinationFormat == PixelFormat.Unknown)
            throw new ArgumentException("The destination layout must be known.", nameof(destinationFormat));

        long rowBytes = (long)width * destinationFormat.BytesPerPixel();
        long length = rowBytes * height;
        if (length > Array.MaxLength)
            throw new ArgumentOutOfRangeException(nameof(width), "The surface is too large to expand into one array.");

        byte[] pixels = new byte[length];
        Decode(blocks, width, height, sourceFormat, pixels, (int)rowBytes, destinationFormat);
        return pixels;
    }

    /// <summary>Expands one surface into RGBA8 rows <paramref name="stride"/> bytes apart.</summary>
    /// <param name="blocks">The compressed blocks, row of blocks by row of blocks.</param>
    /// <param name="width">Width of the surface in pixels.</param>
    /// <param name="height">Height of the surface in pixels.</param>
    /// <param name="format">The layout <paramref name="blocks"/> are stored in.</param>
    /// <param name="destination">Receives the expanded pixels.</param>
    /// <param name="stride">Bytes between the start of one row and the next in <paramref name="destination"/>.</param>
    /// <exception cref="NotSupportedException"><paramref name="format"/> cannot be decoded.</exception>
    [Obsolete("Use the overload that takes a PixelFormat.")]
    public static void Decode(ReadOnlySpan<byte> blocks, int width, int height, TextureFormat format,
                              Span<byte> destination, int stride) =>
        Decode(blocks, width, height, format, destination, stride, PixelFormat.Rgba8);

    /// <summary>Expands one surface into <paramref name="destinationFormat"/> rows <paramref name="stride"/> bytes apart.</summary>
    /// <param name="blocks">The compressed blocks, row of blocks by row of blocks.</param>
    /// <param name="width">Width of the surface in pixels.</param>
    /// <param name="height">Height of the surface in pixels.</param>
    /// <param name="sourceFormat">The layout <paramref name="blocks"/> are stored in.</param>
    /// <param name="destination">Receives the expanded pixels.</param>
    /// <param name="stride">Bytes between the start of one row and the next in <paramref name="destination"/>.</param>
    /// <param name="destinationFormat">
    /// The layout to expand into. Pass <see cref="GetDecodedFormat(TextureFormat)"/> to avoid any conversion.
    /// Converting colour to greyscale stores its luminance.
    /// </param>
    /// <exception cref="NotSupportedException"><paramref name="sourceFormat"/> cannot be decoded.</exception>
    public static void Decode(ReadOnlySpan<byte> blocks, int width, int height, TextureFormat sourceFormat,
                              Span<byte> destination, int stride, PixelFormat destinationFormat)
    {
        if (!BlockLayout.TryFrom(sourceFormat, out BlockLayout layout))
            throw new NotSupportedException($"Decoding {sourceFormat} is not supported.");

        if (destinationFormat == PixelFormat.Unknown)
            throw new ArgumentException("The destination layout must be known.", nameof(destinationFormat));

        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);

        int size = TextureEncoder.GetEncodedSize(sourceFormat, width, height);
        if (blocks.Length < size)
            throw new ArgumentException($"The source needs {size} bytes.", nameof(blocks));

        long rowBytes = (long)width * destinationFormat.BytesPerPixel();
        if (stride < rowBytes)
            throw new ArgumentOutOfRangeException(nameof(stride), stride, $"A row of {width} pixels needs {rowBytes} bytes.");

        if (destination.Length < ((long)stride * (height - 1)) + rowBytes)
            throw new ArgumentException("The destination is smaller than the stated size.", nameof(destination));

        BlockDecoder.TryDecode(blocks, layout, width, height, destination, stride, destinationFormat, flip: false);
    }
}
