// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Processing;

/// <summary>
/// Treats red, green and blue as a tangent space normal and rebuilds it at unit length, with Z taken from X and Y as
/// shaders read it. Alpha is left alone. The result is linear, and a <see cref="BuildMipChainOperation"/> later in the
/// pipeline renormalizes every level it builds too. The normals are read as stored, so the image cannot be labelled
/// <see cref="ColorSpace.Srgb"/>; load it with <see cref="DecodeOptions.ColorSpace"/> set to
/// <see cref="ColorSpace.LinearSrgb"/>.
/// </summary>
public sealed record RenormalizeOperation : ImageOperation, IInPlaceOperation
{
    /// <summary>How the normal is stored in the channels.</summary>
    public NormalEncoding Encoding { get; init; } = NormalEncoding.Unsigned;

    /// <summary>A normal multiplied by alpha points elsewhere.</summary>
    internal override WorkingSurfaceInfo GetInputInfo(WorkingSurfaceInfo input) => input.WithStraightAlpha();

    /// <summary>Labels the result linear, and as holding normals, since it holds vectors rather than colour.</summary>
    internal override WorkingSurfaceInfo GetOutputInfo(WorkingSurfaceInfo input)
    {
        input.RefuseSrgb("Renormalizing");
        return input with { ColorSpace = ColorSpace.LinearSrgb, Normals = Encoding, HasColor = true };
    }

    /// <summary>Renormalizes every pixel.</summary>
    void IInPlaceOperation.Execute(WorkingSurface surface) => Resampling.Renormalize(surface, Encoding);
}
