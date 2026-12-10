// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Vector;

namespace Prowl.Clay.Intermediate;

/// <summary>
/// Mutable counterpart of <see cref="AnimationClip"/>.
/// </summary>
public sealed class IntermediateAnimation
{
    /// <summary>Clip name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The rate the source states, as written, or <c>null</c> if it states none. Snapped or inferred at bake.</summary>
    public float? FrameRate { get; set; }

    /// <summary>Curves the clip drives, one per node property.</summary>
    public List<IntermediateAnimationBinding> Bindings { get; } = [];
}

/// <summary>
/// Mutable counterpart of <see cref="AnimationBinding"/>. Values stay in the source's flat layout
/// through the pipeline so the coordinate-conversion step can negate and swap components in place;
/// they become a <see cref="AnimationCurve"/> at bake.
/// </summary>
public sealed class IntermediateAnimationBinding
{
    /// <summary>
    /// The node whose property this curve drives. <c>null</c>, or a node that is no longer in the
    /// scene, leaves the binding without a target at bake, which is logged as a warning.
    /// </summary>
    public IntermediateNode? TargetNode { get; set; }

    /// <summary>Which property of <see cref="TargetNode"/> is animated.</summary>
    public AnimatedProperty Property { get; set; }

    /// <summary>
    /// Which blend shape is animated when <see cref="Property"/> is
    /// <see cref="AnimatedProperty.BlendShapeWeight"/>; zero otherwise.
    /// </summary>
    public int SubIndex { get; set; }

    /// <summary>How values are interpolated between keys.</summary>
    public CurveInterpolation Interpolation { get; set; } = CurveInterpolation.Linear;

    /// <summary>Components per value: 1 for a blend-shape weight, 3 for position and scale, 4 for a rotation.</summary>
    public int Dimension { get; set; }

    /// <summary>Key times in seconds, in increasing order.</summary>
    public List<float> Times { get; } = [];

    /// <summary>
    /// For step and linear, <c>Dimension</c> floats per key. For cubic spline, <c>3 * Dimension</c>
    /// laid out as in-tangent, value, out-tangent per key, which is glTF's sampler layout.
    /// </summary>
    public List<float> Values { get; } = [];

    /// <summary>Floats per key, which the cubic layout triples.</summary>
    public int ValuesPerKey => Interpolation == CurveInterpolation.CubicSpline ? Dimension * 3 : Dimension;
}
