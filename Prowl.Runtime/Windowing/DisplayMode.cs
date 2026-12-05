// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Globalization;

namespace Prowl.Runtime;

/// <summary>A resolution and refresh rate a display can run at, see <see cref="Display"/>.</summary>
/// <param name="width">The width, in pixels.</param>
/// <param name="height">The height, in pixels.</param>
/// <param name="refreshRate">The refresh rate in hertz, or 0 if it isn't known.</param>
public readonly struct DisplayMode(int width, int height, float refreshRate) : IEquatable<DisplayMode>
{
    /// <summary>Gets the width of the display, in pixels.</summary>
    public int Width { get; } = width;

    /// <summary>Gets the height of the display, in pixels.</summary>
    public int Height { get; } = height;

    /// <summary>Gets the refresh rate in hertz, or 0 if the platform doesn't report it.</summary>
    public float RefreshRate { get; } = refreshRate;

    /// <summary>Returns whether this mode has the same resolution and refresh rate as another.</summary>
    /// <param name="other">The mode to compare with.</param>
    /// <returns><c>true</c> if the modes are equal; otherwise <c>false</c>.</returns>
    public bool Equals(DisplayMode other) => Width == other.Width && Height == other.Height && RefreshRate.Equals(other.RefreshRate);

    /// <summary>Returns whether an object is a <see cref="DisplayMode"/> equal to this one.</summary>
    /// <param name="obj">The object to compare with.</param>
    /// <returns><c>true</c> if <paramref name="obj"/> is an equal mode; otherwise <c>false</c>.</returns>
    public override bool Equals(object? obj) => obj is DisplayMode other && Equals(other);

    /// <summary>Returns a hash code for this mode.</summary>
    /// <returns>A hash code combining the resolution and refresh rate.</returns>
    public override int GetHashCode() => HashCode.Combine(Width, Height, RefreshRate);

    /// <summary>Returns the mode as text, such as <c>1920x1080 @ 60Hz</c> or <c>1920x1080 @ 59.94Hz</c>.</summary>
    /// <returns>The mode as text.</returns>
    public override string ToString() => RefreshRate > 0
        ? string.Create(CultureInfo.InvariantCulture, $"{Width}x{Height} @ {RefreshRate:0.##}Hz")
        : $"{Width}x{Height}";

    /// <summary>Returns whether two modes are equal.</summary>
    /// <param name="left">The first mode.</param>
    /// <param name="right">The second mode.</param>
    /// <returns><c>true</c> if the modes are equal; otherwise <c>false</c>.</returns>
    public static bool operator ==(DisplayMode left, DisplayMode right) => left.Equals(right);

    /// <summary>Returns whether two modes differ.</summary>
    /// <param name="left">The first mode.</param>
    /// <param name="right">The second mode.</param>
    /// <returns><c>true</c> if the modes differ; otherwise <c>false</c>.</returns>
    public static bool operator !=(DisplayMode left, DisplayMode right) => !left.Equals(right);
}
