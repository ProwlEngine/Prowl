// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Processing;

/// <summary>
/// Sets alpha to how bright each pixel's colour is, and leaves colour alone, so a mask painted in the colour channels
/// becomes transparency. The brightness is the Rec. 709 luminance of the colour as light, expressed in
/// <see cref="ColorSpace"/>: as sRGB a grey pixel's alpha is its sRGB grey value, as an artist painted it, and colours
/// get the alpha of the grey that is equally bright. Alpha is clamped to zero to one.
/// </summary>
public sealed record ComputeAlphaFromLuminanceOperation : ImageOperation, IInPlaceOperation
{
    /// <summary>
    /// The colour space whose grey values become alpha, or <see cref="ColorSpace.Unspecified"/> for the source's own. How the result is stored
    /// makes no difference to it.
    /// </summary>
    public ColorSpace ColorSpace { get; init; }

    /// <summary>Replacing the alpha of premultiplied colour would change what the colour means.</summary>
    internal override WorkingSurfaceInfo GetInputInfo(WorkingSurfaceInfo input) => input.WithStraightAlpha();

    /// <summary>The same size and meaning, with alpha.</summary>
    internal override WorkingSurfaceInfo GetOutputInfo(WorkingSurfaceInfo input)
    {
        if (!Enum.IsDefined(ColorSpace))
            throw new ArgumentOutOfRangeException(nameof(ColorSpace), ColorSpace, "There is no such colour space.");
        if (ColorSpace != Aperture.ColorSpace.Unspecified)
            input.RequireColorSpace("Computing alpha in a chosen colour space");
        return input with { HasAlpha = true };
    }

    /// <summary>Writes each pixel's luminance into its alpha.</summary>
    void IInPlaceOperation.Execute(WorkingSurface surface)
    {
        ColorSpace greys = ColorSpace != Aperture.ColorSpace.Unspecified ? ColorSpace : surface.Info.ColorSpace;
        bool srgb = greys == Aperture.ColorSpace.Srgb;
        int width = surface.Width;
        WorkingSurface.ForEachRow(surface.Height, surface.IsLarge, y =>
        {
            Span<float> row = surface.GetRow(y);
            for (int i = 0; i < width * 4; i += 4)
            {
                float luminance = (0.2126f * row[i]) + (0.7152f * row[i + 1]) + (0.0722f * row[i + 2]);
                luminance = Math.Clamp(luminance, 0f, 1f);
                row[i + 3] = srgb ? SrgbCurve.ToSrgb(luminance) : luminance;
            }
        });
    }
}
