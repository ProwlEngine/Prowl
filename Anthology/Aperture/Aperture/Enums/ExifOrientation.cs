// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture;

/// <summary>
/// The Exif orientation tag. Values describe the transform needed to bring stored pixels into
/// display order, matching Exif tag 0x0112.
/// </summary>
public enum ExifOrientation
{
    /// <summary>No orientation recorded; treat as <see cref="TopLeft"/>.</summary>
    Unspecified = 0,

    /// <summary>Row 0 is the visual top, column 0 the visual left. No transform needed.</summary>
    TopLeft = 1,

    /// <summary>Mirrored horizontally.</summary>
    TopRight = 2,

    /// <summary>Rotated 180 degrees.</summary>
    BottomRight = 3,

    /// <summary>Mirrored vertically.</summary>
    BottomLeft = 4,

    /// <summary>Mirrored horizontally then rotated 270 degrees clockwise.</summary>
    LeftTop = 5,

    /// <summary>Rotated 90 degrees clockwise.</summary>
    RightTop = 6,

    /// <summary>Mirrored horizontally then rotated 90 degrees clockwise.</summary>
    RightBottom = 7,

    /// <summary>Rotated 270 degrees clockwise.</summary>
    LeftBottom = 8,
}
