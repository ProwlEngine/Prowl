// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture;

/// <summary>How the colour channels relate to the alpha channel.</summary>
public enum AlphaMode
{
    /// <summary>The source does not say, or there is no alpha to speak of.</summary>
    Unspecified = 0,

    /// <summary>Colour is stored independently of alpha.</summary>
    Straight,

    /// <summary>Colour has already been multiplied by alpha.</summary>
    Premultiplied,
}
