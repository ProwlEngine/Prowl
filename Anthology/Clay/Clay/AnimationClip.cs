// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Clay;

/// <summary>Property animated by an <see cref="AnimationBinding"/>.</summary>
public enum AnimatedProperty
{
    /// <summary><see cref="ModelNode.LocalPosition"/>.</summary>
    Position,
    /// <summary><see cref="ModelNode.LocalRotation"/>.</summary>
    Rotation,
    /// <summary><see cref="ModelNode.LocalScale"/>.</summary>
    Scale,
    /// <summary>Per-blend-shape weight (<see cref="AnimationBinding.SubIndex"/> selects the shape).</summary>
    BlendShapeWeight,
    /// <summary>Node visibility / enabled state, when the source carries it.</summary>
    Visibility,
}

/// <summary>
/// A named animation clip: a time range and a list of curve bindings.
/// </summary>
public sealed class AnimationClip
{
    /// <summary>Clip name.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// Time of the earliest key across all bindings. Usually zero, but a clip authored on a shared
    /// timeline can start later, and playing it from zero would sit on its first pose for the gap.
    /// </summary>
    public float StartTime { get; init; }

    /// <summary>Time of the latest key across all bindings.</summary>
    public float EndTime { get; init; }

    /// <summary>Length of the clip, <see cref="EndTime"/> minus <see cref="StartTime"/>.</summary>
    public float Duration => EndTime - StartTime;

    /// <summary>
    /// Frames per second the clip was authored at, or <c>null</c> when the source doesn't say and it
    /// can't be worked out. FBX and BVH files store one rate for the whole file, which every clip
    /// reports, rounded to the standard rate it is within rounding of (a BVH frame time of 0.033333
    /// reads as 30). glTF stores no rate, nor do some FBX files, so it is inferred per clip from the
    /// spacing of its keys: the first standard rate (30, 24, 25, 60, ...) whose frames every key
    /// lies on.
    /// </summary>
    public float? FrameRate { get; init; }

    /// <summary>Curves driving node transforms or blend-shape weights.</summary>
    public required AnimationBinding[] Bindings { get; init; }
}
