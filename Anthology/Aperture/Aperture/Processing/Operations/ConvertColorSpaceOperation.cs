// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Processing;

/// <summary>
/// Converts the image to another colour space, keeping the light each pixel represents. The result is stored in that
/// colour space, and operations after this one see it. To say what an image's values mean when the source does not,
/// set <see cref="DecodeOptions.ColorSpace"/> instead.
/// </summary>
public sealed record ConvertColorSpaceOperation : ImageOperation, IInPlaceOperation
{
    /// <summary>The colour space to convert to. Cannot be <see cref="ColorSpace.Unspecified"/>.</summary>
    public required ColorSpace ColorSpace { get; init; }

    /// <summary>The new colour space; needs a known one to convert from.</summary>
    internal override WorkingSurfaceInfo GetOutputInfo(WorkingSurfaceInfo input)
    {
        if (ColorSpace is not (ColorSpace.Srgb or ColorSpace.LinearSrgb))
            throw new ArgumentOutOfRangeException(nameof(ColorSpace), ColorSpace, "Convert to a known colour space.");

        input.RequireColorSpace("Converting the colour space");
        return input with { ColorSpace = ColorSpace };
    }

    /// <summary>Whether the image is already in the colour space, so its stored values keep the same curve.</summary>
    internal override bool CanSkip(WorkingSurfaceInfo input) => input.ColorSpace == ColorSpace;

    /// <summary>
    /// Leaves the pixels as they are. Every colour space there is shares the sRGB primaries, and the working format
    /// holds light without a curve, so only the label, which decides the curve the result is stored with, changes.
    /// </summary>
    void IInPlaceOperation.Execute(WorkingSurface surface)
    {
    }
}
