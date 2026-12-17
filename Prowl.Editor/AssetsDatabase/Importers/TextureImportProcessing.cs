// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Aperture;
using Prowl.Aperture.Processing;

namespace Prowl.Editor.Importers;

/// <summary>Turns a source image into the levels a texture stores, as its import settings say.</summary>
public static class TextureImportProcessing
{
    /// <summary>
    /// Processes the image in <paramref name="data"/> into the levels a texture stores: one frame a level, level zero
    /// first, bottom row first.
    /// </summary>
    /// <param name="data">The encoded source image.</param>
    /// <param name="info">What <see cref="Image.Identify(ReadOnlySpan{byte})"/> says about <paramref name="data"/>.</param>
    /// <param name="settings">The texture's import settings.</param>
    /// <param name="storage">The pixel format to produce the levels in.</param>
    /// <returns>The levels, which the caller disposes.</returns>
    public static Image Process(ReadOnlySpan<byte> data, ImageInfo info, TextureImportSettings settings, PixelFormat storage)
    {
        using Image decoded = Image.Load(data, DecodeOptionsFor(info, settings));
        using Image source = SingleSurface(decoded);
        return ImageProcessing.Run(source, OperationsFor(settings, storage));
    }

    /// <summary>
    /// How to decode a source for <paramref name="settings"/>. Data, normal maps included, is read as stored, whatever
    /// the file says. Colour keeps the file's colour space where it states one, and is taken as sRGB where it does
    /// not. Alpha the file says nothing about is taken as straight.
    /// </summary>
    /// <param name="info">What the file says about itself.</param>
    /// <param name="settings">The texture's import settings.</param>
    /// <returns>The options to decode with.</returns>
    public static DecodeOptions DecodeOptionsFor(ImageInfo info, TextureImportSettings settings) => new()
    {
        RowOrder = RowOrder.BottomFirst,
        ColorSpace = !IsColour(settings) ? ColorSpace.LinearSrgb
                   : info.ColorSpace == ColorSpace.Unspecified ? ColorSpace.Srgb
                   : null,
        Alpha = info.Alpha == AlphaMode.Unspecified ? AlphaMode.Straight : null,
    };

    /// <summary>The operations that turn a decoded source into the levels <paramref name="settings"/> asks for.</summary>
    /// <param name="settings">The texture's import settings.</param>
    /// <param name="storage">The pixel format the operations end by storing, sRGB or linear as the settings say.</param>
    /// <returns>The operations.</returns>
    public static List<ImageOperation> OperationsFor(TextureImportSettings settings, PixelFormat storage)
    {
        List<ImageOperation> operations =
        [
            new ConvertColorSpaceOperation(IsColour(settings) ? ColorSpace.Srgb : ColorSpace.LinearSrgb),
            new ConvertAlphaModeOperation(AlphaMode.Straight),
        ];
        bool dilate = false;

        switch (settings.Type)
        {
            case TextureImportType.NormalMap:
                if (settings.CreateFromGrayscale)
                {
                    // The old importer scaled bumpiness by 16 and tiled at the edges.
                    operations.Add(new ComputeNormalsFromHeightOperation(settings.Bumpiness * 16f,
                        settings.BumpFiltering == NormalMapFiltering.Smooth, EdgeMode.Wrap));
                }

                if (settings.FlipGreen)
                    operations.Add(new MixChannelsOperation(ChannelMatrix.InvertGreen));
                operations.Add(new MixChannelsOperation(ChannelMatrix.OpaqueAlpha));
                break;

            case TextureImportType.SingleChannel:
                operations.Add(new MixChannelsOperation(ChannelMatrix.RedFrom(settings.Channel == TextureChannel.Alpha ? 3 : 0)));
                break;

            case TextureImportType.LookupTable:
            case TextureImportType.Lightmap:
                break;

            default:
                if (settings.AlphaSource == TextureAlphaSource.None)
                    operations.Add(new MixChannelsOperation(ChannelMatrix.OpaqueAlpha));
                else if (settings.AlphaSource == TextureAlphaSource.FromGrayscale)
                    operations.Add(new ComputeAlphaFromLuminanceOperation());
                dilate = settings.AlphaIsTransparency;
                break;
        }

        if (settings.Type is not (TextureImportType.LookupTable or TextureImportType.Lightmap))
            operations.Add(new FitMaxSizeOperation(settings.MaxSize));
        // After the resize, which leaves fully transparent areas black.
        if (dilate)
            operations.Add(new DilateTransparentOperation());
        if (settings.Type == TextureImportType.NormalMap)
            operations.Add(new RenormalizeOperation());
        if (settings.Mipmaps)
            operations.Add(new BuildMipChainOperation(CoverageCutoff: settings.PreserveCoverage ? settings.AlphaCutoff : null));

        operations.Add(new ConvertPixelFormatOperation(storage));
        return operations;
    }

    /// <summary>Whether the settings make the texture colour, filtered as light, rather than data.</summary>
    private static bool IsColour(TextureImportSettings settings) => settings.Srgb && settings.Type != TextureImportType.NormalMap;

    /// <summary>
    /// A copy of <paramref name="image"/>'s first frame on its own, as the importer has always taken it, so an animated
    /// image, an array or a multi-entry icon still imports.
    /// </summary>
    private static Image SingleSurface(Image image)
    {
        ImageFrame root = image.RootFrame;
        return Image.FromPixels(root.Pixels, root.Width, root.Height, root.PixelFormat, root.Stride,
                                colorSpace: root.ColorSpace, alpha: root.Alpha, rowOrder: root.RowOrder);
    }
}
