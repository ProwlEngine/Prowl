// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture;

/// <summary>Which row of the picture a pixel buffer stores first.</summary>
public enum RowOrder
{
    /// <summary>The top row comes first, the usual order for image files.</summary>
    TopFirst = 0,

    /// <summary>The bottom row comes first, the order a lower left texture origin expects.</summary>
    BottomFirst,
}
