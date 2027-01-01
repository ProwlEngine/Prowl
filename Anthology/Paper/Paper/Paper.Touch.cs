// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.PaperUI.Events;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Vector;

namespace Prowl.PaperUI;

/// <summary> A finger on the canvas. </summary>
public readonly struct PaperTouch
{
    /// <summary> The id the host gave the finger in <see cref="Paper.TouchDown"/>. </summary>
    public long Id { get; init; }
    public Float2 Position { get; init; }
    /// <summary> Movement since the last frame. </summary>
    public Float2 Delta { get; init; }
    /// <summary> Where the finger landed. </summary>
    public Float2 StartPosition { get; init; }
    /// <summary> Seconds since the finger landed. </summary>
    public float Duration { get; init; }
    /// <summary> The element the finger is pressing, 0 for none. </summary>
    public int ElementId { get; init; }
    /// <summary> Whether this finger also drives the pointer and its left button. </summary>
    public bool IsPointer { get; init; }
}

public partial class Paper
{
    // Fingers are less exact than a mouse, so two taps this far apart still pair up.
    private const float DoubleTapDistance = 24f;
    // Closer than this, tiny movements would turn into large scales.
    private const float MinPinchDistance = 8f;

    private sealed class Touch
    {
        public long Id;
        public bool IsPointer;
        public Float2 Start, Position, Previous;
        public float Duration;
        public bool Down = true, WasDown;
        public bool LiftPending; // Lifted before a frame saw it land
        public bool Canceled;

        // What the finger is pressing. Traded with the pointer's own while the finger's events are raised, and left
        // unused by the finger that is the pointer.
        public int HoveredId, ActiveId;
        public Float2 DragStart, PointerWrap;
        public bool Dragging, LongPressed;
        public Velocity Velocity;

        public bool Lifted => !Down || LiftPending;
    }

    // Pointer velocity averaged over the last moments of a press, recent movement counting most.
    private struct Velocity
    {
        private const float Window = 0.04f;
        private Float2 _sum;
        private float _weight;

        public void Add(Float2 delta, float dt)
        {
            if (dt <= 0f) return;
            float blend = 1f - MathF.Exp(-dt / Window);
            _sum += (delta / dt - _sum) * blend;
            _weight += (1f - _weight) * blend;
        }

        public readonly Float2 Value => _weight > 0f ? _sum / _weight : Float2.Zero;
    }

    private struct Gesture
    {
        public int ElementId;
        public Touch A, B;
        public Float2 Center;
        public float Distance, Angle, TotalScale, TotalRotation;

        public readonly bool IsActive => A != null;
    }

    private readonly List<Touch> _touches = [];
    private Touch? _currentTouch; // The finger whose events are being raised
    private Gesture _gesture;
    private PaperPointerKind _kindBeforeTouch;
    private Velocity _velocity;
    private bool _longPressed;

    /// <summary> How many fingers are on the canvas, including any that lifted this frame. </summary>
    public int TouchCount => _touches.Count;

    /// <summary> Gets a finger on the canvas. </summary>
    /// <param name="index"> From 0 to <see cref="TouchCount"/> - 1, in the order they landed. </param>
    public PaperTouch GetTouch(int index)
    {
        Touch touch = _touches[index];
        return new PaperTouch
        {
            Id = touch.Id,
            Position = touch.Position,
            Delta = touch.Position - touch.Previous,
            StartPosition = touch.Start,
            Duration = touch.Duration,
            ElementId = touch.IsPointer ? _activeElementId : touch.ActiveId,
            IsPointer = touch.IsPointer,
        };
    }

    /// <summary> The finger whose event is being handled, or null outside of an event and for the mouse. </summary>
    public long? CurrentTouchId => _currentTouch?.Id;

    /// <summary> How far, in canvas units per axis, a finger has to move before its press becomes a drag. </summary>
    public float TouchDragThreshold { get; set; } = 10f;

    /// <summary> How many seconds a press has to be held still to become a long press. </summary>
    public float LongPressTime { get; set; } = 0.5f;

    /// <summary>
    /// Puts a finger on the canvas. Each finger presses, clicks and drags on its own, and two on the same element make a
    /// gesture. The first one down also drives the pointer and its left button, so a host must not report the same finger
    /// as a mouse too.
    /// </summary>
    /// <param name="id"> Identifies the finger until it lifts. </param>
    /// <param name="position"> Where it landed, in canvas units. </param>
    public void TouchDown(long id, Float2 position)
    {
        if (FindTouch(id) != null) return;

        int left = (int)PaperMouseBtn.Left;
        bool pointerIsFree = !_pointerCurState[left] && !_pointerPrevState[left];
        foreach (Touch other in _touches)
            pointerIsFree &= !other.IsPointer;

        var touch = new Touch { Id = id, Start = position, Position = position, Previous = position, IsPointer = pointerIsFree };
        _touches.Add(touch);
        if (!touch.IsPointer) return;

        _kindBeforeTouch = PointerKind;
        PointerKind = PaperPointerKind.Touch;
        SetPointerPosition(position.X, position.Y);
        PreviousPointerPos = position;
        SetPointerState(PaperMouseBtn.Left, position.X, position.Y, true, false);
    }

    /// <summary> Moves a finger that is on the canvas. Does nothing for one that is not. </summary>
    public void TouchMove(long id, Float2 position)
    {
        if (FindTouch(id) is not { } touch) return;
        touch.Position = position;
        if (touch.IsPointer) SetPointerPosition(position.X, position.Y);
    }

    /// <summary> Lifts a finger off the canvas. Does nothing for one that is not on it. </summary>
    public void TouchUp(long id, Float2 position)
    {
        if (FindTouch(id) is not { } touch) return;
        TouchMove(id, position);
        if (touch.WasDown) touch.Down = false;
        else touch.LiftPending = true;
        if (touch.IsPointer) SetPointerState(PaperMouseBtn.Left, position.X, position.Y, false, false);
    }

    /// <summary> Takes a finger away without it clicking what it pressed, for when the system takes over the touch. </summary>
    public void TouchCancel(long id)
    {
        if (FindTouch(id) is not { } touch) return;
        touch.Canceled = true;
        if (touch.IsPointer) _pointerDoubleClickConsumed[(int)PaperMouseBtn.Left] = true;
        TouchUp(id, touch.Position);
    }

    /// <summary> Cancels every finger on the canvas. </summary>
    public void CancelTouches()
    {
        for (int i = _touches.Count - 1; i >= 0; i--)
            TouchCancel(_touches[i].Id);
    }

    private Touch? FindTouch(long id)
    {
        foreach (Touch touch in _touches)
            if (touch.Id == id && !touch.Lifted) return touch;
        return null;
    }

    private Touch? PointerTouch
    {
        get
        {
            foreach (Touch touch in _touches)
                if (touch.IsPointer) return touch;
            return null;
        }
    }

    private bool IsPressed(int id)
    {
        if (_activeElementId == id) return true;
        foreach (Touch touch in _touches)
            if (touch.ActiveId != 0 && touch.ActiveId == id) return true;
        return false;
    }

    private bool IsPressDragging(int id)
    {
        if (_activeIsDragging && _activeElementId == id) return true;
        foreach (Touch touch in _touches)
            if (touch.Dragging && touch.ActiveId == id) return true;
        return false;
    }

    private bool AnyTouchPresses
    {
        get
        {
            foreach (Touch touch in _touches)
                if (touch.ActiveId != 0) return true;
            return false;
        }
    }

    private void AdvanceTouches()
    {
        for (int i = _touches.Count - 1; i >= 0; i--)
        {
            Touch touch = _touches[i];
            if (!touch.Down)
            {
                _touches.RemoveAt(i);
                if (touch.IsPointer) ReleasePointer();
                continue;
            }

            touch.WasDown = true;
            touch.Previous = touch.Position;
            if (touch.LiftPending) touch.Down = false;
        }
    }

    // A lifted finger leaves nothing hovering where it was.
    private void ReleasePointer()
    {
        PointerKind = _kindBeforeTouch;
        SetPointerAbsent();
    }

    private void ClearTouches()
    {
        if (PointerTouch != null) ReleasePointer();
        foreach (Touch touch in _touches)
        {
            touch.ActiveId = touch.HoveredId = 0;
            touch.Dragging = touch.Down = touch.WasDown = false;
        }
        _touches.Clear();
        _gesture = default;
    }

    /// <summary> Raises press, drag and click events for every finger besides the pointer, then the gesture two of them make. </summary>
    private void HandleTouches()
    {
        for (int i = 0; i < _touches.Count; i++)
        {
            Touch touch = _touches[i];
            if (touch.IsPointer) continue;

            TradeWithPointer(touch);
            try
            {
                ElementHandle hovered = FindTopmostInteractableElement(ref _rootElementHandle, PointerPos);
                _theHoveredElementId = hovered.IsValid ? hovered.Data.ID : 0;
                HandlePress(touch);
            }
            finally
            {
                TradeWithPointer(touch);
            }
        }

        HandleGesture();
    }

    // Swaps a finger's state with the pointer's, so the pointer code handles the finger. Called again to swap back.
    private void TradeWithPointer(Touch touch)
    {
        int left = (int)PaperMouseBtn.Left;
        (_pointerPos, touch.Position) = (touch.Position, _pointerPos);
        (PreviousPointerPos, touch.Previous) = (touch.Previous, PreviousPointerPos);
        (_pointerWrap, touch.PointerWrap) = (touch.PointerWrap, _pointerWrap);
        (_pointerCurState[left], touch.Down) = (touch.Down, _pointerCurState[left]);
        (_pointerPrevState[left], touch.WasDown) = (touch.WasDown, _pointerPrevState[left]);
        (_pointerPressedTime[left], touch.Duration) = (touch.Duration, _pointerPressedTime[left]);
        (_theHoveredElementId, touch.HoveredId) = (touch.HoveredId, _theHoveredElementId);
        (_activeElementId, touch.ActiveId) = (touch.ActiveId, _activeElementId);
        (_dragStartPos, touch.DragStart) = (touch.DragStart, _dragStartPos);
        (_activeIsDragging, touch.Dragging) = (touch.Dragging, _activeIsDragging);
        (_longPressed, touch.LongPressed) = (touch.LongPressed, _longPressed);
        (_velocity, touch.Velocity) = (touch.Velocity, _velocity);
    }

    /// <summary> Starts, moves or ends the gesture. </summary>
    private void HandleGesture()
    {
        if (!_gesture.IsActive)
        {
            TryStartGesture();
            return;
        }

        ElementHandle element = FindElementByID(_gesture.ElementId);
        if (!element.IsValid || !_gesture.A.Down || !_gesture.B.Down)
        {
            Gesture ended = _gesture;
            _gesture = default;
            if (element.IsValid)
                element.Data.OnGesture?.Invoke(new GestureEvent(element, element.Data.LayoutRect, ended.Center, GesturePhase.End)
                {
                    TotalScale = ended.TotalScale,
                    TotalRotation = ended.TotalRotation,
                });
            return;
        }

        (Float2 center, float distance, float angle) = Measure(_gesture.A, _gesture.B);
        Float2 pan = center - _gesture.Center;
        float scale = distance / _gesture.Distance;
        float rotation = MathF.IEEERemainder(angle - _gesture.Angle, MathF.PI * 2f);
        if (pan.X == 0f && pan.Y == 0f && scale == 1f && rotation == 0f) return;

        _gesture.Center = center;
        _gesture.Distance = distance;
        _gesture.Angle = angle;
        _gesture.TotalScale *= scale;
        _gesture.TotalRotation += rotation;
        element.Data.OnGesture?.Invoke(new GestureEvent(element, element.Data.LayoutRect, center, GesturePhase.Change)
        {
            ScreenPan = pan,
            Scale = scale,
            TotalScale = _gesture.TotalScale,
            Rotation = rotation,
            TotalRotation = _gesture.TotalRotation,
        });
    }

    private void TryStartGesture()
    {
        for (int b = 1; b < _touches.Count; b++)
        {
            ElementHandle element = GestureTarget(_touches[b]);
            if (!element.IsValid) continue;

            for (int a = 0; a < b; a++)
            {
                if (GestureTarget(_touches[a]) != element) continue;
                StartGesture(element, _touches[a], _touches[b]);
                return;
            }
        }
    }

    private void StartGesture(ElementHandle element, Touch a, Touch b)
    {
        // The fingers belong to the gesture now, so whatever they pressed lets go without a click.
        CancelPress(a);
        CancelPress(b);

        (Float2 center, float distance, float angle) = Measure(a, b);
        _gesture = new Gesture { ElementId = element.Data.ID, A = a, B = b, Center = center, Distance = distance, Angle = angle, TotalScale = 1f };
        element.Data.OnGesture?.Invoke(new GestureEvent(element, element.Data.LayoutRect, center, GesturePhase.Start));
    }

    /// <summary> The nearest element with a gesture handler at or above what a finger presses. </summary>
    private ElementHandle GestureTarget(Touch touch)
    {
        if (!touch.Down) return default;

        ElementHandle current = ElementOrNone(touch.IsPointer ? _activeElementId : touch.ActiveId);
        while (current.IsValid)
        {
            ref ElementData data = ref current.Data;
            if (data.OnGesture != null) return current;
            if (data.StopPropagation || data.StopDragPropagation) return default;
            current = current.GetParentHandle();
        }
        return default;
    }

    private static (Float2 center, float distance, float angle) Measure(Touch a, Touch b)
    {
        Float2 between = b.Position - a.Position;
        return ((a.Position + b.Position) * 0.5f, MathF.Max(Float2.Length(between), MinPinchDistance), MathF.Atan2(between.Y, between.X));
    }

    private void CancelPress(Touch touch)
    {
        Touch? handling = _currentTouch;
        _currentTouch = touch;
        if (!touch.IsPointer) TradeWithPointer(touch);
        else _pointerDoubleClickConsumed[(int)PaperMouseBtn.Left] = true; // Lifting it later is not half of a double click

        ElementHandle element = ElementOrNone(_activeElementId);
        if (element.IsValid)
        {
            if (_activeIsDragging) RaiseDragEnd(element);
            RaiseClick(element, PaperMouseBtn.Left, ClickPhase.Release);
        }
        _activeElementId = 0;
        _activeIsDragging = false;

        if (!touch.IsPointer) TradeWithPointer(touch);
        _currentTouch = handling;
    }
}
