// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.PaperUI.LayoutEngine;
using Prowl.Vector;
using Prowl.Vector.Geometry;

namespace Prowl.PaperUI.Events;

/// <summary> Defines the phases of a two finger gesture. </summary>
public enum GesturePhase
{
    Start,
    Change,
    End
}

/// <summary>
/// Two fingers moving on one element: how far they panned, pinched and turned. <see cref="ElementEvent.PointerPosition"/>
/// is the point half way between them.
/// </summary>
public class GestureEvent : ElementEvent
{
    /// <summary> Gets the phase of the gesture this event represents. </summary>
    public GesturePhase Phase { get; }

    /// <summary> How far the middle of the fingers moved since the last event, in the element's layout space. </summary>
    public Float2 Pan => ToLocalVector(ScreenPan);
    /// <summary> How far the middle of the fingers moved since the last event, in screen pixels. </summary>
    public Float2 ScreenPan { get; init; }

    /// <summary> How much the fingers spread since the last event, as a factor. Above 1 is spreading, below 1 is pinching. </summary>
    public float Scale { get; init; } = 1f;
    /// <summary> How much the fingers spread since the gesture started, as a factor. </summary>
    public float TotalScale { get; init; } = 1f;

    /// <summary> How far the fingers turned since the last event, in radians, positive clockwise. </summary>
    public float Rotation { get; init; }
    /// <summary> How far the fingers turned since the gesture started, in radians, positive clockwise. </summary>
    public float TotalRotation { get; init; }

    public GestureEvent(ElementHandle source, Rect elementRect, Float2 center, GesturePhase phase)
        : base(source, elementRect, center)
    {
        Phase = phase;
    }
}
