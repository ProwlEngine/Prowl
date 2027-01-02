// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;

using Prowl.Editor.Colliders;
using Prowl.Vector;

using Xunit;

namespace Prowl.Editor.Test;

public class LoopTriangulatorTests
{
    private static double Cross(Double2 a, Double2 b, Double2 c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

    private static void Add(Dictionary<(int, int), int> edges, int from, int to, int count)
    {
        if (from == to) return;
        (int, int) edge = from < to ? (from, to) : (to, from);
        edges[edge] = edges.GetValueOrDefault(edge) + (from < to ? count : -count);
    }

    /// <summary>Fills loops, and checks that the triangles have exactly them as their outline and the area they go around.</summary>
    private static (List<Double2> Points, List<int> Triangles) Fill(params Double2[][] loops)
    {
        var points = new List<Double2>();
        var edges = new List<(int, int, int)>();
        double area = 0;
        foreach (Double2[] loop in loops)
        {
            for (int i = 0; i < loop.Length; i++)
            {
                edges.Add((points.Count + i, points.Count + (i + 1) % loop.Length, 1));
                area += Cross(Double2.Zero, loop[i], loop[(i + 1) % loop.Length]) / 2;
            }
            points.AddRange(loop);
        }

        Assert.True(LoopTriangulator.Fill(points.ToArray(), edges, out List<int> triangles, out List<Double2> added, out int[] sameAs));
        points.AddRange(added);

        var outline = new Dictionary<(int, int), int>();
        foreach ((int a, int b, int count) in edges) Add(outline, sameAs[a], sameAs[b], count);
        double filled = 0;
        for (int i = 0; i < triangles.Count; i += 3)
        {
            (int a, int b, int c) = (triangles[i], triangles[i + 1], triangles[i + 2]);
            Add(outline, a, b, -1);
            Add(outline, b, c, -1);
            Add(outline, c, a, -1);
            filled += Cross(points[a], points[b], points[c]) / 2;
        }
        Assert.All(outline.Values, count => Assert.Equal(0, count));
        Assert.Equal(area, filled, 6);
        return (points, triangles);
    }

    private static Double2[] Square(double x, double y, double size, bool clockwise = false)
    {
        Double2[] square = [new(x, y), new(x + size, y), new(x + size, y + size), new(x, y + size)];
        return clockwise ? [.. square.Reverse()] : square;
    }

    [Fact]
    public void Hole_IsLeftOpen()
    {
        (List<Double2> points, List<int> triangles) = Fill(Square(0, 0, 3), Square(1, 1, 1, clockwise: true));
        var middle = new Double2(1.5, 1.5);
        for (int i = 0; i < triangles.Count; i += 3)
        {
            (Double2 a, Double2 b, Double2 c) = (points[triangles[i]], points[triangles[i + 1]], points[triangles[i + 2]]);
            Assert.False(Cross(a, b, middle) > 0 && Cross(b, c, middle) > 0 && Cross(c, a, middle) > 0);
        }
        Assert.Equal(8, triangles.Count / 3);
    }

    [Fact]
    public void LoopsThatTouchOverlapOrCross()
    {
        Fill(Square(0, 0, 2), Square(1, 1, 2));
        Fill(Square(0, 0, 2), Square(2, 0, 2));
        Fill(Square(0, 0, 2), Square(1, 2, 2));
        Fill(Square(0, 0, 2), Square(2, 2, 2));
        Fill(Square(0, 0, 2), Square(0, 0, 2));
        Fill(Square(0, 0, 2), Square(0, 0, 2, clockwise: true));
        Fill((Double2[])[new(0, 0), new(2, 2), new(2, 0), new(0, 1)]);
    }

    [Fact]
    public void RandomLoops()
    {
        var random = new Random(1);
        for (int i = 0; i < 500; i++)
        {
            var loops = new Double2[random.Next(1, 4)][];
            for (int k = 0; k < loops.Length; k++)
            {
                loops[k] = new Double2[random.Next(3, 20)];
                for (int p = 0; p < loops[k].Length; p++)
                    loops[k][p] = i % 2 == 0 ? new Double2(random.Next(6), random.Next(6)) : new Double2(random.NextDouble(), random.NextDouble());
            }
            Fill(loops);
        }
    }

    [Fact]
    public void LoopsThatNearlyCoincide()
    {
        var random = new Random(2);
        for (int i = 0; i < 200; i++)
        {
            Double2 a = new(random.NextDouble(), random.NextDouble()), b = new(random.NextDouble(), random.NextDouble()), c = new(random.NextDouble(), random.NextDouble());
            Double2 Moved(Double2 p) => p + new Double2(random.NextDouble() - 0.5, random.NextDouble() - 0.5) * 1e-7;
            Fill([a, b, c], [Moved(a), Moved(b), Moved(c)], [Moved(c), Moved((a + b) * 0.5), Moved(a)], [Moved(b), Moved(a), Moved(c)]);
        }
    }

    [Fact]
    public void ManyPoints()
    {
        Double2[] Circle(int count, double radius, bool clockwise) => [.. Enumerable.Range(0, count).Select(i =>
        {
            (double sin, double cos) = Math.SinCos((clockwise ? -2 : 2) * Math.PI * i / count);
            return new Double2(cos, sin) * (radius * (i % 2 == 0 ? 1 : 0.9));
        })];
        Fill(Circle(5000, 2, false), Circle(3000, 1, true));
    }
}
