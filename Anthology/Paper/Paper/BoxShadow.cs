// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Drawing;
using System.Runtime.Serialization;

namespace Prowl.PaperUI;

/// <summary>
/// Represents a simple box shadow similar to CSS box-shadow.
/// </summary>
/// <param name="offsetX">How far the shadow is moved right of the element, in logical pixels.</param>
/// <param name="offsetY">How far the shadow is moved down from the element, in logical pixels.</param>
/// <param name="blur">The blur radius of the shadow in pixels.</param>
/// <param name="spread">How much the shadow expands (positive) or contracts (negative) relative to the element's bounds.</param>
/// <param name="color">The color of the shadow.</param>
/// <remarks>
/// The properties are marked <see cref="DataMemberAttribute"/> and have <c>init</c> accessors so
/// serializers that only write public fields or opted-in properties (such as saved designs) keep the
/// names these had when they were fields.
/// </remarks>
public readonly struct BoxShadow(float offsetX, float offsetY, float blur, float spread, Color color) : System.IEquatable<BoxShadow>
{
    /// <summary> How far the shadow is moved right of the element, in logical pixels. Negative moves it left. </summary>
    [DataMember]
    public float OffsetX { get; init; } = offsetX;

    /// <summary> How far the shadow is moved down from the element, in logical pixels. Negative moves it up. </summary>
    [DataMember]
    public float OffsetY { get; init; } = offsetY;

    /// <summary> The blur radius of the shadow in pixels. Larger values produce a softer, more spread-out blur. </summary>
    [DataMember]
    public float Blur { get; init; } = blur;

    /// <summary> How much the shadow expands (positive values) or contracts (negative values) relative to the element's bounds. </summary>
    [DataMember]
    public float Spread { get; init; } = spread;

    /// <summary> The color of the shadow. </summary>
    [DataMember]
    public Color Color { get; init; } = color;

    /// <summary>Default empty shadow.</summary>
    public static readonly BoxShadow None = new BoxShadow(0, 0, 0, 0, Color.Transparent);

    /// <summary>Returns true if the shadow has a visible effect.</summary>
    public bool IsVisible => Color.A > 0;

    /// <summary>
    /// Interpolates between two box shadows.
    /// </summary>
    /// <param name="start">The shadow at <paramref name="t"/> = 0.</param>
    /// <param name="end">The shadow at <paramref name="t"/> = 1.</param>
    /// <param name="t">How far to blend from <paramref name="start"/> to <paramref name="end"/>, from 0 to 1.</param>
    /// <returns>The blended shadow.</returns>
    public static BoxShadow Lerp(BoxShadow start, BoxShadow end, float t)
    {
        Color LerpColor(Color a, Color b)
        {
            // A fully-transparent endpoint carries no meaningful RGB (System.Drawing's Transparent
            // is white), so adopt the other endpoint's RGB and only fade alpha. Otherwise a shadow
            // animating in from None would sweep through a white glow before reaching its colour.
            if (a.A == 0) a = Color.FromArgb(0, b.R, b.G, b.B);
            if (b.A == 0) b = Color.FromArgb(0, a.R, a.G, a.B);
            int r = (int)(a.R + (b.R - a.R) * t);
            int g = (int)(a.G + (b.G - a.G) * t);
            int bVal = (int)(a.B + (b.B - a.B) * t);
            int aVal = (int)(a.A + (b.A - a.A) * t);
            return Color.FromArgb(aVal, r, g, bVal);
        }

        return new BoxShadow(
            start.OffsetX + (end.OffsetX - start.OffsetX) * t,
            start.OffsetY + (end.OffsetY - start.OffsetY) * t,
            start.Blur + (end.Blur - start.Blur) * t,
            start.Spread + (end.Spread - start.Spread) * t,
            LerpColor(start.Color, end.Color)
        );
    }

    /// <summary>Determines whether this shadow has the same offset, blur, spread and color as another.</summary>
    /// <param name="other">The shadow to compare with.</param>
    /// <returns><c>true</c> if the shadows are equal; otherwise <c>false</c>.</returns>
    public bool Equals(BoxShadow other) =>
        OffsetX.Equals(other.OffsetX)
            && OffsetY.Equals(other.OffsetY)
            && Blur.Equals(other.Blur)
            && Spread.Equals(other.Spread)
            && Color.Equals(other.Color);

    /// <summary>Determines whether this shadow equals another object.</summary>
    /// <param name="obj">The object to compare with.</param>
    /// <returns><c>true</c> if <paramref name="obj"/> is a <see cref="BoxShadow"/> with the same values; otherwise <c>false</c>.</returns>
    public override bool Equals(object? obj) => obj is BoxShadow other && Equals(other);

    /// <summary>Returns a hash code built from every property.</summary>
    /// <returns>The hash code.</returns>
    public override int GetHashCode()
    {
        var hash = new System.HashCode();
        hash.Add(OffsetX);
        hash.Add(OffsetY);
        hash.Add(Blur);
        hash.Add(Spread);
        hash.Add(Color);
        return hash.ToHashCode();
    }

    /// <summary>Determines whether two shadows have the same offset, blur, spread and color.</summary>
    /// <param name="left">The first shadow.</param>
    /// <param name="right">The second shadow.</param>
    /// <returns><c>true</c> if the shadows are equal; otherwise <c>false</c>.</returns>
    public static bool operator ==(BoxShadow left, BoxShadow right) => left.Equals(right);

    /// <summary>Determines whether two shadows differ in offset, blur, spread or color.</summary>
    /// <param name="left">The first shadow.</param>
    /// <param name="right">The second shadow.</param>
    /// <returns><c>true</c> if the shadows differ; otherwise <c>false</c>.</returns>
    public static bool operator !=(BoxShadow left, BoxShadow right) => !left.Equals(right);
}
