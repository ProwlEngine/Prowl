// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture;

/// <summary>How a frame's pixels combine with the canvas underneath.</summary>
public enum FrameBlend
{
    /// <summary>Overwrite the destination region, alpha included.</summary>
    Source = 0,

    /// <summary>Composite over the destination using the frame's alpha.</summary>
    Over,
}
