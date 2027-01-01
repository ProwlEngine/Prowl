// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.PaperUI.LayoutEngine;
using Prowl.Vector;

namespace Prowl.PaperUI.Events;

/// <summary>
/// Represents a mouse wheel or trackpad scroll event on an element. Use <see cref="PixelDelta"/> to scroll
/// content, and <see cref="Delta"/> for anything that isn't a scroll distance, such as zooming.
/// </summary>
public class ScrollEvent : ElementEvent
{
    /// <summary>
    /// Gets the vertical scroll amount, in wheel detents (notches): one click of a standard mouse wheel is 1.
    /// High-resolution wheels and trackpads can report fractional values. Positive values scroll up (toward
    /// the start of the content); negative values scroll down.
    /// </summary>
    public float Delta { get; }

    /// <summary>
    /// Gets the horizontal scroll amount from a tilting wheel or a trackpad, in wheel detents, like
    /// <see cref="Delta"/>. Positive values scroll left (toward the start of the content); negative values
    /// scroll right. Zero for a plain vertical wheel.
    /// </summary>
    public float DeltaX { get; }

    /// <summary>
    /// Gets the horizontal and vertical scroll delta, in logical pixels, scaled by the user's wheel settings
    /// (see <see cref="SystemInformation.WheelDeltaPixelMultiplier"/>). Positive values scroll toward the start
    /// (up or left), so subtract this from a scroll offset. Use <see cref="Delta"/> instead for zooming.
    /// </summary>
    public Float2 PixelDelta => new Float2(DeltaX, Delta) * SystemInformation.WheelDeltaPixelMultiplier;

    /// <summary>
    /// Initializes a new ScrollEvent with the specified source element, element rectangle, pointer position, and
    /// scroll delta (positive for upward/forward scrolling, negative for downward/backward).
    /// </summary>
    public ScrollEvent(ElementHandle source, Rect elementRect, Float2 pointerPos, float delta, float deltaX = 0f)
        : base(source, elementRect, pointerPos)
    {
        Delta = delta;
        DeltaX = deltaX;
    }
}
