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
internal sealed class HullMerger(List<MeshPart> parts, double threshold, CoacdOptions options, WorkBudget budget)
{
    /// <summary>Hulls with vertices closer than this are next to each other.</summary>
    private const double Near = 0.01;

    /// <summary>How many costs can be looked through in the time of one of the <see cref="TriangleTree.Steps"/>.</summary>
    private const int CostsPerStep = 50;

    private readonly List<MeshPart> _parts = parts;
    private readonly List<ConvexHull> _hulls = parts.ConvertAll(p => p.Hull!);
    /// <summary>For each part, the cost of merging it with each one before it.</summary>
    private readonly List<double[]> _costs = [];

    /// <summary>Returns the hulls that are left, or null if the budget was spent.</summary>
    public List<ConvexHull>? Run()
    {
        for (int i = 0; i < _parts.Count; i++) _costs.Add(new double[i]);
        budget.Spend((long)_parts.Count * (_parts.Count - 1) / 2);
        Parallel.For(0, _parts.Count, i => Parallel.For(0, i, j => _costs[i][j] = CostOf(i, j)));

        var pairs = new List<(int, int)>();

        while (!budget.IsSpent)
        {
            budget.Spend((long)_parts.Count * _parts.Count / 2 / CostsPerStep);
            (int a, int b) = (-1, -1);
            double lowest = double.PositiveInfinity;
            for (int i = 0; i < _parts.Count; i++)
                for (int j = 0; j < i; j++)
                    if (_costs[i][j] < lowest)
                        (lowest, a, b) = (_costs[i][j], i, j);
            if (a < 0 || lowest > threshold) return _hulls;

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
        return null;
    }

    private void Update(List<(int, int)> pairs)
    {
        budget.Spend(pairs.Count);
        Parallel.ForEach(pairs, pair => _costs[pair.Item1][pair.Item2] = CostOf(pair.Item1, pair.Item2));
    }

    private double CostOf(int a, int b)
    {
        if (AreApart(_parts[a], _parts[b])) return double.PositiveInfinity;
        if (!AreNear(_hulls[a].Vertices, _hulls[b].Vertices) && !Overlap(_hulls[a], _hulls[b])) return double.PositiveInfinity;
        if (ConvexHull.Of([.. _hulls[a].Vertices, .. _hulls[b].Vertices]) is not { } hull) return double.PositiveInfinity;
        return Concavity.Measure(MeshPart.Combine(_parts[a], _parts[b]), hull, options.SampleResolution, budget, threshold);
    }

    /// <summary>A quick test that rules out most pairs. The rest may still not be near each other.</summary>
    private static bool AreApart(MeshPart a, MeshPart b)
    {
        for (int axis = 0; axis < 3; axis++)
            if (a.Min[axis] > b.Max[axis] + 2 * Near || b.Min[axis] > a.Max[axis] + 2 * Near) return true;
        return false;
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
}
