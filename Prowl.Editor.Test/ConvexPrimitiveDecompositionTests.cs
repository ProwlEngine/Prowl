// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Prowl.Editor.Colliders;
using Prowl.Vector;

using Xunit;

namespace Prowl.Editor.Test;

public class ConvexPrimitiveDecompositionTests
{
    /// <summary>A triangle list with the shapes the tests are made of. Normals point outwards.</summary>
    internal sealed class Shape
    {
        public readonly List<Double3> Vertices = [];
        public readonly List<int> Indices = [];

        public Shape Quad(Double3 a, Double3 b, Double3 c, Double3 d)
        {
            int first = Vertices.Count;
            Vertices.AddRange([a, b, c, d]);
            Indices.AddRange([first, first + 1, first + 2, first, first + 2, first + 3]);
            return this;
        }

        // Each face has its own vertices, as an importer leaves them.
        public Shape Box(Double3 min, Double3 max)
        {
            Double3 P(int i) => new((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z);
            foreach (int[] q in (int[][])[[0, 2, 3, 1], [4, 5, 7, 6], [0, 1, 5, 4], [2, 6, 7, 3], [0, 4, 6, 2], [1, 3, 7, 5]])
                Quad(P(q[0]), P(q[1]), P(q[2]), P(q[3]));
            return this;
        }

        /// <summary>Spins a profile of (radius, height) pairs, from the bottom up, about Y.</summary>
        public Shape Lathe(int sides, params (double Radius, double Height)[] profile)
        {
            Double3 P(int side, (double Radius, double Height) p)
                => new(p.Radius * Math.Cos(2 * Math.PI * side / sides), p.Height, p.Radius * Math.Sin(2 * Math.PI * side / sides));
            for (int i = 0; i < sides; i++)
                for (int k = 0; k + 1 < profile.Length; k++)
                    Quad(P(i, profile[k]), P(i, profile[k + 1]), P(i + 1, profile[k + 1]), P(i + 1, profile[k]));
            return this;
        }

        public Shape Cylinder(double radius, double height, int sides = 24)
            => Lathe(sides, (0, -height / 2), (radius, -height / 2), (radius, height / 2), (0, height / 2));

        public Shape Capsule(double radius, double segment, int rings = 8)
        {
            var profile = new List<(double, double)>();
            for (int i = 0; i <= rings; i++) profile.Add(Ring(-Math.PI / 2 + Math.PI / 2 * i / rings, -segment / 2));
            for (int i = segment > 0 ? 0 : 1; i <= rings; i++) profile.Add(Ring(Math.PI / 2 * i / rings, segment / 2));
            return Lathe(24, [.. profile]);

            (double, double) Ring(double angle, double offset) => (radius * Math.Cos(angle), radius * Math.Sin(angle) + offset);
        }

        public Shape Turned(Double3x3 rotation, Double3 offset)
        {
            for (int i = 0; i < Vertices.Count; i++) Vertices[i] = rotation * Vertices[i] + offset;
            return this;
        }
    }

    /// <summary>A wall 3 m high with one doorway of 0.9 by 2.1 m, starting at <paramref name="door"/>.</summary>
    private static Shape Wall(double width, double door, double thickness)
    {
        var shape = new Shape();
        void Block(double x0, double x1, double y0, double y1)
        {
            if (thickness > 0) shape.Box(new Double3(x0, y0, 0), new Double3(x1, y1, thickness));
            else shape.Quad(new Double3(x0, y0, 0), new Double3(x1, y0, 0), new Double3(x1, y1, 0), new Double3(x0, y1, 0));
        }
        Block(0, door, 0, 2.1);
        Block(0, door, 2.1, 3);
        Block(door, door + 0.9, 2.1, 3);
        Block(door + 0.9, width, 2.1, 3);
        Block(door + 0.9, width, 0, 2.1);
        return shape;
    }

    private static Shape Room() => new Shape()
        .Box(new Double3(-3, -0.1, -3), new Double3(3, 0.1, 3)).Box(new Double3(-3, 2.9, -3), new Double3(3, 3.1, 3))
        .Box(new Double3(-3, 0.1, -3), new Double3(-2.8, 2.9, 3)).Box(new Double3(2.8, 0.1, -3), new Double3(3, 2.9, 3))
        .Box(new Double3(-2.8, 0.1, -3), new Double3(2.8, 2.9, -2.8)).Box(new Double3(-2.8, 0.1, 2.8), new Double3(2.8, 2.9, 3));

    private static Double3 RandomVector(Random random, double size = 1)
        => new Double3(random.NextDouble() * 2 - 1, random.NextDouble() * 2 - 1, random.NextDouble() * 2 - 1) * size;

    private static Double3x3 RandomRotation(Random random)
    {
        Double3 x = Double3.Normalize(RandomVector(random));
        Double3 y = Double3.Normalize(Double3.Cross(RandomVector(random), x));
        return new Double3x3(x, y, Double3.Cross(x, y));
    }

    private static DecompositionResult Run(Shape shape, double maxError, Action<DecompositionOptions>? configure = null)
    {
        var options = new DecompositionOptions { MaxError = maxError };
        configure?.Invoke(options);
        DecompositionResult result = ConvexPrimitiveDecomposition.Run(shape.Vertices.ToArray(), shape.Indices.ToArray(), options);
        AssertSound(shape, result, options);
        return result;
    }

    private static bool Covers(DecompositionResult result, Double3 point)
        => result.Primitives.Any(p => p.Outside(point) <= 1e-9);

    /// <summary>
    /// What has to hold for any mesh: all of its surface is covered, every number is finite, and nothing reaches too far
    /// into the open. Measured here by brute force, apart from the code being tested.
    /// </summary>
    private static void AssertSound(Shape shape, DecompositionResult result, DecompositionOptions options, int samples = 200)
    {
        var random = new Random(17);
        Assert.NotEqual(DecompositionStatus.BudgetReached, result.Status);

        foreach (FittedPrimitive p in result.Primitives)
        {
            Assert.True(double.IsFinite(p.Volume) && p.Volume > 0, $"volume {p.Volume}");
            Assert.True(double.IsFinite(p.Center.X + p.Center.Y + p.Center.Z), $"center {p.Center}");
            Assert.True(Double3.Dot(Double3.Cross(p.Axes.C0, p.Axes.C1), p.Axes.C2) > 0.999999, "axes are not right-handed");
            foreach (int v in p.Vertices)
                Assert.True(p.Outside(result.Vertices[v]) <= 1e-9 * (1 + Double3.Length(p.Bounds)), $"a vertex is outside by {p.Outside(result.Vertices[v])}");
        }

        for (int i = 0; i < samples; i++)
        {
            int t = random.Next(shape.Indices.Count / 3) * 3;
            double u = random.NextDouble(), v = random.NextDouble();
            if (u + v > 1) (u, v) = (1 - u, 1 - v);
            Double3 a = shape.Vertices[shape.Indices[t]], b = shape.Vertices[shape.Indices[t + 1]], c = shape.Vertices[shape.Indices[t + 2]];
            Assert.True(result.Primitives.Any(p => p.Outside(a + (b - a) * u + (c - a) * v) <= 1e-5), "part of the surface isn't covered");
        }

        if (result.Status == DecompositionStatus.ReachesTooFar) return;
        bool mirrored = Double3.Dot(options.Transform.C0, Double3.Cross(options.Transform.C1, options.Transform.C2)) < 0;
        foreach (FittedPrimitive p in result.Primitives)
            for (int i = 0; i < samples / 4; i++)
            {
                Double3 b = p.Bounds, r = RandomVector(random);
                Double3 point = p.Center + p.Axes * p.ClosestLocal(new Double3(r.X * b.X, r.Y * b.Y, r.Z * b.Z));
                double open = OpenDistance(shape, options.Transform, options.Transform * point, mirrored);
                Assert.True(open <= 1.5 * options.MaxError + 1e-6, $"a {p.Shape} reaches {open:F3} m into the open, with a limit of {options.MaxError}");
            }
    }

    // The distance to the mesh, or 0 in solid material.
    private static double OpenDistance(Shape shape, Double3x3 transform, Double3 point, bool mirrored)
    {
        double nearest = double.PositiveInfinity, angle = 0;
        for (int i = 0; i < shape.Indices.Count; i += 3)
        {
            Double3 a = transform * shape.Vertices[shape.Indices[i]] - point;
            Double3 b = transform * shape.Vertices[shape.Indices[i + 1]] - point;
            Double3 c = transform * shape.Vertices[shape.Indices[i + 2]] - point;
            nearest = Math.Min(nearest, Double3.Length(TriangleTree.ClosestPoint(Double3.Zero, a, b, c)));
            double la = Double3.Length(a), lb = Double3.Length(b), lc = Double3.Length(c);
            angle += 2 * Math.Atan2(Double3.Dot(a, Double3.Cross(b, c)),
                la * lb * lc + Double3.Dot(a, b) * lc + Double3.Dot(b, c) * la + Double3.Dot(c, a) * lb);
        }
        return (mirrored ? -angle : angle) / (4 * Math.PI) > 0.5 ? 0 : nearest;
    }

    // ---- the maths ---------------------------------------------------------------------------

    [Fact]
    public void Eigenvectors_RebuildTheMatrix()
    {
        var random = new Random(1);
        for (int i = 0; i < 2000; i++)
        {
            SymmetricMatrix m = default;
            // Now and then only one or two terms, which leaves equal eigenvalues.
            for (int k = 0; k <= i % 4; k++) m += SymmetricMatrix.Outer(RandomVector(random), random.NextDouble());
            Double3x3 v = m.Eigenvectors(out Double3 values);

            Assert.True(values.X >= values.Y && values.Y >= values.Z);
            Assert.Equal(1, Double3.Dot(Double3.Cross(v.C0, v.C1), v.C2), 1e-12);
            SymmetricMatrix rebuilt = SymmetricMatrix.Outer(v.C0, values.X) + SymmetricMatrix.Outer(v.C1, values.Y) + SymmetricMatrix.Outer(v.C2, values.Z);
            Assert.Equal(m.XX, rebuilt.XX, 1e-12);
            Assert.Equal(m.YY, rebuilt.YY, 1e-12);
            Assert.Equal(m.ZZ, rebuilt.ZZ, 1e-12);
            Assert.Equal(m.XY, rebuilt.XY, 1e-12);
            Assert.Equal(m.XZ, rebuilt.XZ, 1e-12);
            Assert.Equal(m.YZ, rebuilt.YZ, 1e-12);
        }
    }

    [Fact]
    public void Eigenvectors_OfNothing_AreStillAxes()
    {
        Double3x3 v = default(SymmetricMatrix).Eigenvectors(out Double3 values);
        Assert.Equal(Double3.Zero, values);
        Assert.Equal(1, Double3.Dot(Double3.Cross(v.C0, v.C1), v.C2), 1e-12);
    }

    [Theory]
    [InlineData(ColliderShapes.Box)]
    [InlineData(ColliderShapes.Sphere)]
    [InlineData(ColliderShapes.Capsule)]
    [InlineData(ColliderShapes.Cylinder)]
    public void Fits_HoldEveryPoint(ColliderShapes shape)
    {
        var random = new Random(2);
        var fitter = new PrimitiveFitter(Double3x3.Identity, 0.005, shape);
        for (int i = 0; i < 5000; i++)
        {
            // Includes single points, and points all on a line or a plane.
            Double3 size = new(random.NextDouble(), i % 5 < 2 ? 0 : random.NextDouble(), i % 5 == 0 ? 0 : random.NextDouble());
            var points = new Double3[1 + random.Next(30)];
            Double3 offset = RandomVector(random, 10);
            for (int k = 0; k < points.Length; k++) points[k] = RandomVector(random) * size + offset;

            fitter.SetPoints(points, [.. Enumerable.Range(0, points.Length)]);
            FittedPrimitive p = fitter.Best([RandomRotation(random)]);

            Assert.Equal(shape, p.Shape);
            Assert.True(double.IsFinite(p.Volume) && p.Volume > 0);
            foreach (Double3 point in points) Assert.True(p.Outside(point) < 1e-9, $"outside by {p.Outside(point)}");
        }
    }

    // The segment's ends must reach every point's cap, so moving either end inwards has to leave a point out.
    [Fact]
    public void Capsule_IsNoLongerThanItNeedsToBe()
    {
        var random = new Random(3);
        var fitter = new PrimitiveFitter(Double3x3.Identity, 1e-9, ColliderShapes.Capsule);
        for (int i = 0; i < 2000; i++)
        {
            Double3[] points = [.. Enumerable.Range(0, 20).Select(_ => RandomVector(random) * new Double3(0.2, 1, 0.2))];
            fitter.SetPoints(points, [.. Enumerable.Range(0, points.Length)]);
            FittedPrimitive p = fitter.Best([RandomRotation(random)]);
            if (p.HalfLength < 0.01) continue;

            foreach (double end in (double[])[-1, 1])
            {
                var shorter = new FittedPrimitive
                {
                    Shape = p.Shape,
                    Axes = p.Axes,
                    Radius = p.Radius,
                    Center = p.Center - p.Axes.C1 * (end * 0.001),
                    HalfLength = p.HalfLength - 0.001,
                };
                Assert.Contains(points, point => shorter.Outside(point) > 0);
            }
        }
    }

    [Fact]
    public void WindingNumber_MatchesTheSumOverEveryTriangle()
    {
        var random = new Random(4);
        Shape shape = new Shape().Capsule(0.5, 1).Box(new Double3(1, 0, 0), new Double3(2, 1, 1));
        var tree = new TriangleTree(shape.Vertices.ToArray(), shape.Indices.ToArray());
        TriangleTree[] triangles = [.. shape.Indices.Chunk(3).Select(t => new TriangleTree(shape.Vertices.ToArray(), t))];
        for (int i = 0; i < 1000; i++)
        {
            // Half of them are right beside the surface.
            Double3 point = RandomVector(random, 3);
            if (i % 2 == 0) point = shape.Vertices[random.Next(shape.Vertices.Count)] + RandomVector(random, 0.01);

            Assert.Equal(triangles.Sum(t => t.WindingNumber(point)), tree.WindingNumber(point), 0.02);
            Assert.Equal(triangles.Min(t => t.Distance(point)), tree.Distance(point), 1e-12);
        }
    }

    [Fact]
    public void ClosestPoint_IsNoFartherThanAnySampledPoint()
    {
        var random = new Random(5);
        for (int i = 0; i < 500; i++)
        {
            Double3 a = RandomVector(random), b = RandomVector(random), c = RandomVector(random), p = RandomVector(random, 2);
            Double3 closest = TriangleTree.ClosestPoint(p, a, b, c);
            Double3 normal = Double3.Normalize(Double3.Cross(b - a, c - a));
            Assert.Equal(0, Double3.Dot(closest - a, normal), 1e-9);
            for (int k = 0; k < 200; k++)
            {
                double u = random.NextDouble(), v = random.NextDouble() * (1 - u);
                Assert.True(Double3.Length(p - closest) <= Double3.Length(p - (a + (b - a) * u + (c - a) * v)) + 1e-9);
            }
        }
    }

    // ---- known shapes ------------------------------------------------------------------------

    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(1, 4, 1)]
    [InlineData(0.6, 1, 1.8)]
    public void Box_IsOneTightBoxHoweverItIsTurned(double x, double y, double z)
    {
        var random = new Random(6);
        for (int i = 0; i < 5; i++)
        {
            Shape shape = new Shape().Box(new Double3(-x, -y, -z) * 0.5, new Double3(x, y, z) * 0.5).Turned(RandomRotation(random), RandomVector(random, 5));
            FittedPrimitive p = Assert.Single(Run(shape, 0.1).Primitives);
            Assert.Equal(ColliderShapes.Box, p.Shape);
            Assert.Equal(1, p.Volume / (x * y * z), 1e-3);
        }
    }

    [Theory]
    [InlineData(ColliderShapes.Cylinder)]
    [InlineData(ColliderShapes.Capsule)]
    [InlineData(ColliderShapes.Sphere)]
    public void RoundShape_IsOnePrimitiveOfItsKind(ColliderShapes kind)
    {
        var random = new Random(7);
        for (int i = 0; i < 4; i++)
        {
            Shape shape = kind switch
            {
                ColliderShapes.Cylinder => new Shape().Cylinder(0.5, 1),
                ColliderShapes.Capsule => new Shape().Capsule(0.4, 1.2, rings: 5),
                _ => new Shape().Capsule(0.5, 0, rings: 5),
            };
            FittedPrimitive p = Assert.Single(Run(shape.Turned(RandomRotation(random), RandomVector(random, 5)), 0.1).Primitives);
            Assert.Equal(kind, p.Shape);
        }
    }

    [Fact]
    public void SeparateBoxes_StaySeparate()
        => Assert.Equal(2, Run(new Shape().Box(Double3.Zero, new Double3(1, 1, 1)).Box(new Double3(2, 0, 0), new Double3(3, 1, 1)), 0.1).Primitives.Count);

    [Fact]
    public void TouchingBoxes_AreTakenAsSolid()
    {
        DecompositionResult result = Run(new Shape().Box(Double3.Zero, new Double3(1, 1, 1)).Box(new Double3(1, 0, 0), new Double3(2, 1, 1)), 0.05);
        Assert.InRange(result.Primitives.Count, 1, 2);
        Assert.True(Covers(result, new Double3(0.5, 0.5, 0.5)));
    }

    [Theory]
    [InlineData(6)]
    [InlineData(40)]
    public void Doorway_StaysOpenInAWallOfAnyLength(double width)
    {
        var random = new Random(8);
        foreach (double thickness in (double[])[0, 0.2])
            for (int i = 0; i < 2; i++)
            {
                double door = 1 + random.NextDouble() * (width - 3);
                DecompositionResult result = Run(Wall(width, door, thickness), 0.25);
                Assert.False(Covers(result, new Double3(door + 0.45, 1, thickness / 2)), $"the door at {door} is blocked");
                Assert.True(Covers(result, new Double3(door / 2, 1, thickness / 2)));
                Assert.True(result.Primitives.Count <= 5, $"{result.Primitives.Count} primitives");
            }
    }

    [Fact]
    public void Room_KeepsItsInside()
    {
        DecompositionResult result = Run(Room(), 0.2);
        Assert.Equal(6, result.Primitives.Count);
        Assert.False(Covers(result, new Double3(0, 1.5, 0)));
    }

    // Reversed triangles make solid material look open. That may take more primitives, but must not leave anything out.
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void ReversedTriangles_AreStillCovered(int every)
    {
        Shape shape = new Shape().Cylinder(0.5, 1);
        for (int i = 0; i < shape.Indices.Count; i += 3 * every)
            (shape.Indices[i], shape.Indices[i + 1]) = (shape.Indices[i + 1], shape.Indices[i]);
        Assert.NotEmpty(Run(shape, 0.05).Primitives);
    }

    [Fact]
    public void DegenerateInput_GivesNothing()
    {
        var options = new DecompositionOptions();
        Double3 nan = new(double.NaN, 0, 0);
        Assert.Empty(ConvexPrimitiveDecomposition.Run([], [], options).Primitives);
        Assert.Empty(ConvexPrimitiveDecomposition.Run([Double3.Zero, Double3.UnitX], [0, 1, 0], options).Primitives);
        Assert.Empty(ConvexPrimitiveDecomposition.Run([Double3.Zero, Double3.UnitX, Double3.UnitX * 2], [0, 1, 2], options).Primitives);
        Assert.Empty(ConvexPrimitiveDecomposition.Run([Double3.Zero, Double3.UnitX, Double3.UnitY], [0, 1, 7], options).Primitives);
        Assert.Empty(ConvexPrimitiveDecomposition.Run([Double3.Zero, Double3.UnitX, nan], [0, 1, 2], options).Primitives);
        Assert.Single(ConvexPrimitiveDecomposition.Run([Double3.Zero, Double3.UnitX, Double3.UnitY], [0, 1, 2], new DecompositionOptions { MaxError = 2 }).Primitives);
    }

    [Fact]
    public void Shapes_LimitsWhatIsUsed()
    {
        foreach (ColliderShapes only in (ColliderShapes[])[ColliderShapes.Box, ColliderShapes.Capsule])
            Assert.All(Run(new Shape().Cylinder(0.5, 1, sides: 12), 0.25, o => o.Shapes = only).Primitives, p => Assert.Equal(only, p.Shape));
    }

    [Fact]
    public void TooManyPrimitives_IsReported()
    {
        var shape = new Shape();
        for (int i = 0; i < 5; i++) shape.Box(new Double3(3 * i, 0, 0), new Double3(3 * i + 1, 1, 1));
        Assert.Equal(DecompositionStatus.TooManyPrimitives, Run(shape, 0.1, o => o.MaxPrimitives = 4).Status);
        Assert.Equal(DecompositionStatus.Complete, Run(shape, 0.1, o => o.MaxPrimitives = 5).Status);
    }

    /// <summary>A ramp <paramref name="length"/> long, half as high and as wide.</summary>
    private static Shape Ramp(double length)
    {
        Double3 toe = new(length, 0, 0), top = new(0, length / 2, 0), across = new(0, 0, length / 2);
        var shape = new Shape().Quad(Double3.Zero, toe, toe + across, across).Quad(Double3.Zero, across, top + across, top).Quad(toe, top, top + across, toe + across);
        int first = shape.Vertices.Count;
        shape.Vertices.AddRange([Double3.Zero, top, toe, across, toe + across, top + across]);
        shape.Indices.AddRange([first, first + 1, first + 2, first + 3, first + 4, first + 5]);
        return shape;
    }

    // The sides are single triangles, which boxes only follow once they are cut up. That takes more cuts the larger it is.
    [Theory]
    [InlineData(1, 0.037)]
    [InlineData(10, 0.25)]
    public void Ramp_KeepsToTheLimit(double length, double maxError)
        => Assert.Equal(DecompositionStatus.Complete, Run(Ramp(length), maxError).Status);

    [Fact]
    public void ReachingTooFar_IsReported()
        => Assert.Equal(DecompositionStatus.ReachesTooFar, Run(Ramp(10), 0.25, o => o.MaxSplitDepth = 4).Status);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BudgetReached_IsReported(bool byQueries)
    {
        DecompositionResult result = ConvexPrimitiveDecomposition.Run(
            new Shape().Box(Double3.Zero, new Double3(1, 1, 1)).Vertices.ToArray(), new Shape().Box(Double3.Zero, new Double3(1, 1, 1)).Indices.ToArray(),
            byQueries ? new DecompositionOptions { MaxError = 0.01, QueryBudget = 10 } : new DecompositionOptions { MaxError = 0.01, FitBudget = 10 });
        Assert.Equal(DecompositionStatus.BudgetReached, result.Status);
        Assert.Empty(result.Primitives);
    }

    [Fact]
    public void PointTree_FindsTheNearestInAnyArrangement()
    {
        var random = new Random(5);
        // On a coarse grid, so that many are in the same place or equally far away
        Double3[] points = [.. Enumerable.Range(0, 300).Select(i => new Double3(random.Next(6), random.Next(6), i % 3 == 0 ? 0 : random.Next(6)))];
        var tree = new PointTree(points);
        for (int from = 0; from < points.Length; from++)
        {
            int[] expected = [.. Enumerable.Range(0, points.Length).Where(i => i != from && i % 7 != from % 7)
                .OrderBy(i => Double3.LengthSquared(points[i] - points[from])).ThenBy(i => i).Take(8).Order()];
            Assert.Equal(expected, tree.Nearest(from, 8, i => i % 7 == from % 7).Order());
        }
    }

    // The limit is in metres, whichever way the mesh gets to be its size.
    [Fact]
    public void Transform_IsPartOfTheLimit()
    {
        Shape small = Wall(6, 3, 0.2);
        for (int i = 0; i < small.Vertices.Count; i++) small.Vertices[i] *= new Double3(-0.01, 0.02, 0.1);
        DecompositionResult result = Run(small, 0.25, o => o.Transform = new Double3x3(Double3.UnitX * -100, Double3.UnitY * 50, Double3.UnitZ * 10));
        Assert.InRange(result.Primitives.Count, 1, 5);
        Assert.False(Covers(result, new Double3(3.45, 1, 0.1) * new Double3(-0.01, 0.02, 0.1)));

        // The same mesh left small is all within the limit.
        Assert.Single(Run(small, 0.25).Primitives);
    }

    [Fact]
    public void SkewedAndMirroredRoundShapes_KeepToTheLimit()
    {
        var random = new Random(9);
        for (int i = 0; i < 3; i++)
        {
            Double3x3 skew = RandomRotation(random) * new Double3x3(Double3.UnitX * -3, Double3.UnitY, Double3.UnitZ * 0.5) * RandomRotation(random);
            DecompositionResult result = Run(new Shape().Cylinder(0.5, 1, sides: 12).Capsule(0.3, 2, rings: 3), 0.2, o => o.Transform = skew);
            Assert.Equal(DecompositionStatus.Complete, result.Status);
        }
    }

    // ---- the same every time -----------------------------------------------------------------

    private static string Describe(DecompositionResult result)
        => string.Join("\n", result.Primitives.Select(p => $"{p.Shape} {p.Center:R} {p.Axes.C0:R} {p.Axes.C1:R} {p.HalfExtents:R} {p.Radius:R} {p.HalfLength:R}"));

    [Fact]
    public void Result_IsTheSameEveryTimeAndOnEveryThread()
    {
        // Symmetric, so many merges cost the same and only a fixed order gives the same result
        Shape shape = Room().Cylinder(0.5, 2);
        string first = Describe(Run(shape, 0.2));
        string[] others = new string[3];
        Parallel.For(0, others.Length, i => others[i] = Describe(Run(shape, 0.2)));
        Assert.All(others, other => Assert.Equal(first, other));
    }

    [Fact]
    public void TriangleOrder_DoesNotBreakAnything()
    {
        var random = new Random(10);
        for (int i = 0; i < 2; i++)
        {
            Shape shape = Wall(6, 2, 0.2).Cylinder(0.4, 2);
            int[][] triangles = [.. shape.Indices.Chunk(3)];
            random.Shuffle(triangles);
            shape.Indices.Clear();
            shape.Indices.AddRange(triangles.SelectMany(t => t));
            Assert.False(Covers(Run(shape, 0.1), new Double3(2.45, 1, 0.1)));
        }
    }
}
