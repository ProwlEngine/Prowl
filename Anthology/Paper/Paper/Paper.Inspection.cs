// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;

using Prowl.PaperUI.LayoutEngine;
using Prowl.Vector;
using Prowl.Vector.Spatial;

namespace Prowl.PaperUI;

/// <summary>One element of a laid out frame, as captured by <see cref="Paper.CaptureLayout"/>.</summary>
public readonly record struct PaperElement
{
    /// <summary>The live element. Only valid until the next <see cref="Paper.BeginFrame"/>, unlike the other values.</summary>
    public ElementHandle Handle { get; init; }

    /// <summary>The element's ID. The same from frame to frame, but not from one run of the program to the next.</summary>
    public int ID { get; init; }

    /// <summary>The string the element was created with, or empty for the root or an element created without one.</summary>
    public string Key { get; init; }

    /// <summary>The element's own text, or empty when it has none or the text is masked.</summary>
    public string Text { get; init; }

    /// <summary>Index of the parent in the captured list, or -1 for the root.</summary>
    public int Parent { get; init; }

    /// <summary>How many ancestors the element has.</summary>
    public int Depth { get; init; }

    /// <summary>Where the element is on the canvas, with every transform applied. For a rotated element, the upright box around it.</summary>
    public Rect Bounds { get; init; }

    /// <summary>
    /// The part of the canvas the element can draw in: the viewport, cut down by every ancestor that clips it. A rotated
    /// ancestor counts as the upright box around it, so the corners it really cuts off are missed.
    /// </summary>
    public Rect Clip { get; init; }

    /// <summary><see cref="Clip"/>, but without an edge in the directions a scroll container can bring content into view from.</summary>
    public Rect ReachableClip { get; init; }

    /// <summary>Whether the element draws at all: neither it nor an ancestor is hidden or fully transparent.</summary>
    public bool Visible { get; init; }

    /// <summary>Whether the element clips its content.</summary>
    public bool Clips { get; init; }

    /// <summary>Whether the element handles the scroll wheel.</summary>
    public bool Scrolls { get; init; }

    /// <summary>The part of <see cref="Bounds"/> inside <see cref="Clip"/>. Has no area when the element is entirely out of view.</summary>
    public Rect VisibleBounds => Paper.IntersectRects(Clip, Bounds);
}

/// <summary>An element that reaches past the area it can be seen in, and by how many pixels on each side.</summary>
public readonly record struct PaperOverflow(PaperElement Element, float Left, float Top, float Right, float Bottom);

public partial class Paper
{
    // The clip an element draws under, and the same clip with the scrollable directions left open.
    private readonly record struct ClipArea(Rect Clip, Rect Reachable);

    /// <summary>
    /// Captures every element of the last laid out frame, parents before their children. Hidden elements are
    /// included, the DevTools' own are not. Empty before the first frame and while one is being built.
    /// </summary>
    /// <returns>The captured elements, the root first.</returns>
    public List<PaperElement> CaptureLayout()
    {
        if (!_layoutValid) return [];

        List<PaperElement> elements = [with(_elementCount - _freeIndices.Count)];
        var viewport = new ClipArea(ScreenRect, ScreenRect);
        CaptureElement(_rootElementHandle, -1, 0, true, Transform2D.Identity, viewport, viewport, Layer.Base, elements);
        return elements;
    }

    /// <summary>
    /// Finds the visible elements of the last laid out frame that are cut off by the viewport or by an ancestor that
    /// clips. Content a scroll container can bring into view does not count. Empty before the first frame and while one is
    /// being built.
    /// </summary>
    /// <remarks>
    /// Paper cannot tell content meant to scroll sideways from content that is too wide by mistake. A direct child wider
    /// than its scroll container, such as one with an <c>Auto</c> width and a long line in it, is taken as sideways scrolled
    /// content, so neither it nor anything inside it is reported for reaching past the left or right edge.
    /// </remarks>
    /// <param name="tolerance">How many pixels an element may reach past an edge without being reported.</param>
    /// <returns>The overflowing elements, parents before their children.</returns>
    public List<PaperOverflow> FindOverflows(float tolerance)
    {
        List<PaperOverflow> overflows = [];
        foreach (PaperElement element in CaptureLayout())
        {
            Rect bounds = element.Bounds, clip = element.ReachableClip;
            if (!element.Visible || bounds.Size.X <= 0f || bounds.Size.Y <= 0f) continue;

            float left = Maths.Max(0f, clip.Min.X - bounds.Min.X);
            float top = Maths.Max(0f, clip.Min.Y - bounds.Min.Y);
            float right = Maths.Max(0f, bounds.Max.X - clip.Max.X);
            float bottom = Maths.Max(0f, bounds.Max.Y - clip.Max.Y);
            if (left > tolerance || top > tolerance || right > tolerance || bottom > tolerance)
                overflows.Add(new PaperOverflow(element, left, top, right, bottom));
        }
        return overflows;
    }

    // Follows RenderElement, down to how transforms combine. A raised layer draws later, clipped only by the element
    // that holds its layer.
    private void CaptureElement(ElementHandle handle, int parent, int depth, bool visible, Transform2D transform, ClipArea clip, ClipArea layerClip, int layer, List<PaperElement> elements)
    {
        ref ElementData data = ref handle.Data;
        if (_devTools.IsOwnElement(data.ID)) return;

        visible = visible && IsDrawn(data);
        if (data.Layer > layer)
        {
            clip = layerClip;
            layer = data.Layer;
        }

        if (!data._isIdentityTransform) transform *= data._localTransform;
        Rect bounds = TransformBoundsAABB(transform, data.LayoutRect);
        int index = elements.Count;
        elements.Add(new PaperElement
        {
            Handle = handle,
            ID = data.ID,
            Key = data.Key ?? "",
            Text = data.MaskChar.HasValue ? "" : data.Paragraph ?? "",
            Parent = parent,
            Depth = depth,
            Bounds = bounds,
            Clip = clip.Clip,
            ReachableClip = clip.Reachable,
            Visible = visible,
            Clips = data._scissorEnabled,
            Scrolls = data.OnScroll != null,
        });

        if (data._scissorEnabled)
            clip = new ClipArea(IntersectRects(clip.Clip, bounds), OpenScrolledAxes(data, layer, IntersectRects(clip.Reachable, bounds)));
        if (data._isolateLayers)
        {
            layerClip = clip;
            layer = Layer.Base;
        }

        foreach (int child in data.ChildIndices)
            CaptureElement(new ElementHandle(this, child), index, depth + 1, visible, transform, clip, layerClip, layer, elements);
    }

    // The same test RenderElement skips an element by, so an opacity that is not a number counts as drawn here too.
    private static bool IsDrawn(in ElementData data) => data.Visible && !(data._elementStyle.GetOpacity() <= 0f);

    // Paper has no scroll container of its own. One is an element that clips, handles the wheel, and holds content
    // reaching past its edges, and it scrolls along the axes its content reaches past them on. A child raised above the
    // layer the container draws in escapes its clip, so it is not content.
    private Rect OpenScrolledAxes(in ElementData container, int layer, Rect clip)
    {
        if (container.OnScroll == null) return clip;

        const float Rounding = 0.5f;
        Rect view = container.LayoutRect;
        foreach (int index in container.ChildIndices)
        {
            ref ElementData child = ref GetElementData(index);
            if (!IsDrawn(child) || (child.Layer > layer && !container._isolateLayers)) continue;

            Rect content = child._isIdentityTransform ? child.LayoutRect : TransformBoundsAABB(child._localTransform, child.LayoutRect);
            if (content.Min.X < view.Min.X - Rounding || content.Max.X > view.Max.X + Rounding)
            {
                clip.Min.X = float.NegativeInfinity;
                clip.Max.X = float.PositiveInfinity;
            }
            if (content.Min.Y < view.Min.Y - Rounding || content.Max.Y > view.Max.Y + Rounding)
            {
                clip.Min.Y = float.NegativeInfinity;
                clip.Max.Y = float.PositiveInfinity;
            }
        }
        return clip;
    }

    /// <summary>
    /// The area two rectangles share. When they are apart, a rectangle without any area on the edge of
    /// <paramref name="outer"/> nearest to <paramref name="inner"/>.
    /// </summary>
    internal static Rect IntersectRects(Rect outer, Rect inner)
    {
        float minX = Maths.Min(Maths.Max(outer.Min.X, inner.Min.X), outer.Max.X), minY = Maths.Min(Maths.Max(outer.Min.Y, inner.Min.Y), outer.Max.Y);
        return new Rect(minX, minY, Maths.Max(minX, Maths.Min(outer.Max.X, inner.Max.X)), Maths.Max(minY, Maths.Min(outer.Max.Y, inner.Max.Y)));
    }
}
