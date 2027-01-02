// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture;

public sealed partial class Image
{
    // ---- Building ---------------------------------------------------------------------

    /// <summary>
    /// Wraps pixels a caller already holds, so they can be written or resized. The bytes are
    /// copied, so the source may be reused or freed straight afterwards.
    /// </summary>
    /// <param name="pixels">The pixels, in the order <paramref name="rowOrder"/> gives.</param>
    /// <param name="width">Width in pixels.</param>
    /// <param name="height">Height in pixels.</param>
    /// <param name="format">Layout of <paramref name="pixels"/>.</param>
    /// <param name="stride">
    /// Bytes between rows in <paramref name="pixels"/>, or zero when the rows are packed.
    /// </param>
    /// <param name="usePooledMemory">
    /// Whether the copy is rented from the pool, which is cheaper but has to be returned by
    /// <see cref="Dispose"/> before the caller lets go of any span taken from it.
    /// </param>
    /// <param name="colorSpace">What the colour values in <paramref name="pixels"/> mean.</param>
    /// <param name="alpha">How colour relates to alpha in <paramref name="pixels"/>.</param>
    /// <param name="rowOrder">
    /// Which row of the picture <paramref name="pixels"/> stores first. Encoders read it, so
    /// pixels held bottom first, as a lower left texture origin holds them, are still written the
    /// right way up.
    /// </param>
    /// <returns>A single-frame image holding a copy of the pixels.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The size or <paramref name="stride"/> is impossible, or <paramref name="rowOrder"/> is not known.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="pixels"/> is shorter than the geometry describes.</exception>
    public static Image FromPixels(ReadOnlySpan<byte> pixels, int width, int height, PixelFormat format,
                                   int stride = 0, bool usePooledMemory = true,
                                   ColorSpace colorSpace = ColorSpace.Unspecified,
                                   AlphaMode alpha = AlphaMode.Unspecified,
                                   RowOrder rowOrder = RowOrder.TopFirst)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "An image is at least one pixel each way.");
        if (rowOrder is not (RowOrder.TopFirst or RowOrder.BottomFirst))
            throw new ArgumentOutOfRangeException(nameof(rowOrder), rowOrder, "An image needs to know which row its pixels store first.");

        int packed = width * format.BytesPerPixel();
        if (stride == 0)
            stride = packed;

        if (stride < packed)
            throw new ArgumentOutOfRangeException(nameof(stride), "A row cannot be shorter than its pixels.");

        long total = (long)stride * height;
        if (pixels.Length < total)
            throw new ArgumentException("Fewer pixels than the geometry describes.", nameof(pixels));

        byte[] buffer = usePooledMemory ? BufferPool.Bytes.Rent((int)total) : new byte[total];
        pixels[..(int)total].CopyTo(buffer);

        ImageFrame frame = new(buffer, (int)total, width, height, stride, format, usePooledMemory)
        {
            ColorSpace = colorSpace,
            Alpha = alpha,
            RowOrder = rowOrder,
        };

        return new Image
        {
            Format = ImageFormat.Unknown,
            Width = width,
            Height = height,
            PixelFormat = format,
            ColorSpace = colorSpace,
            Alpha = alpha,
            RowOrder = rowOrder,
            Frames = [frame],
            Info = new ImageInfo
            {
                Format = ImageFormat.Unknown,
                Width = width,
                Height = height,
                ColorSpace = colorSpace,
                Alpha = alpha,
                BitsPerChannel = format.BytesPerChannel() * 8,
                Channels = format.ChannelCount(),
                HasAlpha = format.HasAlpha(),
                IsHdr = format.IsFloatingPoint(),
                ColorModel = format.ChannelCount() <= 2 ? ColorModel.Grayscale : ColorModel.Rgb,
                PreferredPixelFormat = format,
            },
        };
    }

    // ---- Writing ----------------------------------------------------------------------

    /// <summary>
    /// Writes the image to a file, choosing the format from the extension unless <paramref name="options"/>
    /// names one. Only <see cref="RootFrame"/> is written, without <see cref="Metadata"/>.
    /// </summary>
    /// <param name="path">The file to write, replacing any that exists.</param>
    /// <param name="options">
    /// How to write the image, or null for the defaults. <see cref="EncodeOptions.Format"/> overrides the extension of
    /// <paramref name="path"/>.
    /// </param>
    /// <exception cref="ApertureException">Nothing can write that format, or the file cannot be written.</exception>
    public void Save(string path, EncodeOptions? options = null)
    {
        if (!TrySave(path, options, out ApertureError error, out Exception? cause))
            throw ApertureException.ForSave(error, options?.Format ?? ImageFormat.Unknown, path, cause);
    }

    /// <summary>
    /// Writes the image to a stream. <see cref="EncodeOptions.Format"/> has to name the format,
    /// since a stream carries no name to take it from. Only <see cref="RootFrame"/> is written, without
    /// <see cref="Metadata"/>.
    /// </summary>
    /// <param name="destination">Where to write. Left open.</param>
    /// <param name="options">How to write the image. <see cref="EncodeOptions.Format"/> has to be set.</param>
    /// <exception cref="ApertureException">
    /// Nothing can write that format, or <paramref name="destination"/> cannot be written to.
    /// </exception>
    public void Save(Stream destination, EncodeOptions options)
    {
        if (!TrySave(destination, options, out ApertureError error, out Exception? cause))
            throw ApertureException.ForSave(error, options.Format, cause: cause);
    }

    /// <summary>
    /// Encodes the image and hands back the bytes. Only <see cref="RootFrame"/> is written, without <see cref="Metadata"/>.
    /// </summary>
    /// <param name="options">How to write the image. <see cref="EncodeOptions.Format"/> has to be set.</param>
    /// <exception cref="ApertureException">Nothing can write that format.</exception>
    public byte[] Encode(EncodeOptions options)
    {
        using MemoryStream buffer = new();
        Save(buffer, options);
        return buffer.ToArray();
    }

    /// <summary>
    /// Writes the image to a file, reporting a failure rather than throwing. Only <see cref="RootFrame"/> is written, without <see cref="Metadata"/>.
    /// </summary>
    /// <param name="path">The file to write, replacing any that exists.</param>
    /// <param name="options">
    /// How to write the image, or null for the defaults. <see cref="EncodeOptions.Format"/> overrides the extension of
    /// <paramref name="path"/>.
    /// </param>
    /// <param name="error">Why it failed, or <see cref="ApertureError.None"/>.</param>
    public bool TrySave(string path, EncodeOptions? options, out ApertureError error) =>
        TrySave(path, options, out error, out _);

    private bool TrySave(string path, EncodeOptions? options, out ApertureError error, out Exception? cause)
    {
        ArgumentNullException.ThrowIfNull(path);
        cause = null;

        options = options?.Clone() ?? new EncodeOptions();
        if (options.Format == ImageFormat.Unknown)
            options.Format = FormatDetector.FromExtension(path);

        if (options.Format == ImageFormat.Unknown)
        {
            error = ApertureError.UnknownFormat;
            return false;
        }

        try
        {
            using MemoryStream buffer = new();
            if (!TrySave(buffer, options, out error, out cause))
                return false;

            using FileStream file = File.Create(path);
            buffer.Position = 0;
            buffer.CopyTo(file);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            cause = e;
            error = ApertureError.IoError;
            return false;
        }
    }

    /// <summary>
    /// Writes the image to a stream, reporting a failure rather than throwing. Only <see cref="RootFrame"/> is written, without <see cref="Metadata"/>.
    /// </summary>
    /// <param name="destination">Where to write. Left open.</param>
    /// <param name="options">How to write the image. <see cref="EncodeOptions.Format"/> has to be set.</param>
    /// <param name="error">Why it failed, or <see cref="ApertureError.None"/>.</param>
    public bool TrySave(Stream destination, EncodeOptions options, out ApertureError error) =>
        TrySave(destination, options, out error, out _);

    private bool TrySave(Stream destination, EncodeOptions options, out ApertureError error, out Exception? cause)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(options);
        cause = null;

        if (!ImageEncoderRegistry.TryGet(options.Format, out IImageEncoder? encoder))
        {
            error = ApertureError.NotSupported;
            return false;
        }

        ImageFrame frame = RootFrame;
        PixelFormat target = options.TargetPixelFormat != PixelFormat.Unknown ? options.TargetPixelFormat
                           : encoder.SupportedPixelFormats.Contains(frame.PixelFormat) ? frame.PixelFormat
                           : encoder.PreferredPixelFormat;

        if (target != frame.PixelFormat && !PixelConverter.CanConvert(frame.PixelFormat, target))
        {
            error = ApertureError.UnsupportedFeature;
            return false;
        }

        using Image? converted = target == frame.PixelFormat ? null : Convert(frame, target);
        try
        {
            return encoder.TryEncode(converted?.RootFrame ?? frame, options, destination, out error);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException or NotSupportedException)
        {
            cause = e;
            error = ApertureError.IoError;
            return false;
        }
    }

    /// <summary>
    /// Copies one frame into another layout, a row at a time. Linear light narrowed to integer
    /// channels is encoded with the sRGB curve, which is what the files those layouts are written
    /// to are read as, rather than clipped and left looking dark.
    /// </summary>
    private static Image Convert(ImageFrame frame, PixelFormat target)
    {
        int stride = frame.Width * target.BytesPerPixel();
        byte[] buffer = BufferPool.Bytes.Rent(stride * frame.Height);

        ColorSpace targetSpace = frame.ColorSpace == ColorSpace.LinearSrgb && !target.IsFloatingPoint()
            ? ColorSpace.Srgb
            : frame.ColorSpace;

        // Without its alpha, premultiplied colour would be left too dark.
        bool straighten = frame.Alpha == AlphaMode.Premultiplied && frame.PixelFormat.HasAlpha() && !target.HasAlpha();
        int rowBytes = frame.Width * frame.PixelFormat.BytesPerPixel();
        byte[]? straight = straighten ? BufferPool.Bytes.Rent(rowBytes) : null;
        float[]? scratch = straighten ? BufferPool.Floats.Rent(frame.Width * 4) : null;

        for (int y = 0; y < frame.Height; y++)
        {
            ReadOnlySpan<byte> row = frame.GetRow(y);
            if (straight is not null)
            {
                Span<byte> copy = straight.AsSpan(0, rowBytes);
                row[..rowBytes].CopyTo(copy);
                AlphaConverter.ConvertRow(copy, frame.PixelFormat, frame.ColorSpace, frame.Width, premultiply: false, scratch);
                row = copy;
            }

            PixelConverter.ConvertRow(row, frame.PixelFormat, frame.ColorSpace,
                                      buffer.AsSpan(y * stride, stride), target, targetSpace, frame.Width);
        }

        if (straight is not null)
            BufferPool.Bytes.Return(straight);
        if (scratch is not null)
            BufferPool.Floats.Return(scratch);

        AlphaMode alpha = straighten ? AlphaMode.Straight : frame.Alpha;

        ImageFrame result = new(buffer, stride * frame.Height, frame.Width, frame.Height, stride, target, true)
        {
            ColorSpace = targetSpace,
            Alpha = alpha,
            RowOrder = frame.RowOrder,
        };

        return new Image
        {
            Format = ImageFormat.Unknown,
            Width = frame.Width,
            Height = frame.Height,
            PixelFormat = target,
            ColorSpace = targetSpace,
            Alpha = alpha,
            RowOrder = frame.RowOrder,
            Frames = [result],
            Info = new ImageInfo
            {
                Format = ImageFormat.Unknown,
                Width = frame.Width,
                Height = frame.Height,
                BitsPerChannel = target.BytesPerChannel() * 8,
                Channels = target.ChannelCount(),
                HasAlpha = target.HasAlpha(),
                PreferredPixelFormat = target,
            },
        };
    }
}
