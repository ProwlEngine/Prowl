// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture;

/// <summary>How a normal's X, Y and Z are stored in the red, green and blue channels.</summary>
public enum NormalEncoding
{
    /// <summary>Each component is stored as <c>n * 0.5 + 0.5</c>, so zero to one covers minus one to one.</summary>
    Unsigned,

    /// <summary>Each component is stored as it is, from minus one to one, which only floating point formats hold.</summary>
    Signed,
}
