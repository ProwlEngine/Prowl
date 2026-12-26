// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Vector;

namespace Prowl.Editor.Colliders;

/// <summary>A symmetric 3x3 matrix, and the directions a set of faces points in when it sums their normals.</summary>
internal readonly record struct SymmetricMatrix(double XX, double YY, double ZZ, double XY, double XZ, double YZ)
{
    /// <summary>The outer product of <paramref name="v"/> with itself, times <paramref name="weight"/>.</summary>
    public static SymmetricMatrix Outer(Double3 v, double weight) => new(
        v.X * v.X * weight, v.Y * v.Y * weight, v.Z * v.Z * weight,
        v.X * v.Y * weight, v.X * v.Z * weight, v.Y * v.Z * weight);

    public static SymmetricMatrix operator +(SymmetricMatrix a, SymmetricMatrix b) => new(
        a.XX + b.XX, a.YY + b.YY, a.ZZ + b.ZZ, a.XY + b.XY, a.XZ + b.XZ, a.YZ + b.YZ);

    /// <summary>The eigenvectors as right-handed columns, by descending eigenvalue, found by Jacobi rotations.</summary>
    public Double3x3 Eigenvectors(out Double3 values)
    {
        double xx = XX, yy = YY, zz = ZZ, xy = XY, xz = XZ, yz = YZ;
        Double3 a = Double3.UnitX, b = Double3.UnitY, c = Double3.UnitZ;
        double scale = Math.Abs(xx) + Math.Abs(yy) + Math.Abs(zz);

        const int MaxSweeps = 32;
        for (int sweep = 0; sweep < MaxSweeps && Math.Abs(xy) + Math.Abs(xz) + Math.Abs(yz) > 1e-15 * scale; sweep++)
        {
            Rotate(ref xx, ref yy, ref xy, ref xz, ref yz, ref a, ref b);
            Rotate(ref xx, ref zz, ref xz, ref xy, ref yz, ref a, ref c);
            Rotate(ref yy, ref zz, ref yz, ref xy, ref xz, ref b, ref c);
        }

        if (yy > xx) { (xx, yy) = (yy, xx); (a, b) = (b, a); }
        if (zz > xx) { (xx, zz) = (zz, xx); (a, c) = (c, a); }
        if (zz > yy) { (yy, zz) = (zz, yy); (b, c) = (c, b); }

        values = new Double3(xx, yy, zz);
        a = Double3.Normalize(a);
        b = Double3.Normalize(b - a * Double3.Dot(a, b));
        return new Double3x3(a, b, Double3.Cross(a, b));
    }

    // Zeroes the element between axes p and q. The other two elements off the diagonal are those p and q share with the third axis.
    private static void Rotate(ref double pp, ref double qq, ref double pq, ref double pr, ref double qr, ref Double3 p, ref Double3 q)
    {
        if (Math.Abs(pq) < 1e-300) return;
        double theta = (qq - pp) / (2 * pq);
        double t = (theta >= 0 ? 1 : -1) / (Math.Abs(theta) + Math.Sqrt(theta * theta + 1));
        double cos = 1 / Math.Sqrt(t * t + 1), sin = t * cos;

        pp -= t * pq;
        qq += t * pq;
        pq = 0;
        (pr, qr) = (cos * pr - sin * qr, sin * pr + cos * qr);
        (p, q) = (p * cos - q * sin, p * sin + q * cos);
    }
}

/// <summary>Fits the smallest primitive around a set of points. Not safe to share between threads.</summary>
internal sealed class PrimitiveFitter
{
    // Costs a little more to collide with than the others.
    private const double CylinderWeight = 1.05;

    private readonly Double3x3 _transform;
    private readonly double _minHalfExtent;
    private readonly ColliderShapes _shapes;
    private Double3[] _points = [];
    private int _count;

    /// <summary><paramref name="transform"/> takes the points to metres, which <paramref name="minHalfExtent"/> is in.</summary>
    public PrimitiveFitter(Double3x3 transform, double minHalfExtent, ColliderShapes shapes)
    {
        _transform = transform;
        _minHalfExtent = minHalfExtent;
        _shapes = (shapes & ColliderShapes.All) == ColliderShapes.None ? ColliderShapes.Box : shapes;
    }

    public static double WeightedVolume(FittedPrimitive primitive)
        => primitive.Shape == ColliderShapes.Cylinder ? primitive.Volume * CylinderWeight : primitive.Volume;

    public void SetPoints(ReadOnlySpan<Double3> vertices, ReadOnlySpan<int> indices)
    {
        if (_points.Length < indices.Length) _points = new Double3[Math.Max(indices.Length, _points.Length * 2)];
        for (int i = 0; i < indices.Length; i++) _points[i] = vertices[indices[i]];
        _count = indices.Length;
    }

    /// <summary>The smallest allowed shape along any of <paramref name="frames"/>. Ties go to the earlier frame and simpler shape.</summary>
    public FittedPrimitive Best(ReadOnlySpan<Double3x3> frames)
    {
        FittedPrimitive? best = null;
        double bestVolume = double.PositiveInfinity;
        void Try(FittedPrimitive candidate)
        {
            // The margin stops rounding from deciding between shapes that are really the same size.
            double volume = WeightedVolume(candidate);
            if (best != null && volume >= bestVolume * (1 - 1e-9)) return;
            (best, bestVolume) = (candidate, volume);
        }

        foreach (Double3x3 frame in frames)
        {
            FittedPrimitive box = Box(frame);
            if ((_shapes & ColliderShapes.Box) != 0) Try(box);
            if ((_shapes & ColliderShapes.Sphere) != 0) Try(Sphere(frame, box.Center));
            if ((_shapes & (ColliderShapes.Capsule | ColliderShapes.Cylinder)) == 0) continue;
            for (int axis = 0; axis < 3; axis++)
            {
                Double3x3 turned = AxisFirst(frame, axis);
                double radius = RadiusAround(turned, box.Center);
                if ((_shapes & ColliderShapes.Capsule) != 0) Try(Capsule(turned, box.Center, radius));
                if ((_shapes & ColliderShapes.Cylinder) != 0) Try(Cylinder(turned, box.Center, radius));
            }
        }
        return best!;
    }

    /// <summary>The same kind of shape as <paramref name="like"/>, around the current points along different axes.</summary>
    public FittedPrimitive Refit(FittedPrimitive like, Double3x3 axes) => like.Shape switch
    {
        ColliderShapes.Box => Box(axes),
        ColliderShapes.Sphere => Sphere(axes, like.Center),
        ColliderShapes.Capsule => Capsule(axes, like.Center, RadiusAround(axes, like.Center)),
        _ => Cylinder(axes, like.Center, RadiusAround(axes, like.Center)),
    };

    private ReadOnlySpan<Double3> Points => _points.AsSpan(0, _count);

    // The frame turned so that one of its axes comes second, where capsules and cylinders have theirs.
    private static Double3x3 AxisFirst(Double3x3 f, int axis) => axis switch
    {
        0 => new Double3x3(f.C1, f.C0, -f.C2),
        1 => f,
        _ => new Double3x3(f.C0, f.C2, -f.C1),
    };

    // These match the smallest sizes the colliders allow, so that a collider is never larger than what was checked here.
    private double MinHalfAlong(Double3 axis) => _minHalfExtent / Math.Max(1e-12, Double3.Length(_transform * axis));

    private double MinRadius(Double3 a, Double3 b) => 2 * Math.Min(MinHalfAlong(a), MinHalfAlong(b));

    private FittedPrimitive Box(Double3x3 f)
    {
        var min = new Double3(double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity);
        Double3 max = -min;
        foreach (Double3 p in Points)
        {
            double x = Double3.Dot(p, f.C0), y = Double3.Dot(p, f.C1), z = Double3.Dot(p, f.C2);
            if (x < min.X) min.X = x;
            if (x > max.X) max.X = x;
            if (y < min.Y) min.Y = y;
            if (y > max.Y) max.Y = y;
            if (z < min.Z) min.Z = z;
            if (z > max.Z) max.Z = z;
        }

        return new FittedPrimitive
        {
            Shape = ColliderShapes.Box,
            Axes = f,
            Center = f * ((min + max) * 0.5),
            HalfExtents = new Double3(
                Math.Max((max.X - min.X) / 2, MinHalfAlong(f.C0)),
                Math.Max((max.Y - min.Y) / 2, MinHalfAlong(f.C1)),
                Math.Max((max.Z - min.Z) / 2, MinHalfAlong(f.C2))),
        };
    }

    private FittedPrimitive Sphere(Double3x3 f, Double3 center)
    {
        double farthest = 0;
        foreach (Double3 p in Points) farthest = Math.Max(farthest, Double3.LengthSquared(p - center));
        double min = Math.Min(MinRadius(f.C0, f.C1), 2 * MinHalfAlong(f.C2));
        return new FittedPrimitive { Shape = ColliderShapes.Sphere, Axes = f, Center = center, Radius = Math.Max(Math.Sqrt(farthest), min) };
    }

    private double RadiusAround(Double3x3 f, Double3 center)
    {
        double farthest = 0;
        foreach (Double3 p in Points)
        {
            Double3 offset = p - center;
            double x = Double3.Dot(offset, f.C0), z = Double3.Dot(offset, f.C2);
            farthest = Math.Max(farthest, x * x + z * z);
        }
        return Math.Max(Math.Sqrt(farthest), MinRadius(f.C0, f.C2));
    }

    private FittedPrimitive Cylinder(Double3x3 f, Double3 center, double radius)
    {
        double low = double.PositiveInfinity, high = double.NegativeInfinity;
        foreach (Double3 p in Points)
        {
            double along = Double3.Dot(p - center, f.C1);
            low = Math.Min(low, along);
            high = Math.Max(high, along);
        }

        return new FittedPrimitive
        {
            Shape = ColliderShapes.Cylinder,
            Axes = f,
            Center = center + f.C1 * ((low + high) / 2),
            Radius = radius,
            HalfLength = Math.Max((high - low) / 2, MinHalfAlong(f.C1)),
        };
    }

    // Each point has to be within a radius of the segment, so the segment must reach at least as far as the point
    // less the height of the cap over it.
    private FittedPrimitive Capsule(Double3x3 f, Double3 center, double radius)
    {
        double low = double.PositiveInfinity, high = double.NegativeInfinity;
        foreach (Double3 p in Points)
        {
            Double3 offset = p - center;
            double x = Double3.Dot(offset, f.C0), along = Double3.Dot(offset, f.C1), z = Double3.Dot(offset, f.C2);
            double cap = Math.Sqrt(Math.Max(0, radius * radius - x * x - z * z));
            low = Math.Min(low, along + cap);
            high = Math.Max(high, along - cap);
        }

        return new FittedPrimitive
        {
            Shape = ColliderShapes.Capsule,
            Axes = f,
            Center = center + f.C1 * ((low + high) / 2),
            Radius = radius,
            HalfLength = Math.Max((high - low) / 2, MinHalfAlong(f.C1)),
        };
    }
}
