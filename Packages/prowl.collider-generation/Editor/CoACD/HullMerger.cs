// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.
//
// Ported from CoACD (https://github.com/SarahWeiii/CoACD), Copyright (c) 2022 Xinyue Wei, Minghua Liu.
// Licensed under the MIT License. See the LICENSE file in this folder.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using Prowl.Vector;

namespace Prowl.Editor.Colliders;

/// <summary>Merges hulls that are next to each other, those with the least concave result first.</summary>
internal sealed class HullMerger(List<MeshPart> parts, double threshold, CoacdOptions options)
{
    /// <summary>Hulls with vertices closer than this are next to each other.</summary>
    private const double Near = 0.01;

    private readonly List<MeshPart> _parts = parts;
    private readonly List<ConvexHull> _hulls = parts.ConvertAll(p => p.Hull!);
    /// <summary>For each part, the cost of merging it with each one before it.</summary>
    private readonly List<double[]> _costs = [];

    public List<ConvexHull> Run()
    {
        for (int i = 0; i < _parts.Count; i++) _costs.Add(new double[i]);
        var pairs = new List<(int, int)>();
        for (int i = 0; i < _parts.Count; i++)
            for (int j = 0; j < i; j++)
                pairs.Add((i, j));
        Update(pairs);

        while (true)
        {
            (int a, int b) = (-1, -1);
            double lowest = double.PositiveInfinity;
            for (int i = 0; i < _parts.Count; i++)
                for (int j = 0; j < i; j++)
                    if (_costs[i][j] < lowest)
                        (lowest, a, b) = (_costs[i][j], i, j);
            if (a < 0 || (lowest > threshold && (options.MaxHulls <= 0 || _parts.Count <= options.MaxHulls))) return _hulls;

            // The later one goes and the last one takes its place.
            _hulls[b] = ConvexHull.Of([.. _hulls[a].Vertices, .. _hulls[b].Vertices])!;
            _parts[b] = MeshPart.Combine(_parts[a], _parts[b]);
            int last = _parts.Count - 1;
            for (int i = 0; i < last; i++)
                if (i != a)
                    _costs[Math.Max(a, i)][Math.Min(a, i)] = _costs[last][i];
            (_hulls[a], _parts[a]) = (_hulls[last], _parts[last]);
            _hulls.RemoveAt(last);
            _parts.RemoveAt(last);
            _costs.RemoveAt(last);

            pairs.Clear();
            for (int i = 0; i < last; i++)
                if (i != b)
                    pairs.Add((Math.Max(b, i), Math.Min(b, i)));
            Update(pairs);
        }
    }

    private void Update(List<(int, int)> pairs) => Parallel.ForEach(pairs, pair => _costs[pair.Item1][pair.Item2] = CostOf(pair.Item1, pair.Item2));

    private double CostOf(int a, int b)
    {
        if (!AreNear(_hulls[a].Vertices, _hulls[b].Vertices) && !Overlap(_hulls[a], _hulls[b])) return double.PositiveInfinity;
        if (ConvexHull.Of([.. _hulls[a].Vertices, .. _hulls[b].Vertices]) is not { } hull) return double.PositiveInfinity;

        // How far over the threshold it is only matters if it may be merged anyway.
        double limit = options.MaxHulls > 0 ? double.PositiveInfinity : threshold;
        return Concavity.Measure(MeshPart.Combine(_parts[a], _parts[b]), hull, options.SampleResolution, limit);
    }

    private static bool AreNear(Double3[] a, Double3[] b)
    {
        foreach (Double3 p in a)
            foreach (Double3 q in b)
                if (Double3.LengthSquared(p - q) < Near * Near)
                    return true;
        return false;
    }

    /// <summary>Whether either hull has a vertex in the other. That only happens where solids overlap.</summary>
    private static bool Overlap(ConvexHull a, ConvexHull b)
        => Array.Exists(a.Vertices, v => IsInside(b, v)) || Array.Exists(b.Vertices, v => IsInside(a, v));

    private static bool IsInside(ConvexHull hull, Double3 point)
    {
        for (int i = 0; i < hull.Indices.Length; i += 3)
        {
            Double3 a = hull.Vertices[hull.Indices[i]];
            if (Double3.Dot(Double3.Cross(hull.Vertices[hull.Indices[i + 1]] - a, hull.Vertices[hull.Indices[i + 2]] - a), point - a) > 0) return false;
        }
        return true;
    }

    /// <summary>Joins the closest vertices of a hull until it has no more than <paramref name="maxVertices"/>.</summary>
    public static ConvexHull Simplify(ConvexHull hull, int maxVertices)
    {
        if (hull.Vertices.Length <= maxVertices) return hull;

        var points = new List<Double3>(hull.Vertices);
        var isUsed = new List<bool>();
        foreach (Double3 _ in points) isUsed.Add(true);
        var edges = new HashSet<(int, int)>();
        for (int i = 0; i < hull.Indices.Length; i++)
        {
            int from = hull.Indices[i], to = hull.Indices[i % 3 == 2 ? i - 2 : i + 1];
            edges.Add((Math.Min(from, to), Math.Max(from, to)));
        }

        for (int count = points.Count; count > maxVertices; count--)
        {
            (int a, int b) = (-1, -1);
            double shortest = double.PositiveInfinity;
            foreach ((int from, int to) in edges)
            {
                double length = Double3.LengthSquared(points[from] - points[to]);
                if (length < shortest) (shortest, a, b) = (length, from, to);
            }
            if (a < 0) break;

            int middle = points.Count;
            points.Add((points[a] + points[b]) * 0.5);
            isUsed[a] = isUsed[b] = false;
            isUsed.Add(true);
            foreach ((int from, int to) in new List<(int, int)>(edges))
            {
                if (from != a && from != b && to != a && to != b) continue;
                edges.Remove((from, to));
                int other = from == a || from == b ? to : from;
                if (other != a && other != b) edges.Add((other, middle));
            }
        }

        var left = new List<Double3>();
        for (int i = 0; i < points.Count; i++)
            if (isUsed[i])
                left.Add(points[i]);
        return ConvexHull.Of(left.ToArray()) ?? hull;
    }
}
