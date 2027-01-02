// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Processing;

/// <summary>
/// How <see cref="ImageProcessor"/> stores its result, every mip level included. Operations change the picture; this
/// says how the finished picture is written as pixels. Anything left unspecified is as the source has it.
/// </summary>
public sealed record OutputSpecification
{
    /// <summary>
    /// The pixel format to store. Channels it lacks are dropped, so a greyscale format stores the red
    /// channel rather than a brightness. Left <see cref="PixelFormat.Unknown"/>, the result is stored in the source's format,
    /// which must be able to hold every channel the operations leave holding data.
    /// </summary>
    public PixelFormat PixelFormat { get; init; }

    /// <summary>
    /// The colour space to store colour in, keeping the light each pixel represents. Normals are always stored linear,
    /// and refuse <see cref="ColorSpace.Srgb"/>.
    /// </summary>
    public ColorSpace ColorSpace { get; init; }

    /// <summary>
    /// Whether colour is stored multiplied by alpha. Storing a premultiplied image as straight leaves fully transparent
    /// pixels black, and loses the colour of pixels with colour but no alpha, as additive blending uses.
    /// </summary>
    public AlphaMode Alpha { get; init; }

    /// <summary>
    /// The colour space blending will happen in, and so the one colour is multiplied by alpha in when
    /// <see cref="Alpha"/> is <see cref="AlphaMode.Premultiplied"/>. Use <see cref="ColorSpace.Srgb"/> for a renderer
    /// that blends sRGB values as they are stored. It cannot be <see cref="ColorSpace.Unspecified"/>. A premultiplied source is taken as multiplied in linear light.
    /// </summary>
    public ColorSpace BlendSpace { get; init; } = Aperture.ColorSpace.LinearSrgb;

    /// <summary>Which row to store first. The picture stays the same way up.</summary>
    public RowOrder RowOrder { get; init; }

    /// <summary>
    /// This specification with what is unspecified filled in, checked against the finished picture. The colour space and
    /// alpha mode stay unspecified only where the source does not say either.
    /// </summary>
    /// <param name="source">A surface of the source.</param>
    /// <param name="result">What the operations leave.</param>
    internal OutputSpecification Resolve(ImageFrame source, WorkingSurfaceInfo result)
    {
        if (!Enum.IsDefined(PixelFormat))
            throw new ArgumentOutOfRangeException(nameof(PixelFormat), PixelFormat, "There is no such pixel format.");
        if (!Enum.IsDefined(ColorSpace))
            throw new ArgumentOutOfRangeException(nameof(ColorSpace), ColorSpace, "There is no such colour space.");
        if (!Enum.IsDefined(Alpha))
            throw new ArgumentOutOfRangeException(nameof(Alpha), Alpha, "There is no such alpha mode.");
        if (BlendSpace is not (Aperture.ColorSpace.Srgb or Aperture.ColorSpace.LinearSrgb))
            throw new ArgumentOutOfRangeException(nameof(BlendSpace), BlendSpace, "Blending happens in a known colour space.");
        if (!Enum.IsDefined(RowOrder))
            throw new ArgumentOutOfRangeException(nameof(RowOrder), RowOrder, "There is no such row order.");

        if (ColorSpace != Aperture.ColorSpace.Unspecified)
            result.RequireColorSpace("Storing in a chosen colour space");
        if (result.Normals is not null && ColorSpace == Aperture.ColorSpace.Srgb)
            throw new InvalidOperationException("Normals are data rather than colour, so they cannot be stored as sRGB.");

        // Without alpha every pixel is opaque, where the two modes agree.
        if (Alpha != AlphaMode.Unspecified && result.HasAlpha)
            result.RequireAlpha("Storing in a chosen alpha mode");

        // An opaque source need not say what its alpha means, but the operations can give it some.
        AlphaMode alpha = Alpha != AlphaMode.Unspecified ? Alpha
                        : source.Alpha == AlphaMode.Unspecified && result.HasAlpha ? result.Alpha
                        : source.Alpha;
        if (alpha == AlphaMode.Premultiplied && BlendSpace == Aperture.ColorSpace.Srgb && result.HasAlpha)
            result.RequireColorSpace("Premultiplying sRGB values");

        return this with
        {
            PixelFormat = PixelFormat != Aperture.PixelFormat.Unknown ? PixelFormat : SourceFormatFor(result, source.PixelFormat),
            ColorSpace = ColorSpace != Aperture.ColorSpace.Unspecified ? ColorSpace : result.ColorSpace,
            Alpha = alpha,
            RowOrder = RowOrder != Aperture.RowOrder.Unspecified ? RowOrder : source.RowOrder,
        };
    }

    /// <summary>
    /// Whether storing a surface like <paramref name="info"/> multiplies or divides its colour by alpha. Only for a
    /// specification from <see cref="Resolve"/>.
    /// </summary>
    internal bool ChangesAlpha(WorkingSurfaceInfo info) =>
        info.HasAlpha && info.Alpha != AlphaMode.Unspecified
        && (info.Alpha != Alpha || (Alpha == AlphaMode.Premultiplied && BlendSpace == Aperture.ColorSpace.Srgb));

    /// <summary>The source's format, once it is known to hold every channel the result needs.</summary>
    private static PixelFormat SourceFormatFor(WorkingSurfaceInfo result, PixelFormat format)
    {
        string? lost = result.HasColor && format.ChannelCount() < 3 ? "colour"
                     : result.HasAlpha && !format.HasAlpha() ? "alpha"
                     : null;

        if (lost is not null)
            throw new InvalidOperationException($"The operations give the image {lost}, which its own format, {format}, cannot hold. Set {nameof(OutputSpecification)}.{nameof(PixelFormat)} to one that can.");

        return format;
    }
}
