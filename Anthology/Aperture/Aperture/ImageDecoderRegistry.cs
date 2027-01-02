// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Diagnostics.CodeAnalysis;

using Prowl.Aperture.Decoders;

namespace Prowl.Aperture;

/// <summary>
/// Maps a detected <see cref="ImageFormat"/> to the decoder that handles it. Pre-populated with
/// every built in decoder; <see cref="Register"/> replaces one. Only
/// formats that <see cref="FormatDetector"/> recognises are ever looked up when loading.
/// </summary>
public static class ImageDecoderRegistry
{
#pragma warning disable CS0618 // The decoder classes are only obsolete for use outside Aperture.
    private static readonly Dictionary<ImageFormat, IImageDecoder> s_decoders = new()
    {
        [ImageFormat.Bmp] = new BmpDecoder(),
        [ImageFormat.Dds] = new DdsDecoder(),
        [ImageFormat.Exr] = new ExrDecoder(),
        [ImageFormat.Gif] = new GifDecoder(),
        [ImageFormat.Hdr] = new HdrDecoder(),
        [ImageFormat.Ico] = new IcoDecoder(),
        [ImageFormat.Jpeg] = new JpegDecoder(),
        [ImageFormat.Png] = new PngDecoder(),
        [ImageFormat.Pnm] = new PnmDecoder(),
        [ImageFormat.Tga] = new TgaDecoder(),
        [ImageFormat.Tiff] = new TiffDecoder(),
        [ImageFormat.Webp] = new WebpDecoder(),
        [ImageFormat.Psd] = new PsdDecoder(),
        [ImageFormat.Raw] = new RawDecoder(),
    };
#pragma warning restore CS0618

    private static readonly object s_gate = new();

    /// <summary>Every format that currently has a decoder.</summary>
    public static IReadOnlyCollection<ImageFormat> RegisteredFormats
    {
        get
        {
            lock (s_gate)
                return s_decoders.Keys.ToArray();
        }
    }

    /// <summary>Installs a decoder, replacing any existing one for the same format.</summary>
    public static void Register(IImageDecoder decoder)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        lock (s_gate)
            s_decoders[decoder.Format] = decoder;
    }

    /// <summary>Removes the decoder for <paramref name="format"/>, so loads of it fail with <see cref="ApertureError.NotSupported"/>.</summary>
    public static bool Unregister(ImageFormat format)
    {
        lock (s_gate)
            return s_decoders.Remove(format);
    }

    /// <summary>Looks up the decoder for <paramref name="format"/>.</summary>
    public static bool TryGet(ImageFormat format, [NotNullWhen(true)] out IImageDecoder? decoder)
    {
        lock (s_gate)
            return s_decoders.TryGetValue(format, out decoder);
    }

    /// <summary>Looks up the decoder for <paramref name="format"/>, or null when none is registered.</summary>
    public static IImageDecoder? Get(ImageFormat format)
    {
        TryGet(format, out IImageDecoder? decoder);
        return decoder;
    }
}
