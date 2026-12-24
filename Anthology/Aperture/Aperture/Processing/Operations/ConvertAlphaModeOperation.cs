// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Processing;

/// <summary>
/// Converts the image to another alpha mode, keeping what each pixel looks like over a background. Converting to
/// <see cref="AlphaMode.Straight"/> leaves fully transparent pixels black, since premultiplied colour says nothing about
/// them; a <see cref="DilateTransparentOperation"/> after this one fills them in. Premultiplied pixels with no alpha
/// but some colour, used for additive blending, do not survive the conversion. To say what an image's alpha means when
/// the source does not, set <see cref="DecodeOptions.Alpha"/> instead; to have it converted as it is decoded, set
/// <see cref="DecodeOptions.TargetAlpha"/>.
/// </summary>
public sealed record ConvertAlphaModeOperation : ImageOperation, IInPlaceOperation
{
    /// <summary>The alpha mode to convert to. Cannot be <see cref="AlphaMode.Unspecified"/>.</summary>
    public required AlphaMode Alpha { get; init; }

    /// <summary>The new alpha mode; needs a known one to convert from when the image has alpha.</summary>
    internal override WorkingSurfaceInfo GetOutputInfo(WorkingSurfaceInfo input)
    {
        if (Alpha is not (AlphaMode.Straight or AlphaMode.Premultiplied))
            throw new ArgumentOutOfRangeException(nameof(Alpha), Alpha, "Convert to a known alpha mode.");

        // Without alpha every pixel is opaque, where the two modes agree.
        if (input.HasAlpha)
            input.RequireAlpha("Converting the alpha mode");

        // Dividing by alpha takes colour stored brighter than its alpha past one.
        return input with { Alpha = Alpha, Unbounded = input.Unbounded || (Alpha == AlphaMode.Straight && !CanSkip(input)) };
    }

    /// <summary>Whether the image already has the alpha mode, or has no alpha for the modes to differ on.</summary>
    internal override bool CanSkip(WorkingSurfaceInfo input) => input.Alpha == Alpha || !input.HasAlpha;

    /// <summary>Multiplies or divides the colour of every pixel by its alpha.</summary>
    void IInPlaceOperation.Execute(WorkingSurface surface)
    {
        bool premultiply = Alpha == AlphaMode.Premultiplied;
        WorkingSurface.ForEachRow(surface.Height, surface.IsLarge, y => AlphaConverter.ConvertRow(surface.GetRow(y), premultiply));
    }
}
