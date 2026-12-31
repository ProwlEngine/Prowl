// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Aperture;
using Prowl.Aperture.Processing;
using Prowl.Runtime;

using TextureFormat = Prowl.Runtime.TextureFormat;

namespace Prowl.Editor.Importers;

/// <summary>Turns a source image into the levels a texture stores, as its import settings say.</summary>
internal static class TextureImportProcessing
{
    /// <summary>
    /// Processes the image in <paramref name="data"/> into the levels a texture stores: one frame a level, level zero
    /// first, bottom row first.
    /// </summary>
    /// <param name="data">The encoded source image.</param>
    /// <param name="settings">The texture's import settings.</param>
    /// <param name="format">The format the texture stores the levels in.</param>
    /// <returns>The levels, which the caller disposes.</returns>
    internal static Image Process(ReadOnlySpan<byte> data, TextureImportSettings settings, TextureFormat format)
    {
        // Only the first picture is imported, so an animated image, an array or a multi-entry icon still imports.
        using Image decoded = Image.Load(data, DecodeOptionsFor(settings));
        return ImageProcessor.Run(decoded.RootFrame, OutputFor(settings, format), OperationsFor(settings, format));
    }

    /// <summary>
    /// How to decode a source for <paramref name="settings"/>. Data, normal maps included, is read as stored, whatever
    /// the file says. Colour keeps the file's colour space where it states one, and is taken as sRGB where it does
    /// not. Alpha is decoded straight, as Aperture decodes it by default.
    /// </summary>
    /// <param name="settings">The texture's import settings.</param>
    /// <returns>The options to decode with.</returns>
    private static DecodeOptions DecodeOptionsFor(TextureImportSettings settings) => new()
    {
        RowOrder = RowOrder.BottomFirst,
        ColorSpace = IsColour(settings) ? ColorSpace.Unspecified : ColorSpace.LinearSrgb,
    };

    /// <summary>
    /// How the levels are stored for a texture in <paramref name="format"/>: with straight alpha, and colour as sRGB
    /// where the format has an sRGB form and as linear light where it has not, since the GPU does not decode those.
    /// </summary>
    /// <param name="settings">The texture's import settings.</param>
    /// <param name="format">The format the texture stores the levels in.</param>
    /// <returns>The specification.</returns>
    private static OutputSpecification OutputFor(TextureImportSettings settings, TextureFormat format) => new()
    {
        PixelFormat = GraphicsFormats.GetDecompressedPixelFormat(format),
        ColorSpace = IsColour(settings) && GraphicsFormats.SupportsSrgb(format) ? ColorSpace.Srgb : ColorSpace.LinearSrgb,
        Alpha = AlphaMode.Straight,
    };

    /// <summary>The operations that turn a decoded source into the levels <paramref name="settings"/> asks for.</summary>
    /// <param name="settings">The texture's import settings.</param>
    /// <param name="format">The format the texture stores the levels in, which limits how bright they can be.</param>
    /// <returns>The operations.</returns>
    private static List<ImageOperation> OperationsFor(TextureImportSettings settings, TextureFormat format)
    {
        List<ImageOperation> operations = [new ClampOperation { MaxMagnitude = GraphicsFormats.MaxMagnitude(format) }];
        bool dilate = false;

        switch (settings.Type)
        {
            case TextureImportType.NormalMap:
                if (settings.CreateFromGrayscale)
                {
                    // The old importer scaled bumpiness by 16 and tiled at the edges.
                    operations.Add(new ComputeNormalsFromHeightOperation { Strength = settings.Bumpiness * 16f, Smooth = settings.BumpFiltering == NormalMapFiltering.Smooth, Edges = EdgeMode.Wrap });
                }

                if (settings.FlipGreen)
                    operations.Add(new MixChannelsOperation { Matrix = ChannelMatrix.InvertGreen });
                operations.Add(new MixChannelsOperation { Matrix = ChannelMatrix.OpaqueAlpha });
                break;

            case TextureImportType.SingleChannel:
                operations.Add(new MixChannelsOperation { Matrix = ChannelMatrix.RedFrom(settings.Channel == TextureChannel.Alpha ? 3 : 0) });
                break;

            case TextureImportType.Heightmap:
                operations.Add(new MixChannelsOperation { Matrix = ChannelMatrix.RedFrom(0) });
                break;

            case TextureImportType.LookupTable:
            case TextureImportType.Lightmap:
                break;

            default:
                if (settings.AlphaSource == TextureAlphaSource.None)
                    operations.Add(new MixChannelsOperation { Matrix = ChannelMatrix.OpaqueAlpha });
                else if (settings.AlphaSource == TextureAlphaSource.FromGrayscale)
                    operations.Add(new ComputeAlphaFromLuminanceOperation { ColorSpace = IsColour(settings) ? ColorSpace.Srgb : ColorSpace.LinearSrgb });
                dilate = settings.AlphaIsTransparency;
                break;
        }

        if (settings.Type is not (TextureImportType.LookupTable or TextureImportType.Lightmap or TextureImportType.Heightmap))
            operations.Add(new FitMaxSizeOperation { MaxSize = settings.MaxSize });
        // After the resize, which leaves fully transparent areas black.
        if (dilate)
            operations.Add(new DilateTransparentOperation());
        if (settings.Type == TextureImportType.NormalMap)
            operations.Add(new RenormalizeOperation());
        if (settings.Mipmaps)
            operations.Add(new BuildMipChainOperation { CoverageCutoff = settings.PreserveCoverage ? settings.AlphaCutoff : null });

        return operations;
    }

    /// <summary>Whether the settings make the texture colour, filtered as light, rather than data.</summary>
    internal static bool IsColour(TextureImportSettings settings) => settings.Srgb && settings.Type != TextureImportType.NormalMap;
}
