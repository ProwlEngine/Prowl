// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Vector;

namespace Prowl.Editor.Colliders;

/// <summary>Joins up triangles whose corners are in the same place but are separate vertices.</summary>
internal static class VertexWelder
{
    /// <summary>
    /// Merges vertices in the same place. Also gives which one each vertex became, or -1 for those that aren't used or
    /// aren't finite, and the diagonal of the bounds.
    /// </summary>
    internal static (List<Double3> Vertices, int[] Remap, double Diagonal) Weld(ReadOnlySpan<Double3> vertices, ReadOnlySpan<int> indices)
    {
        var min = new Double3(double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity);
        Double3 max = -min;
        foreach (int index in indices)
        {
            if ((uint)index >= (uint)vertices.Length || !IsFinite(vertices[index])) continue;
            Double3 v = vertices[index];
            min = new Double3(Math.Min(min.X, v.X), Math.Min(min.Y, v.Y), Math.Min(min.Z, v.Z));
            max = new Double3(Math.Max(max.X, v.X), Math.Max(max.Y, v.Y), Math.Max(max.Z, v.Z));
        }

        var welded = new List<Double3>();
        int[] remap = new int[vertices.Length];
        Array.Fill(remap, -1);
        double diagonal = Double3.Length(max - min);
        if (!(diagonal > 0) || !double.IsFinite(diagonal)) return (welded, remap, 0);

        // Vertices this close can still land in different cells, so the neighbouring cells are searched too.
        double tolerance = 1e-6 * diagonal;
        double cellSize = 4 * tolerance;
        var cells = new Dictionary<(long, long, long), List<int>>();

        int IndexOf(Double3 v)
        {
            Double3 at = (v - min) * (1 / cellSize);
            long x0 = (long)Math.Floor(at.X - 0.25), x1 = (long)Math.Floor(at.X + 0.25);
            long y0 = (long)Math.Floor(at.Y - 0.25), y1 = (long)Math.Floor(at.Y + 0.25);
            long z0 = (long)Math.Floor(at.Z - 0.25), z1 = (long)Math.Floor(at.Z + 0.25);
            for (long x = x0; x <= x1; x++)
                for (long y = y0; y <= y1; y++)
                    for (long z = z0; z <= z1; z++)
                        if (cells.TryGetValue((x, y, z), out List<int>? near))
                            foreach (int other in near)
                                if (Double3.LengthSquared(welded[other] - v) <= tolerance * tolerance)
                                    return other;

            var cell = ((long)Math.Floor(at.X), (long)Math.Floor(at.Y), (long)Math.Floor(at.Z));
            if (!cells.TryGetValue(cell, out List<int>? list)) cells[cell] = list = [];
            list.Add(welded.Count);
            welded.Add(v);
            return welded.Count - 1;
        }

        foreach (int index in indices)
            if ((uint)index < (uint)vertices.Length && remap[index] < 0 && IsFinite(vertices[index]))
                remap[index] = IndexOf(vertices[index]);
        return (welded, remap, diagonal);
    }

    private static bool IsFinite(Double3 v) => double.IsFinite(v.X) && double.IsFinite(v.Y) && double.IsFinite(v.Z);
}
