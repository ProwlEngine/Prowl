// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Processing;

/// <summary>How <see cref="BuildMipChainOperation"/> filters each mip level from the one above it.</summary>
public enum MipmapFilter
{
    /// <summary>Each texel averages the two by two texels above it, as light when the image is sRGB.</summary>
    Box,

    /// <summary>
    /// Each level is resampled from the one above it with <see cref="ResizeFilter.Lanczos"/>, as light when the image
    /// is sRGB, which keeps the smaller levels sharper than a box does.
    /// </summary>
    Lanczos,
}

/// <summary>
/// Builds a full mip chain from the image, down to one pixel, each level filtered from the one above it. It must be
/// the last operation. Mips already in the source are dropped whether or not a pipeline has one.
/// When the image holds normals, because a <see cref="RenormalizeOperation"/> or
/// <see cref="ComputeNormalsFromHeightOperation"/> ran earlier in the pipeline, each level after the first is renormalized
/// too, since averaging shortens normals.
/// </summary>
public sealed record BuildMipChainOperation : ImageOperation
{
    /// <summary>How each level is filtered from the one above it.</summary>
    public MipmapFilter Filter { get; init; } = MipmapFilter.Box;

    /// <summary>
    /// An alpha test threshold, from zero to one, whose coverage every level keeps by scaling its alpha, or <c>null</c> to
    /// leave alpha as averaged.
    /// </summary>
    public float? CoverageCutoff { get; init; }

    /// <summary>Keeping coverage scales alpha alone, which premultiplied colour would have to follow.</summary>
    internal override WorkingSurfaceInfo GetInputInfo(WorkingSurfaceInfo input) =>
        CoverageCutoff is null ? input : input.WithStraightAlpha();

    /// <summary>
    /// The first level, which is the input's size and meaning. Needs a known colour space, and a known alpha mode to
    /// keep coverage.
    /// </summary>
    internal override WorkingSurfaceInfo GetOutputInfo(WorkingSurfaceInfo input)
    {
        input.RequireColorSpace("Building a mip chain");

        if (CoverageCutoff is float cutoff)
        {
            if (!(cutoff is >= 0f and <= 1f))
                throw new ArgumentOutOfRangeException(nameof(CoverageCutoff), cutoff, "The coverage cutoff is between zero and one.");
            input.RequireAlpha("Keeping alpha coverage");
        }

        return input;
    }
}
