// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Xunit;

namespace Prowl.Vector.Tests;

public class TriangleTests
{
    // A 3-4-5 triangle, facing +Z
    private static readonly Triangle s_triangle = new(new Float3(0, 0, 1), new Float3(3, 0, 1), new Float3(0, 4, 1));

    [Fact]
    public void Measurements()
    {
        Assert.Equal((6f, 12f), (s_triangle.Area, s_triangle.Perimeter));
        Assert.Equal(Float3.UnitZ, s_triangle.NormalizedNormal);
        TestUtil.AssertClose(new Float3(1, 4f / 3, 1), s_triangle.Centroid);
        Assert.Equal((new Float3(-3, 4, 0), 5f), (s_triangle.GetEdge(1), s_triangle.GetEdgeLength(1)));
        Assert.Equal((s_triangle.V0, s_triangle.V1, s_triangle.V2), (s_triangle[0], s_triangle[1], s_triangle[2]));
        Assert.Throws<IndexOutOfRangeException>(() => s_triangle[3]);
        Assert.Equal(new Plane(Float3.UnitZ, 1), s_triangle.GetPlane());
        Assert.Equal(-Float3.UnitZ, s_triangle.Reversed().NormalizedNormal);
        TestUtil.AssertClose(2f, s_triangle.SignedVolumeToPoint(new Float3(0, 0, 2)));
        Assert.True(s_triangle.IsCoplanar(new Float3(9, 9, 1)));
        Assert.False(s_triangle.IsCoplanar(new Float3(0, 0, 2)));
        Assert.Equal(new AABB(0, 0, 1, 3, 4, 1), s_triangle.GetAABB());
        Assert.Equal(s_triangle.V2, s_triangle.SupportMap(Float3.UnitY));
    }

    [Fact]
    public void CirclesThroughAndInside()
    {
        TestUtil.AssertClose(new Float3(1.5f, 2, 1), s_triangle.GetCircumcenter());
        TestUtil.AssertClose(2.5f, s_triangle.GetCircumradius());
        TestUtil.AssertClose(new Float3(1, 1, 1), s_triangle.GetIncenter());
        TestUtil.AssertClose(1f, s_triangle.GetInradius());

        var skewed = new Triangle(new Float3(1, 2, 3), new Float3(4, 0, 1), new Float3(-2, 5, 2));
        foreach (Float3 corner in (Float3[])[skewed.V0, skewed.V1, skewed.V2])
            TestUtil.AssertClose(skewed.GetCircumradius(), Float3.Distance(corner, skewed.GetCircumcenter()), 1e-3f);
    }

    [Fact]
    public void BarycentricCoordinatesWeighTheSecondAndThirdCorners()
    {
        s_triangle.GetBarycentricCoordinates(s_triangle.V1, out float u, out float v);
        TestUtil.AssertClose(new Float2(1, 0), new Float2(u, v));

        var point = new Float3(0.6f, 2, 1);
        s_triangle.GetBarycentricCoordinates(point, out u, out v);
        TestUtil.AssertClose(new Float2(0.2f, 0.5f), new Float2(u, v));
        TestUtil.AssertClose(point, s_triangle.GetPointFromBarycentric(u, v));
        TestUtil.AssertClose(point, Triangle.InterpolateAttribute(u, v, s_triangle.V0, s_triangle.V1, s_triangle.V2));
        TestUtil.AssertClose(point.Y, Triangle.InterpolateAttribute(u, v, 0f, 0f, 4f));
        Assert.True(Triangle.IsPointInTriangle(u, v));
        Assert.False(Triangle.IsPointInTriangle(0.6f, 0.5f));
    }

    [Theory]
    [InlineData(1, 1, 5, 1, 1, 1)] // Over the face
    [InlineData(1, -2, 1, 1, 0, 1)] // Off an edge
    [InlineData(5, 0, 1, 3, 0, 1)] // Off a corner
    [InlineData(4, 3, 1, 1.92f, 1.44f, 1)] // Off the long edge
    public void ClosestPoint(float x, float y, float z, float ex, float ey, float ez)
        => TestUtil.AssertClose(new Float3(ex, ey, ez), s_triangle.ClosestPointTo(new Float3(x, y, z)));

    [Fact]
    public void Degenerate()
    {
        Assert.False(s_triangle.IsDegenerate());
        Assert.True(new Triangle(Float3.Zero, Float3.One, Float3.One * 2).IsDegenerate());
    }

    [Fact]
    public void CrossingAndMoving()
    {
        Triangle through = new(new Float3(1, 1, 0), new Float3(1, 1, 2), new Float3(9, 9, 2));

        Assert.True(s_triangle.IntersectsWith(through));
        Assert.False(s_triangle.IntersectsWith(through.Transform(Float4x4.CreateTranslation(new Float3(5, 0, 0)))));
        for (int i = 0; i <= 4; i++)
        {
            s_triangle.GetBarycentricCoordinates(s_triangle.SampleUniform(i / 4f, 0.3f), out float u, out float v);
            Assert.True(u >= -1e-5f && v >= -1e-5f && u + v <= 1.0001f);
        }
    }
}
