// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture;

/// <summary>How long a block encoder searches for the best block. The output size never changes.</summary>
public enum TextureEncodeQuality
{
    /// <summary>A quick search, for previews and iteration.</summary>
    Fast,

    /// <summary>Most of the quality of a thorough search at a fraction of the time.</summary>
    Balanced,

    /// <summary>Searches far more candidates per block, for final builds.</summary>
    Thorough,
}
