// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Vector;

namespace Prowl.PaperUI;

/// <summary> An outline drawn around every glyph of an element's text. </summary>
/// <param name="color">The color of the outline.</param>
/// <param name="width">How far the outline reaches past the glyph edge, in logical pixels.</param>
public readonly struct TextOutline(Color color, float width) : System.IEquatable<TextOutline>
{
    /// <summary> The color of the outline. </summary>
    public Color Color { get; } = color;

    /// <summary> How far the outline reaches past the glyph edge, in logical pixels. </summary>
    public float Width { get; } = width;

    /// <summary> No outline: transparent, with no width. </summary>
    public static readonly TextOutline None = new(Color.Transparent, 0);

    /// <summary> Whether the outline draws anything, which needs both some opacity and some width. </summary>
    public bool IsVisible => Color.A > 0 && Width > 0;

    /// <summary> Blends between two outlines, interpolating the color and width. </summary>
    /// <param name="start">The outline at <paramref name="t"/> = 0.</param>
    /// <param name="end">The outline at <paramref name="t"/> = 1.</param>
    /// <param name="t">How far to blend from <paramref name="start"/> to <paramref name="end"/>, from 0 to 1.</param>
    /// <returns>The blended outline.</returns>
    public static TextOutline Lerp(TextOutline start, TextOutline end, float t) =>
        new(ElementStyle.InterpolateColor(start.Color, end.Color, t), start.Width + (end.Width - start.Width) * t);

    /// <summary>Determines whether this outline has the same color and width as another.</summary>
    /// <param name="other">The outline to compare with.</param>
    /// <returns><c>true</c> if the outlines are equal; otherwise <c>false</c>.</returns>
    public bool Equals(TextOutline other) =>
        Color.Equals(other.Color)
            && Width.Equals(other.Width);

    /// <summary>Determines whether this outline equals another object.</summary>
    /// <param name="obj">The object to compare with.</param>
    /// <returns><c>true</c> if <paramref name="obj"/> is a <see cref="TextOutline"/> with the same color and width; otherwise <c>false</c>.</returns>
    public override bool Equals(object? obj) => obj is TextOutline other && Equals(other);

    /// <summary>Returns a hash code built from the color and width.</summary>
    /// <returns>The hash code.</returns>
    public override int GetHashCode()
    {
        var hash = new System.HashCode();
        hash.Add(Color);
        hash.Add(Width);
        return hash.ToHashCode();
    }

    /// <summary>Determines whether two outlines have the same color and width.</summary>
    /// <param name="left">The first outline.</param>
    /// <param name="right">The second outline.</param>
    /// <returns><c>true</c> if the outlines are equal; otherwise <c>false</c>.</returns>
    public static bool operator ==(TextOutline left, TextOutline right) => left.Equals(right);

    /// <summary>Determines whether two outlines differ in color or width.</summary>
    /// <param name="left">The first outline.</param>
    /// <param name="right">The second outline.</param>
    /// <returns><c>true</c> if the outlines differ; otherwise <c>false</c>.</returns>
    public static bool operator !=(TextOutline left, TextOutline right) => !left.Equals(right);
}

/// <summary> A drop shadow under an element's text, the shape of the text and its outline. </summary>
/// <param name="color">The color of the shadow.</param>
/// <param name="offsetX">How far the shadow is moved right of the text, in logical pixels.</param>
/// <param name="offsetY">How far the shadow is moved down from the text, in logical pixels.</param>
/// <param name="blur">The width in logical pixels the shadow edge fades over. 0 gives a hard edge.</param>
public readonly struct TextShadow(Color color, float offsetX, float offsetY, float blur = 0) : System.IEquatable<TextShadow>
{
    /// <summary> The color of the shadow. </summary>
    public Color Color { get; } = color;

    /// <summary> How far the shadow is moved right of the text, in logical pixels. Negative moves it left. </summary>
    public float OffsetX { get; } = offsetX;

    /// <summary> How far the shadow is moved down from the text, in logical pixels. Negative moves it up. </summary>
    public float OffsetY { get; } = offsetY;

    /// <summary> How soft the shadow edge is, the width in logical pixels it fades over. </summary>
    public float Blur { get; } = blur;

    /// <summary> No shadow: transparent, with no offset or blur. </summary>
    public static readonly TextShadow None = new(Color.Transparent, 0, 0);

    /// <summary> Whether the shadow draws anything, which needs some opacity. </summary>
    public bool IsVisible => Color.A > 0;

    /// <summary> Blends between two shadows, interpolating the color, offset and blur. </summary>
    /// <param name="start">The shadow at <paramref name="t"/> = 0.</param>
    /// <param name="end">The shadow at <paramref name="t"/> = 1.</param>
    /// <param name="t">How far to blend from <paramref name="start"/> to <paramref name="end"/>, from 0 to 1.</param>
    /// <returns>The blended shadow.</returns>
    public static TextShadow Lerp(TextShadow start, TextShadow end, float t) =>
        new(ElementStyle.InterpolateColor(start.Color, end.Color, t),
            start.OffsetX + (end.OffsetX - start.OffsetX) * t,
            start.OffsetY + (end.OffsetY - start.OffsetY) * t,
            start.Blur + (end.Blur - start.Blur) * t);

    /// <summary>Determines whether this shadow has the same color, offset and blur as another.</summary>
    /// <param name="other">The shadow to compare with.</param>
    /// <returns><c>true</c> if the shadows are equal; otherwise <c>false</c>.</returns>
    public bool Equals(TextShadow other) =>
        Color.Equals(other.Color)
            && OffsetX.Equals(other.OffsetX)
            && OffsetY.Equals(other.OffsetY)
            && Blur.Equals(other.Blur);

    /// <summary>Determines whether this shadow equals another object.</summary>
    /// <param name="obj">The object to compare with.</param>
    /// <returns><c>true</c> if <paramref name="obj"/> is a <see cref="TextShadow"/> with the same color, offset and blur; otherwise <c>false</c>.</returns>
    public override bool Equals(object? obj) => obj is TextShadow other && Equals(other);

    /// <summary>Returns a hash code built from the color, offset and blur.</summary>
    /// <returns>The hash code.</returns>
    public override int GetHashCode()
    {
        var hash = new System.HashCode();
        hash.Add(Color);
        hash.Add(OffsetX);
        hash.Add(OffsetY);
        hash.Add(Blur);
        return hash.ToHashCode();
    }

    /// <summary>Determines whether two shadows have the same color, offset and blur.</summary>
    /// <param name="left">The first shadow.</param>
    /// <param name="right">The second shadow.</param>
    /// <returns><c>true</c> if the shadows are equal; otherwise <c>false</c>.</returns>
    public static bool operator ==(TextShadow left, TextShadow right) => left.Equals(right);

    /// <summary>Determines whether two shadows differ in color, offset or blur.</summary>
    /// <param name="left">The first shadow.</param>
    /// <param name="right">The second shadow.</param>
    /// <returns><c>true</c> if the shadows differ; otherwise <c>false</c>.</returns>
    public static bool operator !=(TextShadow left, TextShadow right) => !left.Equals(right);
}
