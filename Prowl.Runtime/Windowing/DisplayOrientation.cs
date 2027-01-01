// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Runtime;

/// <summary>Which way a display is turned, see <see cref="Display.Orientation"/>.</summary>
public enum DisplayOrientation
{
    /// <summary>The platform doesn't report the display's orientation.</summary>
    Unknown,

    /// <summary>Wider than it is tall, the right way up.</summary>
    Landscape,

    /// <summary>Wider than it is tall, upside down.</summary>
    LandscapeFlipped,

    /// <summary>Taller than it is wide, the right way up.</summary>
    Portrait,

    /// <summary>Taller than it is wide, upside down.</summary>
    PortraitFlipped
}
