// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Vector;

namespace Prowl.Editor.Colliders;

/// <summary>
/// Finds how far a point is from a triangle mesh, and whether it is in solid material. Not safe to share between threads.
/// </summary>
internal sealed class TriangleTree
{
    private const int LeafSize = 4;

    private struct Node
    {
        public Double3 Min, Max;
        /// <summary>The first triangle of a leaf, or the left child. The right child is <see cref="Right"/>.</summary>
        public int Start, Right;
        /// <summary>How many triangles a leaf holds, 0 for the nodes above.</summary>
        public int Count;

        // The node's triangles as one, for when they are far away: their summed area normals, their centre, and the
        // distance from it to the farthest corner of the bounds.
        public Double3 AreaNormal, AreaCenter;
        public double Reach;
    }

    private readonly record struct Triangle(Double3 A, Double3 B, Double3 C)
    {
        public Double3 Center => (A + B + C) * (1.0 / 3);
        public Double3 AreaNormal => Double3.Cross(B - A, C - A) * 0.5;
    }

    private readonly Triangle[] _triangles;
    private readonly List<Node> _building = [];
    private readonly Node[] _nodes;
    private readonly int[] _stack = new int[128];

    /// <summary>How much work the queries so far took, as the number of nodes they looked at.</summary>
    public long Steps { get; private set; }

    /// <summary><paramref name="indices"/> holds three per triangle, wound so that normals point out of solid material.</summary>
    public TriangleTree(ReadOnlySpan<Double3> vertices, ReadOnlySpan<int> indices)
    {
        _triangles = new Triangle[indices.Length / 3];
        for (int i = 0; i < _triangles.Length; i++)
            _triangles[i] = new Triangle(vertices[indices[3 * i]], vertices[indices[3 * i + 1]], vertices[indices[3 * i + 2]]);
        Build(0, _triangles.Length);
        _nodes = [.. _building];
        _building.Clear();
    }

    private int Build(int start, int count)
    {
        Double3 min = _triangles[start].A, max = min;
        Double3 areaNormal = Double3.Zero, areaCenter = Double3.Zero;
        double area = 0;
        foreach (Triangle t in _triangles.AsSpan(start, count))
        {
            min = Min(min, Min(t.A, Min(t.B, t.C)));
            max = Max(max, Max(t.A, Max(t.B, t.C)));
            Double3 normal = t.AreaNormal;
            double size = Double3.Length(normal);
            areaNormal += normal;
            areaCenter += t.Center * size;
            area += size;
        }

        areaCenter = area > 0 ? areaCenter * (1 / area) : (min + max) * 0.5;
        var node = new Node
        {
            Min = min,
            Max = max,
            Start = start,
            Count = count,
            AreaNormal = areaNormal,
            AreaCenter = areaCenter,
            Reach = Double3.Length(Max(max - areaCenter, areaCenter - min)),
        };

        int id = _building.Count;
        _building.Add(node);
        if (count <= LeafSize) return id;

        Double3 extent = max - min;
        Comparison<Triangle> order = extent.X >= extent.Y && extent.X >= extent.Z ? (a, b) => a.Center.X.CompareTo(b.Center.X)
            : extent.Y >= extent.Z ? (a, b) => a.Center.Y.CompareTo(b.Center.Y)
            : (a, b) => a.Center.Z.CompareTo(b.Center.Z);
        _triangles.AsSpan(start, count).Sort(order);

        node.Count = 0;
        node.Start = Build(start, count / 2);
        node.Right = Build(start + count / 2, count - count / 2);
        _building[id] = node;
        return id;
    }

    /// <summary>The distance from <paramref name="point"/> to the nearest triangle.</summary>
    public double Distance(Double3 point)
    {
        double best = double.PositiveInfinity;
        int depth = 0, steps = 0;
        _stack[depth++] = 0;
        while (depth > 0)
        {
            steps++;
            ref readonly Node node = ref _nodes[_stack[--depth]];
            if (DistanceSquared(point, node) >= best) continue;

            if (node.Count > 0)
            {
                foreach (ref readonly Triangle t in _triangles.AsSpan(node.Start, node.Count))
                    best = Math.Min(best, Double3.LengthSquared(ClosestPoint(point, t.A, t.B, t.C) - point));
                continue;
            }

            bool leftFirst = DistanceSquared(point, _nodes[node.Start]) < DistanceSquared(point, _nodes[node.Right]);
            _stack[depth++] = leftFirst ? node.Right : node.Start;
            _stack[depth++] = leftFirst ? node.Start : node.Right;
        }
        Steps += steps;
        return Math.Sqrt(best);
    }

    /// <summary>Whether <paramref name="point"/> is in solid material. Meshes with holes give the most sensible answer.</summary>
    public bool IsInside(Double3 point) => WindingNumber(point) > 0.5;

    /// <summary>How many times the mesh wraps around <paramref name="point"/>: 1 inside a closed mesh, 0 outside.</summary>
    public double WindingNumber(Double3 point)
    {
        // Past this many times a node's reach, its triangles look the same as a single one at their centre.
        const double FarFactor = 2.5;

        double solidAngle = 0;
        int depth = 0, steps = 0;
        _stack[depth++] = 0;
        while (depth > 0)
        {
            steps++;
            ref readonly Node node = ref _nodes[_stack[--depth]];
            Double3 offset = node.AreaCenter - point;
            double distance = Double3.Length(offset);
            if (distance > FarFactor * node.Reach)
            {
                solidAngle += Double3.Dot(node.AreaNormal, offset) / (distance * distance * distance);
                continue;
            }

            if (node.Count == 0)
            {
                _stack[depth++] = node.Start;
                _stack[depth++] = node.Right;
                continue;
            }

            foreach (ref readonly Triangle t in _triangles.AsSpan(node.Start, node.Count))
                solidAngle += SolidAngle(t.A - point, t.B - point, t.C - point);
        }
        Steps += steps;
        return solidAngle / (4 * Math.PI);
    }

    private static double SolidAngle(Double3 a, Double3 b, Double3 c)
    {
        double la = Double3.Length(a), lb = Double3.Length(b), lc = Double3.Length(c);
        return 2 * Math.Atan2(
            Double3.Dot(a, Double3.Cross(b, c)),
            la * lb * lc + Double3.Dot(a, b) * lc + Double3.Dot(b, c) * la + Double3.Dot(c, a) * lb);
    }

    private static double DistanceSquared(Double3 p, in Node node)
    {
        double x = Math.Max(0, Math.Max(node.Min.X - p.X, p.X - node.Max.X));
        double y = Math.Max(0, Math.Max(node.Min.Y - p.Y, p.Y - node.Max.Y));
        double z = Math.Max(0, Math.Max(node.Min.Z - p.Z, p.Z - node.Max.Z));
        return x * x + y * y + z * z;
    }

    private static Double3 Min(Double3 a, Double3 b) => new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z));

    private static Double3 Max(Double3 a, Double3 b) => new(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z));

    /// <summary>The point of a triangle nearest to <paramref name="p"/>.</summary>
    public static Double3 ClosestPoint(Double3 p, Double3 a, Double3 b, Double3 c)
    {
        // Checks the region each corner, edge and then the face is nearest in.
        Double3 ab = b - a, ac = c - a, ap = p - a;
        double abA = Double3.Dot(ab, ap), acA = Double3.Dot(ac, ap);
        if (abA <= 0 && acA <= 0) return a;

        Double3 bp = p - b;
        double abB = Double3.Dot(ab, bp), acB = Double3.Dot(ac, bp);
        if (abB >= 0 && acB <= abB) return b;

        double vc = abA * acB - abB * acA;
        if (vc <= 0 && abA >= 0 && abB <= 0) return a + ab * (abA / (abA - abB));

        Double3 cp = p - c;
        double abC = Double3.Dot(ab, cp), acC = Double3.Dot(ac, cp);
        if (acC >= 0 && abC <= acC) return c;

        double vb = abC * acA - abA * acC;
        if (vb <= 0 && acA >= 0 && acC <= 0) return a + ac * (acA / (acA - acC));

        double va = abB * acC - abC * acB;
        if (va <= 0 && acB - abB >= 0 && abC - acC >= 0) return b + (c - b) * ((acB - abB) / (acB - abB + abC - acC));

        double scale = 1 / (va + vb + vc);
        return a + ab * (vb * scale) + ac * (vc * scale);
    }
}
