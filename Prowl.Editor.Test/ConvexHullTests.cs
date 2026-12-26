// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;

using Prowl.Editor.Colliders;
using Prowl.Vector;

using Xunit;

namespace Prowl.Editor.Test;

public class ConvexHullTests
{
    /// <summary>Checks that the hull is closed, convex, made of the points it was given, and holds all of them.</summary>
    private static ConvexHull AssertHull(Double3[] points)
    {
        ConvexHull hull = Assert.IsType<ConvexHull>(ConvexHull.Of(points));
        double size = points.Max(p => Double3.Length(p - points[0]));
        Assert.Subset(points.ToHashSet(), hull.Vertices.ToHashSet());
        Assert.Equal(Enumerable.Range(0, hull.Vertices.Length), hull.Indices.Distinct().Order());

        var edges = new HashSet<(int, int)>();
        double volume = 0;
        for (int i = 0; i < hull.Indices.Length; i += 3)
        {
            (int ia, int ib, int ic) = (hull.Indices[i], hull.Indices[i + 1], hull.Indices[i + 2]);
            Assert.True(edges.Add((ia, ib)) && edges.Add((ib, ic)) && edges.Add((ic, ia)), "an edge is used twice in the same direction");

            (Double3 a, Double3 b, Double3 c) = (hull.Vertices[ia], hull.Vertices[ib], hull.Vertices[ic]);
            Double3 normal = Double3.Normalize(Double3.Cross(b - a, c - a));
            foreach (Double3 p in points) Assert.True(Double3.Dot(normal, p - a) <= 1e-5 * size, $"a point is outside by {Double3.Dot(normal, p - a) / size}");
            volume += Double3.Dot(a - points[0], Double3.Cross(b - points[0], c - points[0])) / 6;
        }
        Assert.All(edges, e => Assert.Contains((e.Item2, e.Item1), edges));
        Assert.Equal(0, (hull.Volume - volume) / (size * size * size), 1e-6);
        return hull;
    }

    [Fact]
    public void Cube_IgnoresPointsInsideItAndOnItsSides()
    {
        var points = new List<Double3>();
        for (int x = 0; x <= 4; x++)
            for (int y = 0; y <= 4; y++)
                for (int z = 0; z <= 4; z++)
                    points.Add(new Double3(x, y, z));
        ConvexHull hull = AssertHull([.. points]);
        Assert.Equal(8, hull.Vertices.Length);
        Assert.Equal(64, hull.Volume, 4);
    }

    [Fact]
    public void FlatPoints_HaveNoHull()
    {
        Assert.Null(ConvexHull.Of([]));
        Assert.Null(ConvexHull.Of([Double3.Zero, Double3.Zero, Double3.Zero, Double3.Zero]));
        Assert.Null(ConvexHull.Of([.. Enumerable.Range(0, 9).Select(i => new Double3(i, 2 * i, 3 * i))]));
        Assert.Null(ConvexHull.Of([.. Enumerable.Range(0, 9).Select(i => new Double3(i % 3, i / 3, i % 3 + i / 3))]));
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(1e-4, 0)]
    [InlineData(1e4, 1e6)]
    public void RandomPoints(double size, double offset)
    {
        var random = new Random(1);
        for (int i = 0; i < 300; i++)
        {
            // Whole numbers put many points in the same planes and lines, or in the same place.
            var points = new Double3[random.Next(4, 60)];
            for (int k = 0; k < points.Length; k++)
                points[k] = (i % 2 == 0 ? new Double3(random.Next(5), random.Next(5), random.Next(5)) : new Double3(random.NextDouble(), random.NextDouble(), random.NextDouble())) * size
                    + new Double3(offset, -offset, offset);
            if (ConvexHull.Of(points) != null) AssertHull(points);
        }
    }

    [Fact]
    public void TurnedCylinder_HasNoVerticesFromRounding()
    {
        // The middle of the ends and of the sides, where single precision puts some points slightly too far out.
        var points = new List<Double3>();
        Quaternion turn = Quaternion.FromEuler(new Float3(20, 30, 40));
        for (int side = 0; side < 32; side++)
            for (int ring = 0; ring <= 10; ring++)
            {
                (double sin, double cos) = Math.SinCos(2 * Math.PI * side / 32);
                points.Add((Double3)(turn * new Float3((float)cos, ring / 5f, (float)sin)));
                points.Add((Double3)(turn * new Float3((float)cos * ring / 10f, 2, (float)sin * ring / 10f)));
            }
        Assert.Equal(64, AssertHull([.. points]).Vertices.Length);
    }
}
