// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;

using Prowl.Editor.Colliders;
using Prowl.Vector;

using Xunit;

using Shape = Prowl.Editor.Test.ConvexPrimitiveDecompositionTests.Shape;

namespace Prowl.Editor.Test;

public class CoacdDecompositionTests
{
    /// <summary>A shape with the given outline, counter-clockwise, from z = 0 to <paramref name="depth"/>.</summary>
    private static Shape Extruded(double depth, params (double X, double Y)[] outline)
    {
        var shape = new Shape();
        Double2[] points = [.. outline.Select(p => new Double2(p.X, p.Y))];
        List<(int, int, int)> edges = [.. outline.Select((_, i) => (i, (i + 1) % outline.Length, 1))];
        Assert.True(LoopTriangulator.Fill(points, edges, out List<int> triangles, out _, out _));
        foreach (Double2 p in points) shape.Vertices.Add(new Double3(p.X, p.Y, 0));
        foreach (Double2 p in points) shape.Vertices.Add(new Double3(p.X, p.Y, depth));
        for (int i = 0; i < triangles.Count; i += 3)
        {
            (int a, int b, int c) = (triangles[i], triangles[i + 1], triangles[i + 2]);
            shape.Indices.AddRange([c, b, a, a + points.Length, b + points.Length, c + points.Length]);
        }
        for (int i = 0; i < points.Length; i++)
        {
            Double3 a = shape.Vertices[i], b = shape.Vertices[(i + 1) % points.Length], up = new(0, 0, depth);
            shape.Quad(a, b, b + up, a + up);
        }
        return shape;
    }

    private static Shape L() => Extruded(1, (0, 0), (3, 0), (3, 1), (1, 1), (1, 3), (0, 3));

    private static Shape U() => Extruded(1, (0, 0), (3, 0), (3, 3), (2, 3), (2, 1), (1, 1), (1, 3), (0, 3));

    private static Shape Ring() => new Shape().Lathe(24, (1, -0.3), (1.5, -0.3), (1.5, 0.3), (1, 0.3), (1, -0.3));

    private static bool Holds(ConvexHull hull, Double3 point, double tolerance)
    {
        for (int i = 0; i < hull.Indices.Length; i += 3)
        {
            Double3 a = hull.Vertices[hull.Indices[i]];
            Double3 normal = Double3.Normalize(Double3.Cross(hull.Vertices[hull.Indices[i + 1]] - a, hull.Vertices[hull.Indices[i + 2]] - a));
            if (Double3.Dot(normal, point - a) > tolerance) return false;
        }
        return true;
    }

    /// <summary>Checks that the hulls hold all of the surface and reach no further from it than the threshold allows.</summary>
    private static List<ConvexHull> Run(Shape shape, Action<CoacdOptions>? configure = null, bool isWithinThreshold = true)
    {
        var options = new CoacdOptions();
        configure?.Invoke(options);
        List<ConvexHull> hulls = CoacdDecomposition.Run(shape.Vertices.ToArray(), shape.Indices.ToArray(), options);

        double half = Enumerable.Range(0, 3).Max(axis => shape.Vertices.Max(v => v[axis]) - shape.Vertices.Min(v => v[axis])) / 2;
        var random = new Random(3);
        for (int i = 0; i < 1000; i++)
        {
            int t = 3 * random.Next(shape.Indices.Count / 3);
            (double u, double v) = (random.NextDouble(), random.NextDouble());
            if (u + v > 1) (u, v) = (1 - u, 1 - v);
            Double3 a = shape.Vertices[shape.Indices[t]], b = shape.Vertices[shape.Indices[t + 1]], c = shape.Vertices[shape.Indices[t + 2]];
            Double3 point = a + (b - a) * u + (c - a) * v;
            Assert.True(hulls.Any(h => Holds(h, point, 1e-5 * half)), "part of the surface isn't in a hull");
        }

        if (!isWithinThreshold) return hulls;
        double threshold = options.ThresholdInMeshUnits ? options.Threshold : options.Threshold * half;
        var tree = new TriangleTree(shape.Vertices.ToArray(), shape.Indices.ToArray());
        foreach (ConvexHull hull in hulls)
            for (int i = 0; i < 300; i++)
            {
                int t = 3 * random.Next(hull.Indices.Length / 3);
                Double3 point = (hull.Vertices[hull.Indices[t]] + hull.Vertices[hull.Indices[t + 1]] + hull.Vertices[hull.Indices[t + 2]]) * (1.0 / 3);
                double open = tree.IsInside(point) ? 0 : tree.Distance(point);
                Assert.True(open <= 1.1 * threshold, $"a hull reaches {open} into the open, with a threshold of {threshold}");
            }
        return hulls;
    }

    [Fact]
    public void ConvexShapes_StayWhole()
    {
        Assert.Equal(8, Assert.Single(Run(new Shape().Box(new Double3(-1, -2, -3), new Double3(4, 5, 6)))).Vertices.Length);
        Assert.Single(Run(new Shape().Cylinder(0.5, 2)));
        Assert.Single(Run(new Shape().Capsule(0.5, 1)));
    }

    [Fact]
    public void CornersAreCutWhereTheyAre()
    {
        List<ConvexHull> hulls = Run(L());
        Assert.Equal(2, hulls.Count);
        Assert.Equal(5, hulls.Sum(h => h.Volume), 0.05);

        hulls = Run(U());
        Assert.Equal(3, hulls.Count);
        Assert.Equal(7, hulls.Sum(h => h.Volume), 0.07);
    }

    [Fact]
    public void Ring_KeepsItsHole()
    {
        List<ConvexHull> hulls = Run(Ring());
        Assert.InRange(hulls.Count, 4, 16);
        Assert.DoesNotContain(hulls, h => Holds(h, Double3.Zero, 0));
    }

    [Fact]
    public void SolidsThatOverlap_AreCutOnTheirOwn()
    {
        Assert.Equal(3, Run(new Shape().Box(new Double3(0, 0, 0), new Double3(4, 1, 1)).Box(new Double3(1, -2, 0.25), new Double3(2, 3, 0.75)).Cylinder(0.5, 3)).Count);
        Assert.Equal(2, Run(new Shape().Box(new Double3(0, 0, 0), new Double3(4, 1, 1)).Box(new Double3(0, 1, 0), new Double3(1, 3, 1))).Count);

        // These are merged again: one in another, and one that hardly sticks out.
        Assert.Single(Run(new Shape().Box(new Double3(0, 0, 0), new Double3(4, 4, 4)).Box(new Double3(1, 1, 1), new Double3(2, 2, 2))));
        Assert.Single(Run(new Shape().Box(new Double3(0, 0, 0), new Double3(4, 4, 4)).Box(new Double3(1, 1, 1), new Double3(3, 3, 4.02))));
    }

    [Fact]
    public void Cavities_AreKept()
    {
        Shape cavity = new Shape().Box(new Double3(1, 1, 1), new Double3(3, 3, 3));
        cavity.Indices.Reverse();
        Shape box = new Shape().Box(Double3.Zero, new Double3(4, 4, 4));
        box.Indices.AddRange(cavity.Indices.Select(i => i + box.Vertices.Count));
        box.Vertices.AddRange(cavity.Vertices);

        List<ConvexHull> hulls = Run(box);
        // Six would do, but a search this short first cuts through the middle.
        Assert.InRange(hulls.Count, 6, 24);
        Assert.DoesNotContain(hulls, h => Holds(h, new Double3(2, 2, 2), 0));
    }

    [Fact]
    public void PlaceAndSizeDoNotMatter()
    {
        List<ConvexHull> expected = Run(U());
        foreach ((double scale, double offset) in ((double, double)[])[(0.01, 0), (100, 1000)])
        {
            Shape shape = U();
            for (int i = 0; i < shape.Vertices.Count; i++) shape.Vertices[i] = shape.Vertices[i] * scale + new Double3(offset, offset, -offset);
            List<ConvexHull> hulls = Run(shape);
            Assert.Equal(expected.Count, hulls.Count);
            for (int i = 0; i < hulls.Count; i++) Assert.Equal(1, hulls[i].Volume / (expected[i].Volume * scale * scale * scale), 3);
        }
    }

    [Fact]
    public void InsideOutMeshes_GiveTheSameHulls()
    {
        Shape shape = L();
        shape.Indices.Reverse();
        Assert.Equal(2, Run(shape, isWithinThreshold: false).Count);
    }

    [Fact]
    public void SameSeed_GivesTheSameHulls()
    {
        List<ConvexHull> first = Run(Ring()), second = Run(Ring());
        Assert.Equal(first.Select(h => h.Vertices), second.Select(h => h.Vertices));
        Assert.Equal(first.Select(h => h.Indices), second.Select(h => h.Indices));
    }

    [Fact]
    public void Threshold_InMeshUnits()
    {
        // Half the longest side is 1.5, and 0.8 is CoACD's own margin.
        List<ConvexHull> scaled = Run(Ring(), o => o.Threshold = 0.1);
        List<ConvexHull> inUnits = Run(Ring(), o => (o.Threshold, o.ThresholdInMeshUnits) = (0.1 * 1.5 / 0.8, true));
        Assert.Equal(scaled.Count, inUnits.Count);
        Assert.Equal(scaled.Sum(h => h.Volume), inUnits.Sum(h => h.Volume), 0.01);
        Assert.Single(Run(U(), o => (o.Threshold, o.ThresholdInMeshUnits) = (3, true)));
    }

    [Fact]
    public void FlatPieceOfTinyTriangles_IsReported()
    {
        // Two metres from the cube, and each triangle is too small to matter on its own
        Shape shape = new Shape().Box(new Double3(-10, -10, -10), new Double3(10, 10, 10));
        const int Squares = 32;
        const double Size = 0.5 / Squares;
        for (int i = 0; i < Squares * Squares; i++)
        {
            Double3 a = new(12 + i % Squares * Size, i / Squares * Size, 0), x = new(Size, 0, 0), y = new(0, Size, 0);
            shape.Quad(a, a + x, a + x + y, a + y).Quad(a + y, a + x + y, a + x, a);
        }
        CoacdDecomposition.Run(shape.Vertices.ToArray(), shape.Indices.ToArray(), new CoacdOptions(), out CoacdStatus status);
        Assert.Equal(CoacdStatus.MissingFlatPiece, status);
    }

    // The U is under 1% as long as the slab, which is too small to cut, and the middle of its hull is 0.1 from it
    [Theory]
    [InlineData(0.05, CoacdStatus.ReachesTooFar)]
    [InlineData(0.08, CoacdStatus.Complete)]
    public void PartsTooSmallToCut_MayOnlyReachALittleTooFar(double threshold, CoacdStatus expected)
    {
        Shape shape = U();
        for (int i = 0; i < shape.Vertices.Count; i++) shape.Vertices[i] *= 0.2;
        shape.Box(new Double3(0, 5, 0), new Double3(80, 6, 10));
        List<ConvexHull> hulls = CoacdDecomposition.Run(shape.Vertices.ToArray(), shape.Indices.ToArray(),
            new CoacdOptions { Threshold = threshold, ThresholdInMeshUnits = true }, out CoacdStatus status);
        Assert.Equal(expected, status);
        Assert.Equal(2, hulls.Count);
    }

    [Fact]
    public void BudgetReached_IsReported()
    {
        Shape shape = U();
        Assert.Empty(CoacdDecomposition.Run(shape.Vertices.ToArray(), shape.Indices.ToArray(), new CoacdOptions { CutBudget = 10 }, out CoacdStatus status));
        Assert.Equal(CoacdStatus.BudgetReached, status);

        // Nothing has to be cut here, but it is still compared with its hull.
        shape = new Shape().Box(Double3.Zero, new Double3(1, 1, 1));
        Assert.Single(CoacdDecomposition.Run(shape.Vertices.ToArray(), shape.Indices.ToArray(), new CoacdOptions { CutBudget = 10 }, out status));
        Assert.Equal(CoacdStatus.Complete, status);
        Assert.Empty(CoacdDecomposition.Run(shape.Vertices.ToArray(), shape.Indices.ToArray(), new CoacdOptions { MeasureBudget = 10 }, out status));
        Assert.Equal(CoacdStatus.BudgetReached, status);
    }

    [Fact]
    public void BudgetReached_IsReportedWhileMerging()
    {
        MeshPart[] halves = [Part(new Shape().Box(Double3.Zero, new Double3(1, 1, 1))), Part(new Shape().Box(new Double3(1, 0, 0), new Double3(2, 1, 1)))];
        Assert.Null(new HullMerger([.. halves], 0.05, new CoacdOptions(), new WorkBudget(1000)).Run());
    }

    [Fact]
    public void MeshesWithHoles_AreRejected()
    {
        Shape open = new Shape().Box(Double3.Zero, new Double3(1, 1, 1));
        Assert.True(CoacdDecomposition.IsWatertight(open.Vertices.ToArray(), open.Indices.ToArray()));
        open.Indices.RemoveRange(0, 3);
        Assert.False(CoacdDecomposition.IsWatertight(open.Vertices.ToArray(), open.Indices.ToArray()));
        Assert.Throws<ArgumentException>(() => CoacdDecomposition.Run(open.Vertices.ToArray(), open.Indices.ToArray(), new CoacdOptions()));
        Assert.Empty(CoacdDecomposition.Run([], [], new CoacdOptions()));
    }

    // ---- the parts ---------------------------------------------------------------------------

    private static MeshPart Part(Shape shape) => new(shape.Vertices.ToArray(), shape.Indices);

    [Fact]
    public void Cuts_LeaveClosedPartsThatAddUp()
    {
        var random = new Random(4);
        for (int i = 0; i < 300; i++)
        {
            // Boxes on a coarse grid share corners, edges and sides, and the cuts often run along those.
            int count = 0;
            var points = new List<Double3>();
            var indices = new List<int>();
            for (int k = random.Next(1, 5); k > 0; k--)
            {
                Double3 min = new(random.Next(4), random.Next(4), random.Next(4));
                ConvexHull box = ConvexHull.Of(new Shape().Box(min, min + new Double3(random.Next(1, 4), random.Next(1, 4), random.Next(1, 4))).Vertices.ToArray())!;
                points.AddRange(box.Vertices);
                indices.AddRange(box.Indices.Select(index => index + count));
                count = points.Count;
            }

            var parts = new List<MeshPart> { new(points.ToArray(), indices) };
            for (int cut = 0; cut < 4; cut++)
            {
                MeshPart part = parts[random.Next(parts.Count)];
                var plane = new CutPlane(random.Next(3), i % 2 == 0 ? random.Next(1, 7) : random.NextDouble() * 7);
                if (!part.Cut(plane, out MeshPart above, out MeshPart below)) continue;
                Assert.Equal(part.Volume, above.Volume + below.Volume, 6);
                Assert.True(above.Min[plane.Axis] >= plane.Offset - 1e-6 && below.Max[plane.Axis] <= plane.Offset + 1e-6);
                foreach (MeshPart half in (MeshPart[])[above, below])
                {
                    Assert.True(half.Close());
                    int[] corners = [.. half.Triangles.SelectMany(t => (int[])[t.A, t.B, t.C])];
                    Assert.True(CoacdDecomposition.IsWatertight(half.Points, corners));
                    Assert.Equal(half.Volume, new MeshPart(half.Points, [.. corners]).Volume, 6);
                }
                parts.Remove(part);
                parts.AddRange([above, below]);
            }
        }
    }

    [Fact]
    public void HalvesOfAConvexShape_AreMergedAgain()
    {
        Assert.True(Part(new Shape().Box(Double3.Zero, new Double3(2, 2, 2))).Cut(new CutPlane(0, 0.7), out MeshPart above, out MeshPart below));
        Assert.True(above.Close() && below.Close());
        ConvexHull hull = Assert.Single(new HullMerger([above, below], 0.05, new CoacdOptions(), new WorkBudget(long.MaxValue)).Run()!);
        Assert.Equal(8, hull.Volume, 5);
    }
}
