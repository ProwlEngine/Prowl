// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Vector;

namespace Prowl.Editor.Colliders;

/// <summary>Finds which of a set of points are nearest to one of them.</summary>
internal sealed class PointTree
{
    private readonly Double3[] _points;
    // Each range of these is split at its middle one, with those lower along the axis before it and the rest after.
    private readonly int[] _order;
    private readonly byte[] _axes;

    private readonly PriorityQueue<int, (double, int)> _nearest = new();

    public PointTree(Double3[] points)
    {
        _points = points;
        _order = new int[points.Length];
        for (int i = 0; i < _order.Length; i++) _order[i] = i;
        _axes = new byte[points.Length];
        Build(0, points.Length);
    }

    private void Build(int start, int end)
    {
        if (end - start < 2) return;
        Double3 min = _points[_order[start]], max = min;
        for (int i = start + 1; i < end; i++)
        {
            Double3 p = _points[_order[i]];
            min = new Double3(Math.Min(min.X, p.X), Math.Min(min.Y, p.Y), Math.Min(min.Z, p.Z));
            max = new Double3(Math.Max(max.X, p.X), Math.Max(max.Y, p.Y), Math.Max(max.Z, p.Z));
        }
        Double3 size = max - min;
        int axis = size.X >= size.Y && size.X >= size.Z ? 0 : size.Y >= size.Z ? 1 : 2;

        _order.AsSpan(start, end - start).Sort((a, b) => _points[a][axis].CompareTo(_points[b][axis]));
        int middle = (start + end) / 2;
        _axes[middle] = (byte)axis;
        Build(start, middle);
        Build(middle + 1, end);
    }

    /// <summary>
    /// Finds the points nearest to point <paramref name="from"/>, leaving out that one and any that
    /// <paramref name="isExcluded"/> is true for. Of those equally far away, the ones with the lowest index are used.
    /// </summary>
    /// <returns>Up to <paramref name="count"/> indices, in no particular order.</returns>
    public int[] Nearest(int from, int count, Predicate<int> isExcluded)
    {
        _nearest.Clear();
        if (count > 0) Search(0, _order.Length, from, count, isExcluded);
        int[] found = new int[_nearest.Count];
        for (int i = 0; i < found.Length; i++) found[i] = _nearest.Dequeue();
        return found;
    }

    private void Search(int start, int end, int from, int count, Predicate<int> isExcluded)
    {
        if (start >= end) return;
        int middle = (start + end) / 2, index = _order[middle];
        Double3 offset = _points[from] - _points[index];
        if (index != from && !isExcluded(index))
        {
            // Holds the closest found so far with the farthest of those on top, to be dropped first.
            _nearest.Enqueue(index, (-Double3.LengthSquared(offset), -index));
            if (_nearest.Count > count) _nearest.Dequeue();
        }
        if (end - start == 1) return;

        double across = offset[_axes[middle]];
        if (across < 0) Search(start, middle, from, count, isExcluded);
        else Search(middle + 1, end, from, count, isExcluded);

        // Points past the split are at least this far away
        if (_nearest.Count == count && _nearest.TryPeek(out _, out (double Distance, int) farthest) && across * across > -farthest.Distance) return;
        if (across < 0) Search(middle + 1, end, from, count, isExcluded);
        else Search(start, middle, from, count, isExcluded);
    }
}
