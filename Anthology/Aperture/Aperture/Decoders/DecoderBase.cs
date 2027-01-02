// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Diagnostics.CodeAnalysis;

namespace Prowl.Aperture.Decoders;

/// <summary>
/// Shared plumbing for the built in decoders. Header parsing lives in
/// <see cref="ParseHeader"/>; pixel decoding is opt in through <see cref="CanDecodePixels"/> so a
/// decoder can ship identification support before its codec is written.
/// </summary>
[Obsolete("Use ImageDecoderRegistry.Get to reach a built in decoder.")]
public abstract class DecoderBase : IImageDecoder
{
    /// <inheritdoc />
    public abstract ImageFormat Format { get; }

    /// <inheritdoc />
    public abstract IReadOnlyList<string> FileExtensions { get; }

    /// <inheritdoc />
    public virtual bool CanDecodePixels => false;

    /// <summary>
    /// Reads the container header. Implementations must treat every field as hostile: bounds
    /// check before indexing, reject impossible geometry, and never loop on a value the file
    /// controls without a hard cap. The options are those of the decode the header is read for,
    /// or <see cref="DecodeOptions.Default"/> when only identifying.
    /// </summary>
    protected abstract bool ParseHeader(ReadOnlySpan<byte> data, DecodeOptions options, out ImageInfo? info, out ApertureError error);

    /// <summary>
    /// Decodes pixels. The base implementation reports <see cref="ApertureError.NotImplemented"/>;
    /// override it together with <see cref="CanDecodePixels"/> once the codec exists.
    /// </summary>
    protected virtual bool DecodePixels(ReadOnlySpan<byte> data, DecodeOptions options,
                                        ImageInfo info, out Image? image, out ApertureError error)
    {
        image = null;
        error = ApertureError.NotImplemented;
        return false;
    }

    /// <inheritdoc />
    public bool TryIdentify(ReadOnlySpan<byte> data, [NotNullWhen(true)] out ImageInfo? info, out ApertureError error) =>
        TryIdentify(data, DecodeOptions.Default, out info, out error);

    /// <summary>Reads the header under the given options.</summary>
    private bool TryIdentify(ReadOnlySpan<byte> data, DecodeOptions options, [NotNullWhen(true)] out ImageInfo? info,
                             out ApertureError error)
    {
        info = null;
        error = ApertureError.None;
        if (data.IsEmpty)
        {
            error = ApertureError.UnexpectedEndOfData;
            return false;
        }

        if (!ParseHeader(data, options, out info, out error) || info is null)
        {
            info = null;
            if (error == ApertureError.None)
                error = ApertureError.InvalidHeader;
            return false;
        }

        return true;
    }

    /// <inheritdoc />
    public bool TryDecode(ReadOnlySpan<byte> data, DecodeOptions options, [NotNullWhen(true)] out Image? image,
                          out ApertureError error)
    {
        ArgumentNullException.ThrowIfNull(options);
        image = null;

        if (!TryIdentify(data, options, out ImageInfo? info, out error))
            return false;

        if (!options.IsWithinLimits(info.Width, info.Height, Math.Max(1, info.PreferredPixelFormat.BytesPerPixel()), out error))
            return false;

        if (!DecodePixels(data, options, info, out image, out error) || image is null)
        {
            image = null;
            if (error == ApertureError.None)
                error = ApertureError.InvalidData;
            return false;
        }

        // A format that hands back the rows as the file stored them leaves any recorded
        // orientation outstanding, and a caller may ask for it to be settled here.
        if (options.ApplyExifOrientation && OrientationIsPending &&
            OrientationPass.Turns(info.Orientation))
        {
            if (!OrientationPass.TryApply(image, options, info.Orientation, out Image? turned, out error))
            {
                // The turn failed, so the untouched image still owns its buffers and nobody is
                // going to be handed them.
                image.Dispose();
                image = null;
                return false;
            }

            image = turned!;
        }

        // What the pixels mean is settled once here, from the header and the caller's overrides,
        // so every frame of every format reports it the same way, and the alpha is converted to
        // what the caller asked for.
        image = WithPixelMeaning(image,
                                 options.ColorSpace != ColorSpace.Unspecified ? options.ColorSpace : (info.ColorSpace != ColorSpace.Unspecified ? info.ColorSpace : options.FallbackColorSpace),
                                 options.Alpha == AlphaMode.Unspecified ? info.Alpha : options.Alpha,
                                 options.TargetAlpha,
                                 options.RowOrder);

        // Reading the ancillary blocks is the same work whatever came out of the pixels, so it
        // happens here rather than in each decoder, where one of them would eventually forget.
        if (options.ReadMetadata)
            image.Metadata = ReadMetadata(data);

        return true;
    }

    /// <summary>
    /// Labels every frame with the given pixel meaning, converts its alpha to
    /// <paramref name="targetAlpha"/> unless that is <see cref="AlphaMode.Unspecified"/>, and wraps
    /// the frames in an image that reports the result too. The frames move to the new image, so
    /// the old one is dropped rather than disposed.
    /// </summary>
    private static Image WithPixelMeaning(Image image, ColorSpace colorSpace, AlphaMode alpha, AlphaMode targetAlpha,
                                          RowOrder rowOrder)
    {
        bool convert = targetAlpha is AlphaMode.Straight or AlphaMode.Premultiplied;
        foreach (ImageFrame frame in image.Frames)
        {
            frame.ColorSpace = colorSpace;
            frame.Alpha = alpha;
            frame.RowOrder = rowOrder;
            if (convert)
                AlphaConverter.Convert(frame, targetAlpha);
        }

        if (convert)
            alpha = targetAlpha;

        return new Image
        {
            Format = image.Format,
            Width = image.Width,
            Height = image.Height,
            PixelFormat = image.PixelFormat,
            ColorSpace = colorSpace,
            Alpha = alpha,
            RowOrder = rowOrder,
            Frames = image.Frames,
            Info = image.Info,
            Metadata = image.Metadata,
        };
    }

    /// <summary>
    /// Whether the pixels this decoder returns are still in the order the file stored them, so a
    /// recorded orientation is work outstanding rather than a fact already dealt with. A format
    /// that turns its own rows the right way round, as Radiance and the bitmap both do, says no
    /// and reports its orientation as a description of the file.
    /// </summary>
    protected virtual bool OrientationIsPending => false;

    /// <summary>
    /// Lifts whatever ancillary blocks the container carries. The default finds none, which is
    /// the right answer for a format that has nowhere to put them.
    /// </summary>
    protected virtual ImageMetadata ReadMetadata(ReadOnlySpan<byte> data) => ImageMetadata.Empty;

    /// <summary>Rejects geometry that no decoder should ever try to allocate for.</summary>
    protected static bool ValidateDimensions(long width, long height, out ApertureError error)
    {
        if (width <= 0 || height <= 0 || width > int.MaxValue || height > int.MaxValue)
        {
            error = ApertureError.InvalidDimensions;
            return false;
        }

        error = ApertureError.None;
        return true;
    }

    /// <summary>
    /// Picks the smallest lossless pixel layout that can hold the described samples. Alpha can
    /// arrive from outside the channel count, as a PNG transparency chunk does, so it is passed
    /// separately and promotes the result to a layout that has somewhere to put it.
    /// </summary>
    protected static PixelFormat ChoosePixelFormat(int channels, int bitsPerChannel, bool floatingPoint,
                                                   bool hasAlpha = false)
    {
        if (hasAlpha)
            channels = channels <= 2 ? 2 : 4;

        if (floatingPoint)
        {
            return bitsPerChannel <= 16
                ? channels >= 4 ? PixelFormat.RgbaF16 : PixelFormat.RgbF16
                : channels switch
                {
                    1 => PixelFormat.LF32,
                    >= 4 => PixelFormat.RgbaF32,
                    _ => PixelFormat.RgbF32,
                };
        }

        bool wide = bitsPerChannel > 8;
        return channels switch
        {
            <= 1 => wide ? PixelFormat.L16 : PixelFormat.L8,
            2 => wide ? PixelFormat.La16 : PixelFormat.La8,
            3 => wide ? PixelFormat.Rgb16 : PixelFormat.Rgb8,
            _ => wide ? PixelFormat.Rgba16 : PixelFormat.Rgba8,
        };
    }
}
