// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Drawing;
using System.Runtime.Serialization;

namespace Prowl.PaperUI;

/// <summary>
/// Describes a gradient brush used for filling shapes.
/// Values are relative to the element's rectangle unless otherwise noted.
/// </summary>
/// <remarks>
/// Create one with <see cref="Linear"/>, <see cref="Radial"/> or <see cref="Box"/>.
/// </remarks>
public readonly struct Gradient : System.IEquatable<Gradient>
{
    /// <summary> The kind of gradient, which decides which of the other properties are used. </summary>
    [DataMember]
    public GradientType Type { get; init; }

    /// <summary> The color at the start of a linear gradient, or the inner color of a radial or box gradient. </summary>
    [DataMember]
    public Color Color1 { get; init; }

    /// <summary> The color at the end of a linear gradient, or the outer color of a radial or box gradient. </summary>
    [DataMember]
    public Color Color2 { get; init; }

    /// <summary> The X of a linear gradient's start point, or of a radial or box gradient's center, relative to the element's width. </summary>
    [DataMember]
    public float X1 { get; init; }

    /// <summary> The Y of a linear gradient's start point, or of a radial or box gradient's center, relative to the element's height. </summary>
    [DataMember]
    public float Y1 { get; init; }

    /// <summary> The X of a linear gradient's end point, relative to the element's width. </summary>
    [DataMember]
    public float X2 { get; init; }

    /// <summary> The Y of a linear gradient's end point, relative to the element's height. </summary>
    [DataMember]
    public float Y2 { get; init; }

    /// <summary> Where a radial gradient starts fading from <see cref="Color1"/>, relative to the smaller of the element's width and height. </summary>
    [DataMember]
    public float InnerRadius { get; init; }

    /// <summary> Where a radial gradient reaches <see cref="Color2"/>, relative to the smaller of the element's width and height. </summary>
    [DataMember]
    public float OuterRadius { get; init; }

    /// <summary> The width of a box gradient's box, relative to the element's width. </summary>
    [DataMember]
    public float Width { get; init; }

    /// <summary> The height of a box gradient's box, relative to the element's height. </summary>
    [DataMember]
    public float Height { get; init; }

    /// <summary> The corner radius of a box gradient's box, relative to the smaller of the element's width and height. </summary>
    [DataMember]
    public float Radius { get; init; }

    /// <summary> How far a box gradient's edge fades, relative to the smaller of the element's width and height. </summary>
    [DataMember]
    public float Feather { get; init; }

    /// <summary> No gradient. An element with it shows its background color instead. </summary>
    public static Gradient None { get; } = new Gradient { Type = GradientType.None };

    /// <summary> Creates a gradient that blends between two colors along a line. </summary>
    /// <param name="x1">The X of the start point, relative to the element's width.</param>
    /// <param name="y1">The Y of the start point, relative to the element's height.</param>
    /// <param name="x2">The X of the end point, relative to the element's width.</param>
    /// <param name="y2">The Y of the end point, relative to the element's height.</param>
    /// <param name="color1">The color at the start point.</param>
    /// <param name="color2">The color at the end point.</param>
    /// <returns>The linear gradient.</returns>
    public static Gradient Linear(float x1, float y1, float x2, float y2, Color color1, Color color2)
    {
        return new Gradient
        {
            Type = GradientType.Linear,
            X1 = x1,
            Y1 = y1,
            X2 = x2,
            Y2 = y2,
            Color1 = color1,
            Color2 = color2
        };
    }

    /// <summary> Creates a gradient that blends between two colors outward from a center point. </summary>
    /// <param name="centerX">The X of the center, relative to the element's width.</param>
    /// <param name="centerY">The Y of the center, relative to the element's height.</param>
    /// <param name="innerRadius">Where the fade from <paramref name="innerColor"/> starts, relative to the smaller of the element's width and height.</param>
    /// <param name="outerRadius">Where the fade reaches <paramref name="outerColor"/>, relative to the smaller of the element's width and height.</param>
    /// <param name="innerColor">The color inside <paramref name="innerRadius"/>.</param>
    /// <param name="outerColor">The color outside <paramref name="outerRadius"/>.</param>
    /// <returns>The radial gradient.</returns>
    public static Gradient Radial(float centerX, float centerY, float innerRadius, float outerRadius, Color innerColor, Color outerColor)
    {
        return new Gradient
        {
            Type = GradientType.Radial,
            X1 = centerX,
            Y1 = centerY,
            InnerRadius = innerRadius,
            OuterRadius = outerRadius,
            Color1 = innerColor,
            Color2 = outerColor
        };
    }

    /// <summary> Creates a gradient that fades from a rounded box outward, like a soft glow or shadow. </summary>
    /// <param name="centerX">The X of the box's center, relative to the element's width.</param>
    /// <param name="centerY">The Y of the box's center, relative to the element's height.</param>
    /// <param name="width">The box's width, relative to the element's width.</param>
    /// <param name="height">The box's height, relative to the element's height.</param>
    /// <param name="radius">The box's corner radius, relative to the smaller of the element's width and height.</param>
    /// <param name="feather">How far the box's edge fades, relative to the smaller of the element's width and height.</param>
    /// <param name="innerColor">The color inside the box.</param>
    /// <param name="outerColor">The color outside the faded edge.</param>
    /// <returns>The box gradient.</returns>
    public static Gradient Box(float centerX, float centerY, float width, float height, float radius, float feather, Color innerColor, Color outerColor)
    {
        return new Gradient
        {
            Type = GradientType.Box,
            X1 = centerX,
            Y1 = centerY,
            Width = width,
            Height = height,
            Radius = radius,
            Feather = feather,
            Color1 = innerColor,
            Color2 = outerColor
        };
    }

    /// <summary>
    /// Interpolates between two gradients. If the gradient types differ the
    /// transition snaps to the end gradient when complete.
    /// </summary>
    /// <param name="start">The gradient at <paramref name="t"/> = 0.</param>
    /// <param name="end">The gradient at <paramref name="t"/> = 1.</param>
    /// <param name="t">How far to blend from <paramref name="start"/> to <paramref name="end"/>, from 0 to 1.</param>
    /// <returns>The blended gradient.</returns>
    public static Gradient Lerp(Gradient start, Gradient end, float t)
    {
        if (t >= 1) return end;

        // If the gradient types differ, hold the start until the end of the transition
        if (start.Type != end.Type)
            return t < 1 ? start : end;

        Color LerpColor(Color a, Color b)
        {
            // A fully-transparent endpoint carries no meaningful RGB (System.Drawing's Transparent
            // is white), so adopt the other endpoint's RGB and only fade alpha — otherwise a gradient
            // stop animating to/from transparent would sweep through white.
            if (a.A == 0) a = Color.FromArgb(0, b.R, b.G, b.B);
            if (b.A == 0) b = Color.FromArgb(0, a.R, a.G, a.B);
            int r = (int)(a.R + (b.R - a.R) * t);
            int g = (int)(a.G + (b.G - a.G) * t);
            int bVal = (int)(a.B + (b.B - a.B) * t);
            int aVal = (int)(a.A + (b.A - a.A) * t);
            return Color.FromArgb(aVal, r, g, bVal);
        }

        return new Gradient
        {
            Type = start.Type,
            Color1 = LerpColor(start.Color1, end.Color1),
            Color2 = LerpColor(start.Color2, end.Color2),
            X1 = start.X1 + (end.X1 - start.X1) * t,
            Y1 = start.Y1 + (end.Y1 - start.Y1) * t,
            X2 = start.X2 + (end.X2 - start.X2) * t,
            Y2 = start.Y2 + (end.Y2 - start.Y2) * t,
            InnerRadius = start.InnerRadius + (end.InnerRadius - start.InnerRadius) * t,
            OuterRadius = start.OuterRadius + (end.OuterRadius - start.OuterRadius) * t,
            Width = start.Width + (end.Width - start.Width) * t,
            Height = start.Height + (end.Height - start.Height) * t,
            Radius = start.Radius + (end.Radius - start.Radius) * (float)t,
            Feather = start.Feather + (end.Feather - start.Feather) * (float)t
        };
    }

    /// <summary>Determines whether this value has the same values as another.</summary>
    /// <param name="other">The value to compare with.</param>
    /// <returns><c>true</c> if every property is equal; otherwise <c>false</c>.</returns>
    public bool Equals(Gradient other) =>
        Type == other.Type
            && Color1.Equals(other.Color1)
            && Color2.Equals(other.Color2)
            && X1.Equals(other.X1)
            && Y1.Equals(other.Y1)
            && X2.Equals(other.X2)
            && Y2.Equals(other.Y2)
            && InnerRadius.Equals(other.InnerRadius)
            && OuterRadius.Equals(other.OuterRadius)
            && Width.Equals(other.Width)
            && Height.Equals(other.Height)
            && Radius.Equals(other.Radius)
            && Feather.Equals(other.Feather);

    /// <summary>Determines whether this value equals another object.</summary>
    /// <param name="obj">The object to compare with.</param>
    /// <returns><c>true</c> if <paramref name="obj"/> is a <see cref="Gradient"/> with the same values; otherwise <c>false</c>.</returns>
    public override bool Equals(object? obj) => obj is Gradient other && Equals(other);

    /// <summary>Returns a hash code built from every property.</summary>
    /// <returns>The hash code.</returns>
    public override int GetHashCode()
    {
        var hash = new System.HashCode();
        hash.Add(Type);
        hash.Add(Color1);
        hash.Add(Color2);
        hash.Add(X1);
        hash.Add(Y1);
        hash.Add(X2);
        hash.Add(Y2);
        hash.Add(InnerRadius);
        hash.Add(OuterRadius);
        hash.Add(Width);
        hash.Add(Height);
        hash.Add(Radius);
        hash.Add(Feather);
        return hash.ToHashCode();
    }

    /// <summary>Determines whether two values have the same values.</summary>
    /// <param name="left">The first value.</param>
    /// <param name="right">The second value.</param>
    /// <returns><c>true</c> if the values are equal; otherwise <c>false</c>.</returns>
    public static bool operator ==(Gradient left, Gradient right) => left.Equals(right);

    /// <summary>Determines whether two values differ in any property.</summary>
    /// <param name="left">The first value.</param>
    /// <param name="right">The second value.</param>
    /// <returns><c>true</c> if the values differ; otherwise <c>false</c>.</returns>
    public static bool operator !=(Gradient left, Gradient right) => !left.Equals(right);
}
