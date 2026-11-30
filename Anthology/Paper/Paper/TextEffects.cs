// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Vector;

namespace Prowl.PaperUI;

/// <summary> An outline drawn around every glyph of an element's text. </summary>
public struct TextOutline
{
    public Color Color;
    /// <summary> How far the outline reaches past the glyph edge, in logical pixels. </summary>
    public float Width;

    public TextOutline(Color color, float width)
    {
        Color = color;
        Width = width;
    }

    public static readonly TextOutline None = new(Color.Transparent, 0);

    public readonly bool IsVisible => Color.A > 0 && Width > 0;

    public static TextOutline Lerp(TextOutline start, TextOutline end, float t) =>
        new(ElementStyle.InterpolateColor(start.Color, end.Color, t), start.Width + (end.Width - start.Width) * t);
}

/// <summary> A drop shadow under an element's text, the shape of the text and its outline. </summary>
public struct TextShadow
{
    public Color Color;
    public float OffsetX;
    public float OffsetY;
    /// <summary> How soft the shadow edge is, the width in logical pixels it fades over. </summary>
    public float Blur;

    public TextShadow(Color color, float offsetX, float offsetY, float blur = 0)
    {
        Color = color;
        OffsetX = offsetX;
        OffsetY = offsetY;
        Blur = blur;
    }

    public static readonly TextShadow None = new(Color.Transparent, 0, 0);

    public readonly bool IsVisible => Color.A > 0;

    public static TextShadow Lerp(TextShadow start, TextShadow end, float t) =>
        new(ElementStyle.InterpolateColor(start.Color, end.Color, t),
            start.OffsetX + (end.OffsetX - start.OffsetX) * t,
            start.OffsetY + (end.OffsetY - start.OffsetY) * t,
            start.Blur + (end.Blur - start.Blur) * t);
}
