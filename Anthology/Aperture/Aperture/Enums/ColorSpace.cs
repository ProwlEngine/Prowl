// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture;

/// <summary>
/// What the stored colour values mean: which primaries they are measured against and which
/// curve, if any, maps them to light. Alpha is never encoded with a curve.
/// </summary>
public enum ColorSpace
{
    /// <summary>The source does not say. Code that depends on the curve refuses this rather than guessing.</summary>
    Unspecified = 0,

    /// <summary>sRGB primaries with the sRGB transfer curve, as most 8-bit images are.</summary>
    Srgb,

    /// <summary>sRGB primaries with no curve, so a stored value is proportional to light.</summary>
    LinearSrgb,
}
