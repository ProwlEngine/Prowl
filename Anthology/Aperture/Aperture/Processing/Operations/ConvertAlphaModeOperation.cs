// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Processing;

/// <summary>
/// Converts the image to another alpha mode, keeping what each pixel looks like over a background. Converting to
/// <see cref="AlphaMode.Straight"/> leaves fully transparent pixels black, since premultiplied colour says nothing about
/// them; a <see cref="DilateTransparentOperation"/> after this one fills them in. Premultiplied pixels with no alpha
/// but some colour, used for additive blending, do not survive the conversion. To say what an image's alpha means when
/// the source does not, set <see cref="DecodeOptions.Alpha"/> instead.
/// </summary>
/// <param name="Alpha">The alpha mode to convert to. Cannot be <see cref="AlphaMode.Unspecified"/>.</param>
public sealed record ConvertAlphaModeOperation(AlphaMode Alpha) : ImageOperation, IInPlaceOperation
{
    /// <summary>The new alpha mode; needs a known one to convert from when the image has alpha.</summary>
    internal override WorkingSurfaceInfo GetOutputInfo(WorkingSurfaceInfo input)
    {
        if (Alpha is not (AlphaMode.Straight or AlphaMode.Premultiplied))
            throw new ArgumentOutOfRangeException(nameof(Alpha), Alpha, "Convert to a known alpha mode.");

        // Without alpha every pixel is opaque, where the two modes agree.
        if (input.HasAlpha)
            input.RequireAlpha("Converting the alpha mode");
        return input with { Alpha = Alpha };
    }

    /// <summary>Multiplies or divides the colour of every pixel by its alpha.</summary>
    void IInPlaceOperation.Execute(WorkingSurface surface)
    {
        AlphaMode from = surface.Info.Alpha;
        if (from == Alpha || !surface.Info.HasAlpha)
            return;

        bool premultiply = Alpha == AlphaMode.Premultiplied;
        int width = surface.Width;
        WorkingSurface.ForEachRow(surface.Height, surface.IsLarge, y =>
        {
            Span<float> row = surface.GetRow(y);
            for (int i = 0; i < width * 4; i += 4)
            {
                float alpha = row[i + 3];
                float scale = premultiply ? alpha : alpha > 0 ? 1f / alpha : 0f;
                row[i] *= scale;
                row[i + 1] *= scale;
                row[i + 2] *= scale;
            }
        });
    }
}
