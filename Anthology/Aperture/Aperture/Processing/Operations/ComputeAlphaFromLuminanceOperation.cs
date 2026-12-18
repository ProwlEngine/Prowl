// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Processing;

/// <summary>
/// Sets alpha to how bright each pixel's colour is, and leaves colour alone, so a mask painted in the colour channels
/// becomes transparency. The brightness is the Rec. 709 luminance of the colour as light, expressed in the image's own
/// encoding: in an sRGB image a grey pixel's alpha is its stored grey value, as an artist painted it, and colours get
/// the alpha of the grey that is equally bright. Alpha is clamped to zero to one. The image's alpha cannot be
/// premultiplied, since replacing it would change what the colour means.
/// </summary>
public sealed record ComputeAlphaFromLuminanceOperation : ImageOperation, IInPlaceOperation
{
    /// <summary>The same size and meaning, with alpha; refuses premultiplied alpha.</summary>
    internal override WorkingSurfaceInfo GetOutputInfo(WorkingSurfaceInfo input)
    {
        if (input.HasAlpha && input.Alpha == AlphaMode.Premultiplied)
            throw new InvalidOperationException($"Computing alpha from luminance needs straight alpha. Convert it with a {nameof(ConvertAlphaModeOperation)} first.");
        return input with { HasAlpha = true };
    }

    /// <summary>Writes each pixel's luminance, encoded like the image, into its alpha.</summary>
    void IInPlaceOperation.Execute(WorkingSurface surface)
    {
        bool srgb = surface.Info.ColorSpace == ColorSpace.Srgb;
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
