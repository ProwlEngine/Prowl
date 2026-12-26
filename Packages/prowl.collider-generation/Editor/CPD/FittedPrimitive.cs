// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Vector;

namespace Prowl.Editor.Colliders;

/// <summary>The shapes a mesh can be broken down into.</summary>
[Flags]
public enum ColliderShapes
{
    None = 0,
    Box = 1,
    Sphere = 2,
    Capsule = 4,
    Cylinder = 8,
    All = Box | Sphere | Capsule | Cylinder,
}

/// <summary>A shape fitted around some of a mesh's vertices, in the mesh's own space.</summary>
public sealed class FittedPrimitive
{
    /// <summary>Exactly one of the <see cref="ColliderShapes"/>.</summary>
    public ColliderShapes Shape { get; init; }

    public Double3 Center { get; init; }

    /// <summary>The shape's axes, one per column and right-handed. Capsules and cylinders run along the second.</summary>
    public Double3x3 Axes { get; init; }

    /// <summary>Half the size of a box on each of its <see cref="Axes"/>.</summary>
    public Double3 HalfExtents { get; init; }

    /// <summary>The radius of a sphere, capsule or cylinder.</summary>
    public double Radius { get; init; }

    /// <summary>Half the height of a cylinder, or half the segment between the centres of a capsule's caps.</summary>
    public double HalfLength { get; init; }

    /// <summary>The vertices the shape was fitted around, as indices into <see cref="DecompositionResult.Vertices"/>.</summary>
    public int[] Vertices { get; internal set; } = [];

    /// <summary>The lowest index of the triangles the shape was fitted around. Keeps the output order stable.</summary>
    internal int _firstTriangle;

    public double Volume => Shape switch
    {
        ColliderShapes.Box => 8 * HalfExtents.X * HalfExtents.Y * HalfExtents.Z,
        ColliderShapes.Sphere => 4.0 / 3 * Math.PI * Radius * Radius * Radius,
        ColliderShapes.Capsule => Math.PI * Radius * Radius * (2 * HalfLength + 4.0 / 3 * Radius),
        _ => Math.PI * Radius * Radius * 2 * HalfLength,
    };

    /// <summary>How far <paramref name="point"/> is outside the shape. Zero or less when it is inside.</summary>
    public double Outside(Double3 point)
    {
        Double3 offset = point - Center;
        double x = Double3.Dot(offset, Axes.C0), y = Double3.Dot(offset, Axes.C1), z = Double3.Dot(offset, Axes.C2);
        switch (Shape)
        {
            case ColliderShapes.Box:
                return Math.Max(Math.Abs(x) - HalfExtents.X, Math.Max(Math.Abs(y) - HalfExtents.Y, Math.Abs(z) - HalfExtents.Z));
            case ColliderShapes.Sphere:
                return Double3.Length(offset) - Radius;
            case ColliderShapes.Capsule:
                double along = y - Math.Clamp(y, -HalfLength, HalfLength);
                return Math.Sqrt(x * x + along * along + z * z) - Radius;
            default:
                return Math.Max(Math.Abs(y) - HalfLength, Math.Sqrt(x * x + z * z) - Radius);
        }
    }

    /// <summary>The point of the shape nearest to <paramref name="local"/>, both along <see cref="Axes"/> from <see cref="Center"/>.</summary>
    internal Double3 ClosestLocal(Double3 local)
    {
        switch (Shape)
        {
            case ColliderShapes.Box:
                return new Double3(
                    Math.Clamp(local.X, -HalfExtents.X, HalfExtents.X),
                    Math.Clamp(local.Y, -HalfExtents.Y, HalfExtents.Y),
                    Math.Clamp(local.Z, -HalfExtents.Z, HalfExtents.Z));

            case ColliderShapes.Cylinder:
                double across = Math.Sqrt(local.X * local.X + local.Z * local.Z);
                double shrink = across > Radius ? Radius / across : 1;
                return new Double3(local.X * shrink, Math.Clamp(local.Y, -HalfLength, HalfLength), local.Z * shrink);

            default:
                var spine = new Double3(0, Shape == ColliderShapes.Capsule ? Math.Clamp(local.Y, -HalfLength, HalfLength) : 0, 0);
                Double3 offset = local - spine;
                double length = Double3.Length(offset);
                return length > Radius ? spine + offset * (Radius / length) : local;
        }
    }

    /// <summary>The half size of the box around the shape, along <see cref="Axes"/>.</summary>
    internal Double3 Bounds => Shape switch
    {
        ColliderShapes.Box => HalfExtents,
        ColliderShapes.Sphere => new Double3(Radius, Radius, Radius),
        ColliderShapes.Capsule => new Double3(Radius, HalfLength + Radius, Radius),
        _ => new Double3(Radius, HalfLength, Radius),
    };
}
