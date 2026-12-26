// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Vector.Geometry;

using Xunit;

using static Prowl.Vector.Geometry.Intersection;

namespace Prowl.Vector.Tests;

public class IntersectionTests
{
    [Fact]
    public void RayAgainstPlane()
    {
        Assert.True(RayPlane(Float3.Zero, Float3.UnitZ, -Float3.UnitZ, -5, out float distance));
        Assert.Equal(5f, distance);
        Assert.False(RayPlane(Float3.Zero, Float3.UnitX, -Float3.UnitZ, -5, out _));
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(0.002f)] // Sides of a few millimetres
    [InlineData(1000f)]
    public void RayAgainstTriangleOfAnySize(float size)
    {
        Float3 a = Float3.Zero, b = new(size, 0, 0), c = new(0, size, 0);

        Assert.True(RayTriangle(new Float3(size * 0.2f, size * 0.3f, -2), Float3.UnitZ, a, b, c, out float distance, out float u, out float v));
        TestUtil.AssertClose(new Float3(2, 0.2f, 0.3f), new Float3(distance, u, v), 1e-3f);
        Assert.False(RayTriangle(new Float3(size * 0.6f, size * 0.6f, -2), Float3.UnitZ, a, b, c, out _, out _, out _));
        Assert.False(RayTriangle(new Float3(size * 0.2f, size * 0.3f, 2), Float3.UnitZ, a, b, c, out _, out _, out _));
        Assert.False(RayTriangle(new Float3(-2, size * 0.3f, 0), Float3.UnitX, a, b, c, out _, out _, out _));
    }

    [Fact]
    public void RayAlongThePlaneOfASlantedTriangle()
    {
        // Past the triangle and heading away, where rounding leaves the two not quite parallel
        Float3 b = new(0.3f, -0.1f, -0.4f), c = new(0.1f, -0.2f, 0.8f), direction = Float3.Normalize(c - b);
        Assert.False(RayTriangle(direction * 5, direction, Float3.Zero, b, c, out _, out _, out _));
    }

    [Fact]
    public void BarycentricOfThinTriangles()
    {
        // With its corners on a line there are none
        var along = new Float3(0.7f, 0.1f, 0.1f);
        PointTriangleBarycentric(Float3.UnitX, Float3.Zero, along, along * 3, out float u, out float v);
        Assert.Equal((0f, 0f), (u, v));

        PointTriangleBarycentric(new Float3(0.5f, 0.00025f, 0), Float3.Zero, Float3.UnitX, new Float3(1, 0.001f, 0), out u, out v);
        TestUtil.AssertClose(new Float2(0.25f, 0.25f), new Float2(u, v));
    }

    [Fact]
    public void RayAgainstBox()
    {
        Float3 min = new(-1), max = new(1);

        Assert.True(RayAABB(new Float3(-5, 0, 0), Float3.UnitX, min, max, out float near, out float far));
        Assert.Equal((4f, 6f), (near, far));
        Assert.True(RayAABB(Float3.Zero, Float3.UnitX, min, max, out near, out far));
        Assert.Equal((0f, 1f), (near, far));
        Assert.False(RayAABB(new Float3(5, 0, 0), Float3.UnitX, min, max, out _, out _));
        Assert.False(RayAABB(new Float3(-5, 2, 0), Float3.UnitX, min, max, out _, out _));
    }

    [Theory]
    [InlineData(-5, 0, true, 3, 7)]
    [InlineData(0, 0, true, -2, 2)] // From inside
    [InlineData(-5, 2, true, 5, 5)] // Touching
    [InlineData(-5, 3, false, 0, 0)]
    [InlineData(5, 0, false, 0, 0)] // Behind
    public void RayAgainstRoundShapes(float x, float y, bool expected, float t0, float t1)
    {
        var origin = new Float3(x, y, 0);

        Assert.Equal(expected, RaySphere(origin, Float3.UnitX, Float3.Zero, 2, out float s0, out float s1));
        Assert.Equal(expected, RayCylinderInfinite(origin, Float3.UnitX, Float3.Zero, Float3.UnitZ, 2, out float c0, out float c1));
        if (expected) TestUtil.AssertClose(new Float4(t0, t1, t0, t1).XYZ, new Float3(s0, s1, c0));
        if (expected) TestUtil.AssertClose(t1, c1);
    }

    [Fact]
    public void RayAgainstCappedCylinder()
    {
        Float3 a = new(0, 0, -1), b = new(0, 0, 1);

        Assert.True(RayCylinderCapped(new Float3(-5, 0, 0), Float3.UnitX, a, b, 2, out float side));
        Assert.True(RayCylinderCapped(new Float3(1, 0, -5), Float3.UnitZ, a, b, 2, out float cap));
        Assert.Equal((3f, 4f), (side, cap));
        Assert.False(RayCylinderCapped(new Float3(-5, 0, 1.5f), Float3.UnitX, a, b, 2, out _));
        Assert.False(RayCylinderCapped(new Float3(5, 0, 0), Float3.UnitX, a, b, 2, out _));
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(0.001f)]
    public void ClosestPointsOfAnySize(float size)
    {
        Float3 a = Float3.Zero, b = new(size, 0, 0), c = new(0, size, 0), above = new Float3(0.2f, 0.3f, 0.5f) * size;
        float eps = size * 1e-4f;

        ClosestPointOnLineToPoint(a, b, new Float3(3, 1, 0) * size, out Float3 onLine);
        TestUtil.AssertClose(new Float3(3, 0, 0) * size, onLine, eps);
        ClosestPointOnLineSegmentToPoint(a, b, new Float3(0.5f, 1, 0) * size, out Float3 onSegment);
        TestUtil.AssertClose(new Float3(0.5f, 0, 0) * size, onSegment, eps);
        ClosestPointOnTriangleToPoint(above, a, b, c, out Float3 onTriangle);
        TestUtil.AssertClose(new Float3(0.2f, 0.3f, 0) * size, onTriangle, eps);
        ClosestPointOnTriangleToPoint(new Float3(1, 1, 0) * size, a, b, c, out Float3 onEdge);
        TestUtil.AssertClose(new Float3(0.5f, 0.5f, 0) * size, onEdge, eps);
        PointTriangleBarycentric(above, a, b, c, out float u, out float v);
        TestUtil.AssertClose(new Float2(0.2f, 0.3f), new Float2(u, v));
        Assert.True(IsPointInTriangle(u, v) && !IsPointInTriangle(0.7f, 0.4f) && !IsPointInTriangle(-0.1f, 0.4f));

        float[] weights = new float[4];
        Assert.True(PolygonMeanValueWeights(new Float3(0.5f, 0.5f, 0) * size, [a, b, new Float3(size, size, 0), c], weights));
        Assert.All(weights, w => TestUtil.AssertClose(0.25f, w, 1e-3f));
    }

    [Fact]
    public void ClosestPointsOnSolids()
    {
        ClosestPointOnPlaneToPoint(new Float3(1, 5, 2), Float3.UnitY, 3, out Float3 onPlane);
        ClosestPointOnAABBToPoint(new Float3(5, 0.5f, -3), Float3.Zero, Float3.One, out Float3 onBox);
        ClosestPointOnSphereToPoint(new Float3(5, 1, 1), Float3.One, 2, out Float3 onSphere);
        ClosestPointOnSphereToPoint(Float3.One, Float3.One, 2, out Float3 fromCentre);

        Assert.Equal((new Float3(1, 3, 2), new Float3(1, 0.5f, 0), new Float3(3, 1, 1)), (onPlane, onBox, onSphere));
        TestUtil.AssertClose(2f, Float3.Distance(Float3.One, fromCentre));
        Assert.Equal((2f, -3f), (SignedDistancePointToPlane(new Float3(1, 5, 2), Float3.UnitY, 3), SignedDistancePointToPlane(Float3.Zero, Float3.UnitY, 3)));
    }

    [Fact]
    public void ClosestPointsOfSegmentsAreNoFurtherThanAnyOthers()
    {
        var random = new Random(1);
        Float3 Next() => new(random.NextSingle(), random.NextSingle(), random.NextSingle());
        for (int i = 0; i < 200; i++)
        {
            Float3 p1 = Next(), q1 = Next(), p2 = Next(), q2 = Next();
            // Parallel, a point, and very small
            if (i % 5 == 0) q2 = p2 + (q1 - p1) * (random.NextSingle() - 0.5f);
            if (i % 5 == 1) q2 = p2;
            float size = i % 5 == 2 ? 1e-3f : 1f;

            ClosestPointsLineSegmentLineSegment(p1 * size, q1 * size, p2 * size, q2 * size, out Float3 c1, out Float3 c2, out float s, out float t);

            float best = float.MaxValue;
            for (int a = 0; a <= 20; a++)
            {
                Float3 on = Maths.Lerp(p1, q1, a / 20f);
                best = Math.Min(best, DistanceSqPointToLineSegment(p2, q2, on));
            }

            Assert.InRange(s, 0f, 1f);
            Assert.InRange(t, 0f, 1f);
            TestUtil.AssertClose(Maths.Lerp(p1, q1, s) * size, c1);
            Assert.True(Float3.Distance(c1, c2) / size <= MathF.Sqrt(best) + 1e-4f, $"Case {i}: {Float3.Distance(c1, c2) / size} but {MathF.Sqrt(best)} is possible");
            TestUtil.AssertClose(Float3.DistanceSquared(c1, c2), DistanceSqSegmentSegment(p1 * size, q1 * size, p2 * size, q2 * size));
        }
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(0.001f)]
    public void SegmentsCrossingIn2D(float size)
    {
        Float2 a = new(0, 0), b = new Float2(4, 0) * size, c = new Float2(1, -1) * size, d = new Float2(1, 3) * size;

        Assert.True(SegmentSegment2DOverlap(a, b, c, d, out Float2 at, out float t));
        TestUtil.AssertClose(new Float2(1, 0) * size, at);
        TestUtil.AssertClose(0.25f, t);
        Assert.False(SegmentSegment2DOverlap(a, b, d, d + new Float2(0, 1) * size, out _, out _));
        Assert.False(SegmentSegment2DOverlap(a, b, c, c + b, out _, out _));
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(0.002f)]
    public void TrianglesCrossing(float size)
    {
        Float3 a = Float3.Zero, b = new Float3(4, 0, 0) * size, c = new Float3(0, 4, 0) * size;
        bool Crosses(Float3 p, Float3 q, Float3 r) => TriangleTriangle(a, b, c, p * size, q * size, r * size);

        Assert.True(Crosses(new Float3(1, 1, -1), new Float3(1, 1, 1), new Float3(9, 9, 1)));
        Assert.False(Crosses(new Float3(1, 1, 0.5f), new Float3(1, 1, 1), new Float3(9, 9, 1)));
        Assert.False(Crosses(new Float3(3, 3, -1), new Float3(3, 3, 1), new Float3(9, 9, 1)));

        // In the same plane, over each other and side by side
        Assert.True(Crosses(new Float3(1, 1, 0), new Float3(5, 1, 0), new Float3(1, 5, 0)));
        Assert.False(Crosses(new Float3(1, 5, 0), new Float3(3, 5, 0), new Float3(1, 8, 0)));
        Assert.False(Crosses(new Float3(3, 3, 0), new Float3(3, 5, 0), new Float3(5, 3, 0)));
    }

    [Fact]
    public void SegmentAgainstPlane()
    {
        Assert.True(LineSegmentPlane(Float3.Zero, new Float3(0, 4, 0), Float3.UnitY, 1, out Float3 at));
        Assert.Equal(Float3.UnitY, at);
        Assert.False(LineSegmentPlane(Float3.Zero, new Float3(0, 4, 0), Float3.UnitY, 5, out _));
        Assert.False(LineSegmentPlane(Float3.Zero, new Float3(4, 0, 0), Float3.UnitY, 1, out _));
    }

    [Fact]
    public void SidesOfAPlane()
    {
        Assert.Equal(PlaneIntersectionType.Front, ClassifyPointToPlane(new Float3(0, 2, 0), Float3.UnitY, 1));
        Assert.Equal(PlaneIntersectionType.Back, ClassifyPointToPlane(Float3.Zero, Float3.UnitY, 1));
        Assert.Equal(PlaneIntersectionType.Intersecting, ClassifyPointToPlane(Float3.UnitY, Float3.UnitY, 1));
        Assert.Equal(PlaneIntersectionType.Front, ClassifySphereToPlane(new Float3(0, 3, 0), 1, Float3.UnitY, 1));
        Assert.Equal(PlaneIntersectionType.Intersecting, ClassifySphereToPlane(new Float3(0, 3, 0), 3, Float3.UnitY, 1));
        Assert.Equal(PlaneIntersectionType.Back, ClassifySphereToPlane(new Float3(0, -3, 0), 1, Float3.UnitY, 1));
        Assert.Equal(PlaneIntersectionType.Front, ClassifyAABBToPlane(new Float3(2), new Float3(3), Float3.UnitY, 1));
        Assert.Equal(PlaneIntersectionType.Intersecting, ClassifyAABBToPlane(Float3.Zero, new Float3(3), Float3.UnitY, 1));
        Assert.Equal(PlaneIntersectionType.Back, ClassifyAABBToPlane(new Float3(-3), Float3.Zero, Float3.UnitY, 1));
    }
}
