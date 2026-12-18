// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture;

/// <summary>How hard an encoder works to make the output small.</summary>
public enum CompressionEffort
{
    /// <summary>No compression at all, for a file that is about to be thrown away.</summary>
    None,

    /// <summary>Compresses, but spends as little time as possible doing it.</summary>
    Fastest,

    /// <summary>The balance an encoder would pick if it were not asked.</summary>
    Balanced,

    /// <summary>Spends noticeably longer for a noticeably smaller file.</summary>
    Smallest,
}
