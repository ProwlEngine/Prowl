// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Vector.Geometry;

using Xunit;

namespace Prowl.Vector.Tests;

public class GJKTests
{
    /// <summary>Random shapes against exact tests, leaving out the ones too close to touching to call.</summary>
    [Fact]
    public void AgreesWithExactTests()
    {
        var random = new Random(1);
        float Range(float size) => (random.NextSingle() * 2 - 1) * size;
        Float3 Next(float size) => new(Range(size), Range(size), Range(size));

        int[] overlaps = new int[4], total = new int[4];
        void Check(int kind, IBoundingShape a, IBoundingShape b, float gap)
        {
            if (Math.Abs(gap) < 0.02f) return;
            bool expected = gap < 0;
            total[kind]++;
            if (expected) overlaps[kind]++;
            Assert.True(GJK.Intersects(a, b) == expected, $"{a} and {b} should{(expected ? "" : " not")} overlap");
            Assert.True(GJK.Intersects(b, a) == expected, $"{b} and {a} should{(expected ? "" : " not")} overlap");
        }

        for (int i = 0; i < 300; i++)
        {
            Sphere sphere = new(Next(2), 0.2f + random.NextSingle()), other = new(Next(2), 0.2f + random.NextSingle());
            AABB box = AABB.FromCenterAndSize(Next(2), new Float3(0.3f) + Maths.Abs(Next(2)));
            var segment = new LineSegment(Next(2), Next(2));
            var triangle = new Triangle(Next(2), Next(2), Next(2));

            Check(0, sphere, other, Float3.Distance(sphere.Center, other.Center) - sphere.Radius - other.Radius);
            Check(1, sphere, box, box.GetDistanceToPoint(sphere.Center) - sphere.Radius);
            Check(2, sphere, triangle, Float3.Distance(sphere.Center, triangle.ClosestPointTo(sphere.Center)) - sphere.Radius);
            Check(3, sphere, segment, segment.GetDistanceToPoint(sphere.Center) - sphere.Radius);
        }

        Assert.All(overlaps, count => Assert.True(count > 20));
        for (int i = 0; i < 4; i++) Assert.True(total[i] - overlaps[i] > 20);
    }

    [Fact]
    public void FlatShapes()
    {
        var triangle = new Triangle(Float3.Zero, new Float3(4, 0, 0), new Float3(0, 4, 0));

        Assert.True(Intersection.LineSegmentTriangleOverlap(new Float3(1, 1, -1), new Float3(1, 1.2f, 1), triangle.V0, triangle.V1, triangle.V2));
        Assert.False(Intersection.LineSegmentTriangleOverlap(new Float3(3, 3, -1), new Float3(3, 3.2f, 1), triangle.V0, triangle.V1, triangle.V2));
        Assert.False(Intersection.LineSegmentTriangleOverlap(new Float3(1, 1, 0.1f), new Float3(1, 1.2f, 1), triangle.V0, triangle.V1, triangle.V2));
        Assert.True(Intersection.LineSegmentLineSegmentOverlap(new Float3(-1, 0, 0), new Float3(1, 0, 0), new Float3(0, -1, 0), new Float3(0, 1, 0)));
        Assert.False(Intersection.LineSegmentLineSegmentOverlap(new Float3(-1, 0, 0), new Float3(1, 0, 0), new Float3(0, -1, 0.1f), new Float3(0, 1, 0.1f)));
        Assert.True(Intersection.LineSegmentAABBOverlap(new Float3(-5, 0.5f, 0.5f), new Float3(5, 0.5f, 0.6f), Float3.Zero, Float3.One));
        Assert.False(Intersection.LineSegmentAABBOverlap(new Float3(-5, 1.5f, 0.5f), new Float3(5, 1.5f, 0.6f), Float3.Zero, Float3.One));
        Assert.True(Intersection.TriangleAABBOverlap(triangle.V0, triangle.V1, triangle.V2, new Float3(1, 1, -1), new Float3(2, 2, 1)));
        Assert.False(Intersection.TriangleAABBOverlap(triangle.V0, triangle.V1, triangle.V2, new Float3(2.1f, 2.1f, -1), new Float3(3, 3, 1)));
    }

    [Fact]
    public void ConesAndFrustums()
    {
        // The apex at the origin, opening along +Z to a radius of 2 at 4
        var cone = new Cone(Float3.Zero, new Float3(0, 0, 4), 2);
        Frustum frustum = Frustum.FromCamera(Float3.Zero, Float3.UnitZ, Float3.UnitY, Maths.PI / 2, 1f, 1f, 10f);

        Assert.True(Intersection.ConeSphereOverlap(cone, new Float3(2.4f, 0, 4), 0.5f));
        Assert.False(Intersection.ConeSphereOverlap(cone, new Float3(1.5f, 0, 1), 0.5f));
        Assert.True(Intersection.ConeAABBOverlap(cone, new Float3(1.5f, -1, 3.5f), new Float3(3, 1, 5)));
        Assert.False(Intersection.ConeAABBOverlap(cone, new Float3(1.5f, -1, 0), new Float3(3, 1, 2)));
        Assert.True(Intersection.ConeLineSegmentOverlap(cone, new Float3(-5, 0, 2), new Float3(5, 0.1f, 2)));
        Assert.False(Intersection.ConeLineSegmentOverlap(cone, new Float3(-5, 1.5f, 2), new Float3(5, 1.5f, 2)));
        Assert.True(Intersection.ConeTriangleOverlap(cone, new Float3(-5, -5, 2), new Float3(5, -5, 2), new Float3(0, 9, 2)));
        Assert.False(Intersection.ConeTriangleOverlap(cone, new Float3(-5, -5, 5), new Float3(5, -5, 5), new Float3(0, 9, 5)));
        Assert.True(Intersection.ConeConeOverlap(cone, new Cone(new Float3(0, 0, 5), new Float3(0, 0, 3), 1)));
        Assert.False(Intersection.ConeConeOverlap(cone, new Cone(new Float3(0, 0, -1), new Float3(0, 0, -3), 1)));
        Assert.True(Intersection.ConeFrustumOverlap(cone, frustum));

        Assert.True(Intersection.FrustumTriangleOverlap(frustum, new Float3(-50, -50, 5), new Float3(50, -50, 5), new Float3(0, 90, 5)));
        Assert.False(Intersection.FrustumTriangleOverlap(frustum, new Float3(-50, -50, 11), new Float3(50, -50, 11), new Float3(0, 90, 11)));
        Assert.True(Intersection.FrustumLineSegmentOverlap(frustum, new Float3(-50, 0, 5), new Float3(50, 0, 5)));
        Assert.False(Intersection.FrustumLineSegmentOverlap(frustum, new Float3(-50, 6, 5), new Float3(50, 6, 5)));
        Assert.True(Intersection.FrustumFrustumOverlap(frustum, frustum.Transform(Float4x4.CreateTranslation(new Float3(0, 0, 5)))));
        Assert.False(Intersection.FrustumFrustumOverlap(frustum, frustum.Transform(Float4x4.CreateTranslation(new Float3(0, 0, 10)))));
        Assert.True(Intersection.LineSegmentSphereOverlap(Float3.Zero, new Float3(5, 0, 0), new Float3(2, 1, 0), 1.1f));
        Assert.True(Intersection.TriangleSphereOverlap(Float3.Zero, new Float3(5, 0, 0), new Float3(0, 5, 0), new Float3(1, 1, 1), 1.1f));
    }
}
