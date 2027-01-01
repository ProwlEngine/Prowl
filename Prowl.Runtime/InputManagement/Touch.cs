// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;

using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>What a finger did this frame.</summary>
public enum TouchPhase
{
    /// <summary>It landed on the screen.</summary>
    Began,
    /// <summary>It moved since the last frame.</summary>
    Moved,
    /// <summary>It is on the screen and has not moved.</summary>
    Stationary,
    /// <summary>It lifted. The touch is gone on the next frame.</summary>
    Ended,
}

/// <summary>A finger on the screen, as of this frame. Positions are in the same space as <see cref="Input.MousePosition"/>.</summary>
public readonly record struct Touch
{
    /// <summary>Identifies the finger from <see cref="TouchPhase.Began"/> to <see cref="TouchPhase.Ended"/>.</summary>
    public long Id { get; init; }
    public TouchPhase Phase { get; init; }
    public Float2 Position { get; init; }
    public Float2 PreviousPosition { get; init; }
    /// <summary>Where the finger landed.</summary>
    public Float2 StartPosition { get; init; }
    public Float2 Delta => Position - PreviousPosition;
}

/// <summary>
/// Turns finger events into touches sampled once per frame. A finger that lands and lifts between two samples still
/// begins on one frame and ends on the next.
/// </summary>
internal sealed class TouchStates
{
    private sealed class Finger
    {
        public Touch Touch;
        public Float2 Latest;
        public bool Sampled, Lifted;
    }

    private readonly List<Finger> _fingers = [];

    /// <summary>The number of touches as of the last <see cref="Update"/>.</summary>
    public int Count { get; private set; }

    public Touch this[int index] => index >= 0 && index < Count ? _fingers[index].Touch : default;

    public void Down(long id, Float2 position)
    {
        if (Find(id) != null) return;
        _fingers.Add(new Finger { Latest = position, Touch = new Touch { Id = id, StartPosition = position } });
    }

    public void Move(long id, Float2 position)
    {
        if (Find(id) is { } finger) finger.Latest = position;
    }

    public void Up(long id, Float2 position)
    {
        if (Find(id) is not { } finger) return;
        finger.Latest = position;
        finger.Lifted = true;
    }

    /// <summary>Moves every touch on to the next frame.</summary>
    public void Update()
    {
        _fingers.RemoveAll(static f => f.Sampled && f.Touch.Phase == TouchPhase.Ended);

        foreach (Finger finger in _fingers)
        {
            Float2 previous = finger.Sampled ? finger.Touch.Position : finger.Touch.StartPosition;
            TouchPhase phase = !finger.Sampled ? TouchPhase.Began
                : finger.Lifted ? TouchPhase.Ended
                : finger.Latest.Equals(previous) ? TouchPhase.Stationary
                : TouchPhase.Moved;
            finger.Touch = finger.Touch with { Phase = phase, PreviousPosition = previous, Position = finger.Latest };
            finger.Sampled = true;
        }
        Count = _fingers.Count;
    }

    private Finger? Find(long id)
    {
        foreach (Finger finger in _fingers)
            if (finger.Touch.Id == id && !finger.Lifted) return finger;
        return null;
    }
}
