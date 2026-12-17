// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Processing;

/// <summary>
/// Stores the result, every mip level included, in a chosen pixel format, putting back the sRGB curve when the image is
/// labelled sRGB. It must be the last operation in a pipeline, after any <see cref="BuildMipChainOperation"/>. Channels the
/// format lacks are dropped. Without one, the result is stored in the source's own format, which must be able to hold
/// every channel the operations leave holding data.
/// </summary>
public sealed record ConvertPixelFormatOperation : ImageOperation
{
    /// <summary>The pixel format to store.</summary>
    public required PixelFormat Format { get; init; }

    /// <summary>The input unchanged; the format must be a real pixel format.</summary>
    internal override WorkingSurfaceInfo GetOutputInfo(WorkingSurfaceInfo input)
    {
        if (Format == PixelFormat.Unknown)
            throw new ArgumentOutOfRangeException(nameof(Format), Format, "The output format must be a real pixel format.");

        return input;
    }
}
