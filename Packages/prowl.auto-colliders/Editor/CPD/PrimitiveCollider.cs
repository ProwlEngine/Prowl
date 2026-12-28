// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Editor.Colliders;

/// <summary>
/// A <see cref="FittedPrimitive"/> as the values of a collider component. The component goes on the object that draws the
/// mesh, whose transform then places, scales and skews both alike.
/// </summary>
public readonly record struct PrimitiveCollider
{
    /// <summary>Exactly one of the <see cref="ColliderShapes"/>.</summary>
    public ColliderShapes Shape { get; private init; }
    public Float3 Center { get; private init; }
    /// <summary>Euler angles in degrees.</summary>
    public Float3 Rotation { get; private init; }
    /// <summary>The full size of a box.</summary>
    public Float3 Size { get; private init; }
    public float Radius { get; private init; }
    /// <summary>The full height of a capsule or cylinder, a capsule's caps included.</summary>
    public float Height { get; private init; }

    /// <summary>The colliders for each primitive of <paramref name="result"/>, which was made with <paramref name="options"/>.</summary>
    public static PrimitiveCollider[] From(DecompositionResult result, DecompositionOptions options)
    {
        var fitter = new PrimitiveFitter(options.Transform, options.MinHalfExtent, options.Shapes);
        var colliders = new PrimitiveCollider[result.Primitives.Count];
        for (int i = 0; i < colliders.Length; i++)
        {
            fitter.SetPoints(result.Vertices, result.Primitives[i].Vertices);
            colliders[i] = From(result.Primitives[i], fitter);
        }
        return colliders;
    }

    private static PrimitiveCollider From(FittedPrimitive primitive, PrimitiveFitter fitter)
    {
        var rotation = Float3.Zero;
        if (primitive.Shape != ColliderShapes.Sphere)
        {
            Quaternion turn = primitive.Shape == ColliderShapes.Box ? LeastTurn(primitive.Axes) : TurnTo(primitive.Axes.C1);
            rotation = Tidy(Quaternion.ToEuler(turn));
        }

        // Fitted again along the axes the component really has, so that it holds its vertices whatever the angles lost.
        FittedPrimitive p = fitter.Refit(primitive, (Double3x3)Float3x3.FromQuaternion(Quaternion.FromEuler(rotation)));

        // Covers what is lost by going from double to float, here and in the physics engine.
        Double3 bounds = p.Bounds;
        double margin = 1e-5 * Math.Max(bounds.X, Math.Max(bounds.Y, bounds.Z)) + 2e-7 * Double3.Length(p.Center);
        return new PrimitiveCollider
        {
            Shape = p.Shape,
            Center = (Float3)p.Center,
            Rotation = rotation,
            Size = p.Shape == ColliderShapes.Box ? (Float3)((p.HalfExtents + new Double3(margin, margin, margin)) * 2) : Float3.Zero,
            Radius = p.Shape == ColliderShapes.Box ? 0f : (float)(p.Radius + margin),
            Height = p.Shape is ColliderShapes.Capsule or ColliderShapes.Cylinder ? (float)((bounds.Y + margin) * 2) : 0f,
        };
    }

    /// <summary>Adds the collider component to <paramref name="target"/>.</summary>
    public Collider AddTo(GameObject target)
    {
        Collider collider;
        switch (Shape)
        {
            case ColliderShapes.Box:
                BoxCollider box = target.AddComponent<BoxCollider>();
                box.Size = Size;
                collider = box;
                break;

            case ColliderShapes.Sphere:
                SphereCollider sphere = target.AddComponent<SphereCollider>();
                sphere.Radius = Radius;
                collider = sphere;
                break;

            case ColliderShapes.Capsule:
                CapsuleCollider capsule = target.AddComponent<CapsuleCollider>();
                capsule.Radius = Radius;
                capsule.Height = Height;
                collider = capsule;
                break;

            default:
                CylinderCollider cylinder = target.AddComponent<CylinderCollider>();
                cylinder.Radius = Radius;
                cylinder.Height = Height;
                collider = cylinder;
                break;
        }
        collider.Center = Center;
        collider.Rotation = Rotation;
        return collider;
    }

    // Any axis of a box can be its X, Y or Z, so of the 24 ways to turn it into place this is the one closest to none.
    private static Quaternion LeastTurn(Double3x3 axes)
    {
        Double3[] c = [axes.C0, axes.C1, axes.C2];
        Double3x3 best = axes;
        double bestTrace = double.NegativeInfinity;
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
            {
                if (i == j) continue;
                for (int signs = 0; signs < 4; signs++)
                {
                    Double3 x = (signs & 1) == 0 ? c[i] : -c[i], y = (signs & 2) == 0 ? c[j] : -c[j];
                    Double3 z = Double3.Cross(x, y);
                    double trace = x.X + y.Y + z.Z;
                    if (trace <= bestTrace + 1e-9) continue;
                    (best, bestTrace) = (new Double3x3(x, y, z), trace);
                }
            }
        return Quaternion.FromMatrix((Float3x3)best);
    }

    // Capsules and cylinders look the same upside down and however they are spun.
    private static Quaternion TurnTo(Double3 axis)
    {
        double largest = Math.Abs(axis.Y) > 1e-6 ? axis.Y : Math.Abs(axis.Z) > 1e-6 ? axis.Z : axis.X;
        return Quaternion.FromToRotation(Float3.UnitY, (Float3)(largest < 0 ? -axis : axis));
    }

    // Rounding leaves plain values such as 0 and 90 in the inspector. It moves nothing by more than a millionth of its size.
    private static Float3 Tidy(Float3 euler)
    {
        static float Round(float angle)
        {
            float rounded = MathF.Round(angle, 4);
            return rounded >= 360f ? 0f : rounded;
        }
        return new Float3(Round(euler.X), Round(euler.Y), Round(euler.Z));
    }
}
