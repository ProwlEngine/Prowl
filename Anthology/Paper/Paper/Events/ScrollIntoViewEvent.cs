// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.PaperUI.LayoutEngine;
using Prowl.Vector;

namespace Prowl.PaperUI.Events;

/// <summary> Asks a container to scroll so a descendant, usually one navigation just focused, is visible. </summary>
public class ScrollIntoViewEvent : ElementEvent
{
    /// <summary> The element that should be brought into view. </summary>
    public ElementHandle Target { get; }

    /// <summary> The target's layout rectangle, in the same space as <see cref="ElementEvent.ElementRect"/>. </summary>
    public Rect TargetRect { get; }

    /// <summary> How far the content has to scroll, positive toward the end, for the target to fit inside this container. Zero on an axis where it already fits. </summary>
    public Float2 Delta
    {
        get
        {
            Rect view = ElementRect;
            return new Float2(Axis(TargetRect.Min.X, TargetRect.Max.X, view.Min.X, view.Max.X),
                              Axis(TargetRect.Min.Y, TargetRect.Max.Y, view.Min.Y, view.Max.Y));
        }
    }

    public ScrollIntoViewEvent(ElementHandle container, Rect containerRect, ElementHandle target, Rect targetRect, Float2 pointerPos)
        : base(container, containerRect, pointerPos)
    {
        Target = target;
        TargetRect = targetRect;
    }

    private static float Axis(float min, float max, float viewMin, float viewMax)
    {
        if (min < viewMin || max - min > viewMax - viewMin) return min - viewMin;
        if (max > viewMax) return max - viewMax;
        return 0f;
    }
}
